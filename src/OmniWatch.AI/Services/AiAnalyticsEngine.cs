using System.Collections.Concurrent;
using System.Threading.Channels;
using OmniWatch.AI.Inference;
using OmniWatch.AI.Models;
using OmniWatch.AI.Storage;

namespace OmniWatch.AI.Services;

public sealed record FrameAnalysisRequest(
    string EndpointId,
    string EndpointName,
    int ChannelIndex,
    byte[] BgraPixels,
    int Width,
    int Height,
    long TimestampUnix);

/// <summary>
/// Background AI coordinator that throttles incoming decoded frames per channel,
/// applies motion pre-filtering, runs YOLOX person/vehicle detection + Taiwan ALPR,
/// saves thumbnails, persists events into SQLite, and raises live overlay &amp; auto-record events.
/// </summary>
public sealed class AiAnalyticsEngine : IDisposable
{
    private sealed class RecentPlateRecord
    {
        public long EventId;
        public string Plate = string.Empty;
        public double QualityScore;
        public DateTime LastSeenUtc;
    }

    private readonly EventDatabase _database;
    private readonly MotionPreFilter _motionFilter = new();
    private readonly Channel<FrameAnalysisRequest> _queue;
    private readonly ConcurrentDictionary<string, DateTime> _lastEnqueuedUtc = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _eventCooldownUtc = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<RecentPlateRecord>> _recentChannelPlates = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _initLock = new();

    private YoloxPersonVehicleDetector? _detector;
    private TaiwanPlateRecognizer? _plateRecognizer;
    private Task? _workerTask;
    private bool _enabled;
    private float _confidenceThreshold = 0.45f;
    private bool _disposed;

    public bool IsInitialized { get; private set; }
    public bool IsPlateRecognitionAvailable => _plateRecognizer is not null;
    public string StatusMessage { get; private set; } = "AI 引擎待命中";
    public string ModelsDirectory { get; private set; } = string.Empty;
    public string ThumbnailRootDirectory { get; }

    public bool IsEnabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public float ConfidenceThreshold
    {
        get => _confidenceThreshold;
        set => _confidenceThreshold = Math.Clamp(value, 0.2f, 0.9f);
    }

    /// <summary>Raised on background thread whenever a channel frame finishes AI inference.</summary>
    public event Action<string, int, IReadOnlyList<DetectedBox>>? FrameAnalyzed;

    /// <summary>Raised on background thread when a new (deduplicated) event is persisted to SQLite.</summary>
    public event Action<AiDetectionEvent>? EventRecorded;

    public AiAnalyticsEngine(EventDatabase database, string? thumbnailRootDirectory = null)
    {
        _database = database;
        var portableDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        ThumbnailRootDirectory = thumbnailRootDirectory ?? (!string.IsNullOrWhiteSpace(portableDataDir)
            ? Path.Combine(portableDataDir, "EventThumbs")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "OmniWatch",
                "EventThumbs"));

        _queue = Channel.CreateBounded<FrameAnalysisRequest>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    /// <summary>
    /// Attempts to load YOLOX and (optionally) PP-OCRv3 models from the configured or default models directory.
    /// </summary>
    public bool TryInitialize(string? configuredModelsDir = null)
    {
        lock (_initLock)
        {
            if (IsInitialized) return true;

            var dir = ResolveModelsDirectory(configuredModelsDir);
            ModelsDirectory = dir;

            var yoloxPath = Path.Combine(dir, "yolox_s.onnx");
            if (!File.Exists(yoloxPath))
            {
                StatusMessage = $"未找到 AI 模型 ({yoloxPath})，請先執行 scripts/fetch-ai-models.ps1 下載";
                return false;
            }

            try
            {
                _detector = new YoloxPersonVehicleDetector(yoloxPath);
                var plateDetPath = Path.Combine(dir, "plate_yolox_tiny_640.onnx");
                var detPath = Path.Combine(dir, "en_ppocr_v3_det.onnx");
                var recV4Path = Path.Combine(dir, "en_ppocr_v4_rec.onnx");
                var recV3Path = Path.Combine(dir, "en_ppocr_v3_rec.onnx");
                var recPath = File.Exists(recV4Path) ? recV4Path : recV3Path;
                var dictPath = Path.Combine(dir, "en_dict.txt");

                bool hasAnyPlateLocator = File.Exists(plateDetPath) || File.Exists(detPath);
                if (hasAnyPlateLocator && File.Exists(recPath))
                {
                    try
                    {
                        _plateRecognizer = new TaiwanPlateRecognizer(
                            File.Exists(detPath) ? detPath : null,
                            recPath,
                            dictPath,
                            File.Exists(plateDetPath) ? plateDetPath : null);
                    }
                    catch
                    {
                        _plateRecognizer = null;
                    }
                }

                IsInitialized = true;
                StatusMessage = _plateRecognizer is not null
                    ? (_plateRecognizer.HasDedicatedPlateDetector
                        ? $"AI 就緒 ({_detector.ExecutionProvider}) · 人/車/專用車牌定位 ＋ {_plateRecognizer.OcrModelVersion}"
                        : $"AI 就緒 ({_detector.ExecutionProvider}) · 人/車/台灣車牌 ({_plateRecognizer.OcrModelVersion})")
                    : $"AI 就緒 ({_detector.ExecutionProvider}) · 人/車偵測";

                _workerTask = Task.Run(() => WorkerLoopAsync(_cts.Token));
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = $"AI 模型載入失敗：{ex.Message}";
                _detector?.Dispose();
                _detector = null;
                _plateRecognizer?.Dispose();
                _plateRecognizer = null;
                return false;
            }
        }
    }

    public static string ResolveModelsDirectory(string? configuredDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredDir) && Directory.Exists(configuredDir))
            return configuredDir;

        var candidates = new List<string>();
        var envDir = Environment.GetEnvironmentVariable("OMNIWATCH_MODELS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            candidates.Add(envDir.Trim());

        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(exeDir))
            candidates.Add(Path.Combine(exeDir, "models"));

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "models"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "models"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmniWatch", "models"));

        foreach (var c in candidates)
        {
            if (File.Exists(Path.Combine(c, "yolox_s.onnx")))
                return c;
        }

        return candidates[0];
    }

    /// <summary>
    /// Throttled non-blocking frame submission from a video slot.
    /// </summary>
    public bool ShouldSampleChannel(string endpointId, int channelIndex, int intervalMs = 850)
    {
        if (!_enabled || !IsInitialized || _disposed)
            return false;

        var key = $"{endpointId}:{channelIndex}";
        var now = DateTime.UtcNow;
        if (_lastEnqueuedUtc.TryGetValue(key, out var last) &&
            (now - last).TotalMilliseconds < intervalMs)
        {
            return false;
        }

        _lastEnqueuedUtc[key] = now;
        return true;
    }

    public void EnqueueFrame(FrameAnalysisRequest request)
    {
        if (!_enabled || !IsInitialized || _disposed)
            return;

        _queue.Writer.TryWrite(request);
    }

    /// <summary>
    /// Synchronously runs person/vehicle/Taiwan-plate detection on a single decoded frame
    /// (used by Remote Playback AI Jump-Scanner) without motion pre-filtering or live cooldowns.
    /// </summary>
    public List<AiDetectionEvent> AnalyzeSingleFrameAndRecord(
        FrameAnalysisRequest req,
        DetectionCategory? categoryFilter = null,
        string? plateKeyword = null,
        string? configuredModelsDir = null)
    {
        if (_disposed)
            return [];

        if (!IsInitialized && !TryInitialize(configuredModelsDir))
            return [];

        if (_detector is null)
            return [];

        var boxes = _detector.Detect(req.BgraPixels, req.Width, req.Height, _confidenceThreshold);
        if (boxes.Count == 0)
            return [];

        var finalBoxes = new List<DetectedBox>(boxes.Count + 2);
        foreach (var box in boxes)
        {
            if (box.Category == DetectionCategory.Vehicle && _plateRecognizer is not null)
            {
                var plate = _plateRecognizer.RecognizeInVehicleRegion(req.BgraPixels, req.Width, req.Height, box);
                if (plate is not null)
                {
                    finalBoxes.Add(box with { PlateNumber = plate.PlateNumber });
                    finalBoxes.Add(new DetectedBox(
                        DetectionCategory.LicensePlate,
                        "車牌",
                        plate.Confidence,
                        plate.NormX,
                        plate.NormY,
                        plate.NormWidth,
                        plate.NormHeight,
                        plate.PlateNumber));
                    continue;
                }
            }
            finalBoxes.Add(box);
        }

        var normalizedKeyword = string.IsNullOrWhiteSpace(plateKeyword)
            ? null
            : plateKeyword.Trim().ToUpperInvariant().Replace("-", "");

        var selected = new List<DetectedBox>(3);
        foreach (var plateBox in finalBoxes.Where(b => b.Category == DetectionCategory.LicensePlate && !string.IsNullOrWhiteSpace(b.PlateNumber)))
        {
            if (categoryFilter.HasValue && categoryFilter.Value != DetectionCategory.LicensePlate)
                continue;
            if (normalizedKeyword is not null)
            {
                var normPlate = plateBox.PlateNumber!.ToUpperInvariant().Replace("-", "");
                if (!normPlate.Contains(normalizedKeyword, StringComparison.Ordinal))
                    continue;
            }
            selected.Add(plateBox);
        }

        // If user entered a plate keyword, only match plates containing that keyword
        if (normalizedKeyword is null)
        {
            if (!categoryFilter.HasValue || categoryFilter.Value == DetectionCategory.Person)
            {
                var bestPerson = finalBoxes.Where(b => b.Category == DetectionCategory.Person)
                    .OrderByDescending(b => b.Confidence).FirstOrDefault();
                if (bestPerson is not null)
                    selected.Add(bestPerson);
            }

            if ((!categoryFilter.HasValue || categoryFilter.Value == DetectionCategory.Vehicle) &&
                selected.All(b => b.Category != DetectionCategory.LicensePlate))
            {
                var bestVehicle = finalBoxes.Where(b => b.Category == DetectionCategory.Vehicle)
                    .OrderByDescending(b => b.Confidence).FirstOrDefault();
                if (bestVehicle is not null)
                    selected.Add(bestVehicle);
            }
        }

        if (selected.Count == 0)
            return [];

        var eventUnix = req.TimestampUnix > 0 ? req.TimestampUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var thumbPath = SaveEventThumbnail(req, eventUnix);
        var recorded = new List<AiDetectionEvent>(selected.Count);

        foreach (var box in selected)
        {
            var ev = new AiDetectionEvent
            {
                EndpointId = req.EndpointId,
                EndpointName = req.EndpointName,
                ChannelIndex = req.ChannelIndex,
                Category = box.Category,
                Label = box.Label,
                PlateNumber = box.PlateNumber,
                Confidence = box.Confidence,
                TimestampUnix = eventUnix,
                ThumbnailPath = thumbPath
            };
            _database.InsertEvent(ev);
            recorded.Add(ev);
        }

        return recorded;
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var req in _queue.Reader.ReadAllAsync(ct))
            {
                if (!_enabled || _detector is null)
                    continue;

                ProcessRequest(req);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ProcessRequest(FrameAnalysisRequest req)
    {
        try
        {
            var channelKey = $"{req.EndpointId}:{req.ChannelIndex}";
            if (!_motionFilter.ShouldAnalyze(channelKey, req.BgraPixels, req.Width, req.Height, periodicFallbackSeconds: 5.0))
                return;

            var boxes = _detector!.Detect(req.BgraPixels, req.Width, req.Height, _confidenceThreshold);
            var finalBoxes = new List<DetectedBox>(boxes.Count + 2);

            foreach (var box in boxes)
            {
                if (box.Category == DetectionCategory.Vehicle && _plateRecognizer is not null)
                {
                    var plate = _plateRecognizer.RecognizeInVehicleRegion(req.BgraPixels, req.Width, req.Height, box);
                    if (plate is not null)
                    {
                        finalBoxes.Add(box with { PlateNumber = plate.PlateNumber });
                        finalBoxes.Add(new DetectedBox(
                            DetectionCategory.LicensePlate,
                            "車牌",
                            plate.Confidence,
                            plate.NormX,
                            plate.NormY,
                            plate.NormWidth,
                            plate.NormHeight,
                            plate.PlateNumber));
                        continue;
                    }
                }
                finalBoxes.Add(box);
            }

            FrameAnalyzed?.Invoke(req.EndpointId, req.ChannelIndex, finalBoxes);

            if (finalBoxes.Count > 0)
            {
                RecordDeduplicatedEvents(req, finalBoxes);
            }
        }
        catch
        {
            // Never crash background AI worker on malformed frames
        }
    }

    private void RecordDeduplicatedEvents(FrameAnalysisRequest req, List<DetectedBox> boxes)
    {
        var nowUtc = DateTime.UtcNow;
        var eventUnix = req.TimestampUnix > 0 ? req.TimestampUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? sharedThumbPath = null;

        // Prioritize LicensePlate first, then highest-confidence Person & Vehicle per frame
        var toRecord = new List<DetectedBox>(3);

        foreach (var plateBox in boxes.Where(b => b.Category == DetectionCategory.LicensePlate && !string.IsNullOrWhiteSpace(b.PlateNumber)))
            toRecord.Add(plateBox);

        var bestPerson = boxes.Where(b => b.Category == DetectionCategory.Person).OrderByDescending(b => b.Confidence).FirstOrDefault();
        if (bestPerson is not null)
            toRecord.Add(bestPerson);

        // If a plate was already detected, still record vehicle only if no plate box covers it, or attach plate to vehicle
        if (toRecord.All(b => b.Category != DetectionCategory.LicensePlate))
        {
            var bestVehicle = boxes.Where(b => b.Category == DetectionCategory.Vehicle).OrderByDescending(b => b.Confidence).FirstOrDefault();
            if (bestVehicle is not null)
                toRecord.Add(bestVehicle);
        }

        var channelKey = $"{req.EndpointId}:{req.ChannelIndex}";
        var recentPlates = _recentChannelPlates.GetOrAdd(channelKey, _ => []);

        foreach (var box in toRecord)
        {
            if (box.Category == DetectionCategory.LicensePlate && !string.IsNullOrWhiteSpace(box.PlateNumber))
            {
                // Prune plates older than 90 seconds of inactivity
                recentPlates.RemoveAll(r => (nowUtc - r.LastSeenUtc).TotalSeconds > 90.0);

                var similar = recentPlates.FirstOrDefault(r => EventDeduplicator.ArePlatesSimilar(r.Plate, box.PlateNumber));
                if (similar is not null)
                {
                    similar.LastSeenUtc = nowUtc;
                    double newScore = EventDeduplicator.ScoreEventQuality(new AiDetectionEvent
                    {
                        Category = DetectionCategory.LicensePlate,
                        PlateNumber = box.PlateNumber,
                        Confidence = box.Confidence
                    });

                    // Upgrade existing DB row in-place if the new read is cleaner/longer (e.g. CZ-9006 -> BCZ-9006)
                    if (newScore > similar.QualityScore + 0.05)
                    {
                        if (sharedThumbPath is null)
                            sharedThumbPath = SaveEventThumbnail(req, eventUnix);
                        _database.UpgradeEventDetails(similar.EventId, box.PlateNumber, box.Confidence, sharedThumbPath);
                        similar.Plate = box.PlateNumber;
                        similar.QualityScore = newScore;
                    }
                    continue;
                }
            }
            else
            {
                string cooldownKey = $"{channelKey}:{(int)box.Category}";
                if (_eventCooldownUtc.TryGetValue(cooldownKey, out var lastRecorded) &&
                    (nowUtc - lastRecorded).TotalSeconds < 30.0)
                {
                    continue;
                }
                _eventCooldownUtc[cooldownKey] = nowUtc;
            }

            // Save a single thumbnail per frame if at least one event passes deduplication
            if (sharedThumbPath is null)
            {
                sharedThumbPath = SaveEventThumbnail(req, eventUnix);
            }

            var ev = new AiDetectionEvent
            {
                EndpointId = req.EndpointId,
                EndpointName = req.EndpointName,
                ChannelIndex = req.ChannelIndex,
                Category = box.Category,
                Label = box.Label,
                PlateNumber = box.PlateNumber,
                Confidence = box.Confidence,
                TimestampUnix = eventUnix,
                ThumbnailPath = sharedThumbPath
            };

            long insertedId = _database.InsertEvent(ev);
            if (box.Category == DetectionCategory.LicensePlate && !string.IsNullOrWhiteSpace(box.PlateNumber))
            {
                recentPlates.Add(new RecentPlateRecord
                {
                    EventId = insertedId,
                    Plate = box.PlateNumber,
                    QualityScore = EventDeduplicator.ScoreEventQuality(ev),
                    LastSeenUtc = nowUtc
                });
            }
            EventRecorded?.Invoke(ev);
        }
    }

    private string? SaveEventThumbnail(FrameAnalysisRequest req, long eventUnix)
    {
        try
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(eventUnix).LocalDateTime;
            var dayDir = Path.Combine(ThumbnailRootDirectory, dt.ToString("yyyyMMdd"));
            var safeName = SanitizeFileName(req.EndpointName);
            var fileName = $"{safeName}_CH{req.ChannelIndex + 1:D2}_{dt:HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.png";
            var path = Path.Combine(dayDir, fileName);
            PngThumbnailWriter.SaveScaledPng(req.BgraPixels, req.Width, req.Height, path, maxWidth: 360);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return sb.Length == 0 ? "CAM" : sb.ToString();
    }

    public sealed record ForensicAnalysisResult(
        List<TaiwanPlateRecognizer.PlateCandidate> PlateCandidates,
        List<DetectedBox> DetectedObjects,
        List<EnhancedImageResult> FaceHighlights,
        string Summary);

    /// <summary>
    /// Runs deep forensic re-recognition (multi-variant ranked Taiwan license plate possibilities +
    /// person/face region detection &amp; clarity crop) on a user-marked and enhanced ROI buffer.
    /// </summary>
    public ForensicAnalysisResult AnalyzeForensicRegion(
        byte[] enhancedBgra,
        int width,
        int height,
        string? configuredModelsDir = null)
    {
        if (_disposed)
            return new ForensicAnalysisResult([], [], [], "AI 引擎已關閉");

        if (!IsInitialized && !TryInitialize(configuredModelsDir))
            return new ForensicAnalysisResult([], [], [], StatusMessage);

        var plateMap = new Dictionary<string, (float BestConf, int Hits, string Note)>(StringComparer.Ordinal);
        var detectedObjects = new List<DetectedBox>();
        var faceHighlights = new List<EnhancedImageResult>();

        void MergeCandidates(IEnumerable<TaiwanPlateRecognizer.PlateCandidate> list, float boost = 1.0f)
        {
            foreach (var c in list)
            {
                float conf = Math.Clamp(c.Confidence * boost, 0.05f, 0.99f);
                if (plateMap.TryGetValue(c.PlateNumber, out var cur))
                {
                    plateMap[c.PlateNumber] = (
                        MathF.Max(cur.BestConf, conf),
                        cur.Hits + c.HitCount,
                        conf > cur.BestConf ? c.SourceNote : cur.Note);
                }
                else
                {
                    plateMap[c.PlateNumber] = (conf, c.HitCount, c.SourceNote);
                }
            }
        }

        // 1. Run YOLOX on the marked region (lower threshold 0.28 for small/distant people & vehicles)
        if (_detector is not null)
        {
            detectedObjects = _detector.Detect(enhancedBgra, width, height, confidenceThreshold: 0.28f);

            // Extract enhanced face/head portraits from any detected person (top 32% of person bounding box)
            foreach (var person in detectedObjects.Where(b => b.Category == DetectionCategory.Person).Take(4))
            {
                float fx = Math.Clamp(person.X + person.Width * 0.08f, 0f, 0.95f);
                float fy = Math.Clamp(person.Y - person.Height * 0.03f, 0f, 0.95f);
                float fw = Math.Clamp(person.Width * 0.84f, 0.05f, 1f - fx);
                float fh = Math.Clamp(person.Height * 0.34f, 0.05f, 1f - fy);

                var faceCrop = ForensicImageEnhancer.EnhanceRegion(
                    enhancedBgra, width, height, fx, fy, fw, fh,
                    ForensicImageEnhancer.GetPreset(EnhancementPreset.FaceClarity) with { UpscaleFactor = 2.5 });
                faceHighlights.Add(faceCrop);
            }
        }

        // 2. Deep multi-variant license plate ranking across the marked ROI + anti-glare variant + detected vehicles
        if (_plateRecognizer is not null)
        {
            MergeCandidates(_plateRecognizer.RecognizeDeepCandidates(enhancedBgra, width, height, maxResults: 12), 1.0f);

            // Also run an automatic night-plate anti-glare pass over the ROI
            var antiGlare = ForensicImageEnhancer.EnhanceBgraBuffer(
                enhancedBgra, width, height,
                ForensicImageEnhancer.GetPreset(EnhancementPreset.NightPlateAntiGlare) with { UpscaleFactor = 1.0 });
            MergeCandidates(_plateRecognizer.RecognizeDeepCandidates(antiGlare.BgraPixels, antiGlare.Width, antiGlare.Height, maxResults: 12), 0.98f);

            // If vehicles were detected inside a broader ROI, also run deep plate search directly on each vehicle bumper
            foreach (var veh in detectedObjects.Where(b => b.Category == DetectionCategory.Vehicle).Take(3))
            {
                var bumperCrop = ForensicImageEnhancer.CropRegion(
                    enhancedBgra, width, height,
                    veh.X,
                    Math.Clamp(veh.Y + veh.Height * 0.35f, 0f, 0.95f),
                    veh.Width,
                    Math.Clamp(veh.Height * 0.65f, 0.05f, 1f),
                    upscaleFactor: 2.0);
                MergeCandidates(_plateRecognizer.RecognizeDeepCandidates(bumperCrop.BgraPixels, bumperCrop.Width, bumperCrop.Height, maxResults: 8), 1.02f);
            }
        }

        var rankedPlates = plateMap
            .Select(kv =>
            {
                var (bestConf, hits, note) = kv.Value;
                float consensus = MathF.Min(0.12f, Math.Max(0, hits - 1) * 0.025f);
                float finalConf = Math.Clamp(bestConf + consensus, 0.05f, 0.99f);
                string finalNote = hits >= 2 ? $"{note}（累計命中 {hits} 次）" : note;
                return new TaiwanPlateRecognizer.PlateCandidate(kv.Key, finalConf, hits, finalNote);
            })
            .OrderByDescending(c => c.Confidence)
            .ThenByDescending(c => c.HitCount)
            .ThenByDescending(c => c.PlateNumber.Length)
            .Take(12)
            .ToList();

        int personCount = detectedObjects.Count(b => b.Category == DetectionCategory.Person);
        int vehicleCount = detectedObjects.Count(b => b.Category == DetectionCategory.Vehicle);
        string summary = $"辨識完成：車牌候選 {rankedPlates.Count} 組 · 人員 {personCount} · 車輛 {vehicleCount}";

        return new ForensicAnalysisResult(rankedPlates, detectedObjects, faceHighlights, summary);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        _cts.Cancel();
        _queue.Writer.TryComplete();
        try { _workerTask?.Wait(1500); } catch { }
        _detector?.Dispose();
        _plateRecognizer?.Dispose();
        _cts.Dispose();
    }
}
