using System.Collections.Concurrent;
using OmniWatch.AI.Models;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;
using OmniWatch.Media;

namespace OmniWatch.AI.Services;

public sealed record RemoteScanRequest(
    DvrEndpoint Endpoint,
    IReadOnlyList<int> ChannelIndices,
    DateTime StartLocal,
    DateTime EndLocal,
    int StepSeconds,
    StreamQualityProfile Quality,
    DetectionCategory? CategoryFilter,
    string? PlateKeyword,
    bool PreferHardwareDecode = true,
    string? ModelsDirectory = null);

public sealed record RemoteScanProgress(
    int CompletedSteps,
    int TotalSteps,
    double ProgressPercent,
    long CurrentScanUnix,
    int MatchedEventsCount,
    string StatusMessage);

/// <summary>
/// High-speed remote DVR recording AI scanner using time-sliced keyframe sampling.
/// Instead of waiting 1x real-time playback, jumps across the requested time range in configurable steps
/// (e.g. every 5s / 10s / 30s / 60s), grabs the first I-frame from each target channel, runs YOLOX + Taiwan ALPR,
/// persists hits with thumbnails into SQLite, and reports hits live to the Smart Search UI.
/// </summary>
public sealed class RemotePlaybackAiScanner
{
    private readonly AiAnalyticsEngine _aiEngine;
    private readonly Func<DvrProtocolType, IDvrStreamClient> _clientFactory;

    public RemotePlaybackAiScanner(
        AiAnalyticsEngine aiEngine,
        Func<DvrProtocolType, IDvrStreamClient> clientFactory)
    {
        _aiEngine = aiEngine;
        _clientFactory = clientFactory;
    }

    public async Task<int> ScanAsync(
        RemoteScanRequest request,
        Action<RemoteScanProgress>? onProgress,
        Action<AiDetectionEvent>? onEventFound,
        CancellationToken ct)
    {
        if (request.ChannelIndices.Count == 0)
            throw new InvalidOperationException("請至少選擇一個掃描通道");

        long startUnix = new DateTimeOffset(request.StartLocal).ToUnixTimeSeconds();
        long endUnix = new DateTimeOffset(request.EndLocal).ToUnixTimeSeconds();
        if (endUnix <= startUnix)
            throw new InvalidOperationException("結束時間必須晚於開始時間");

        int stepSec = Math.Clamp(request.StepSeconds, 3, 600);
        int totalSteps = Math.Max(1, (int)Math.Ceiling((endUnix - startUnix) / (double)stepSec));

        onProgress?.Invoke(new RemoteScanProgress(
            0, totalSteps, 0, startUnix, 0,
            "正在初始化 AI 辨識引擎..."));

        if (!_aiEngine.IsInitialized && !_aiEngine.TryInitialize(request.ModelsDirectory))
            throw new InvalidOperationException(_aiEngine.StatusMessage);

        if (!FFmpegBootstrap.IsInitialized)
            throw new InvalidOperationException("FFmpeg 解碼引擎尚未初始化");

        // Reuse one HardwareVideoDecoder per channel across all jump steps for maximum speed
        var decoders = new Dictionary<int, HardwareVideoDecoder>();
        var lastVisualGrid = new Dictionary<int, byte[]>();
        var lastScannedEvents = new Dictionary<int, List<AiDetectionEvent>>();
        foreach (var ch in request.ChannelIndices)
        {
            decoders[ch] = new HardwareVideoDecoder(request.PreferHardwareDecode);
            lastScannedEvents[ch] = [];
        }

        int matchedCount = 0;
        int completedSteps = 0;
        long currentUnix = startUnix;

        try
        {
            while (currentUnix <= endUnix && !ct.IsCancellationRequested)
            {
                var currentLocal = DateTimeOffset.FromUnixTimeSeconds(currentUnix).LocalDateTime;
                double pct = Math.Clamp((currentUnix - startUnix) * 100.0 / Math.Max(1, endUnix - startUnix), 0, 100);

                onProgress?.Invoke(new RemoteScanProgress(
                    completedSteps,
                    totalSteps,
                    pct,
                    currentUnix,
                    matchedCount,
                    $"掃描遠端錄影 {request.Endpoint.DisplayLabel} · {currentLocal:yyyy/MM/dd HH:mm:ss}（已找到 {matchedCount} 筆）"));

                var capturedFrames = await GrabKeyFramesAtTimeAsync(
                    request.Endpoint,
                    request.ChannelIndices,
                    request.Quality,
                    currentUnix,
                    Math.Min(endUnix, currentUnix + Math.Max(15, stepSec)),
                    decoders,
                    ct).ConfigureAwait(false);

                long maxObservedUnix = currentUnix;

                foreach (var (ch, frame) in capturedFrames)
                {
                    ct.ThrowIfCancellationRequested();

                    long actualTs = frame.BlockTimestampUnix > 1_000_000_000
                        ? frame.BlockTimestampUnix
                        : currentUnix;

                    if (actualTs > maxObservedUnix && actualTs <= endUnix + 60)
                        maxObservedUnix = actualTs;

                    // Visual static-scene deduplication: skip parked cars / unchanged static frames
                    var visualGrid = EventDeduplicator.ComputeVisualFingerprint(frame.BgraData, frame.Width, frame.Height);
                    if (lastVisualGrid.TryGetValue(ch, out var prevGrid) &&
                        EventDeduplicator.AreFramesVisuallyStatic(prevGrid, visualGrid))
                    {
                        continue;
                    }
                    lastVisualGrid[ch] = visualGrid;

                    var analyzeReq = new FrameAnalysisRequest(
                        request.Endpoint.Id,
                        request.Endpoint.DisplayLabel,
                        ch,
                        frame.BgraData,
                        frame.Width,
                        frame.Height,
                        actualTs);

                    var events = _aiEngine.AnalyzeSingleFrameAndRecord(
                        analyzeReq,
                        request.CategoryFilter,
                        request.PlateKeyword,
                        request.ModelsDirectory);

                    var recentList = lastScannedEvents[ch];
                    foreach (var ev in events)
                    {
                        // Deduplicate fuzzy plate jitter or repeated objects within recent time window
                        bool isDup = recentList.Any(prev =>
                            Math.Abs(ev.TimestampUnix - prev.TimestampUnix) <= (ev.Category == DetectionCategory.LicensePlate ? 180 : 60) &&
                            (ev.Category == DetectionCategory.LicensePlate && prev.Category == DetectionCategory.LicensePlate
                                ? EventDeduplicator.ArePlatesSimilar(prev.PlateNumber, ev.PlateNumber)
                                : ev.Category == prev.Category));

                        if (isDup)
                            continue;

                        recentList.Add(ev);
                        if (recentList.Count > 30)
                            recentList.RemoveAt(0);

                        matchedCount++;
                        onEventFound?.Invoke(ev);
                    }
                }

                // If the DVR jumped forward past an unrecorded gap, advance our cursor automatically
                long nextUnix = currentUnix + stepSec;
                if (maxObservedUnix > nextUnix && maxObservedUnix <= endUnix)
                {
                    nextUnix = maxObservedUnix + stepSec;
                }

                currentUnix = nextUnix;
                completedSteps = Math.Min(totalSteps, (int)Math.Ceiling((currentUnix - startUnix) / (double)stepSec));
            }

            onProgress?.Invoke(new RemoteScanProgress(
                totalSteps,
                totalSteps,
                100,
                endUnix,
                matchedCount,
                $"遠端錄影 AI 掃描完成！共找到 {matchedCount} 筆符合事件。"));

            return matchedCount;
        }
        finally
        {
            foreach (var dec in decoders.Values)
                dec.Dispose();
        }
    }

    private async Task<Dictionary<int, DecodedBgraFrame>> GrabKeyFramesAtTimeAsync(
        DvrEndpoint endpoint,
        IReadOnlyList<int> channels,
        StreamQualityProfile quality,
        long startUnix,
        long endUnix,
        Dictionary<int, HardwareVideoDecoder> decoders,
        CancellationToken outerCt)
    {
        var results = new ConcurrentDictionary<int, DecodedBgraFrame>();
        var targetSet = new HashSet<int>(channels);

        foreach (var ch in channels)
            decoders[ch].RequestKeyFrameSync();

        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        stepCts.CancelAfter(TimeSpan.FromSeconds(5.5));

        await using var client = _clientFactory(endpoint.Protocol);

        try
        {
            await client.StreamAsync(
                endpoint,
                channels,
                Array.Empty<int>(),
                quality,
                encoded =>
                {
                    if (!targetSet.Contains(encoded.ChannelIndex) || results.ContainsKey(encoded.ChannelIndex))
                        return;

                    if (!decoders.TryGetValue(encoded.ChannelIndex, out var dec))
                        return;

                    var decoded = dec.Decode(encoded);
                    if (decoded is not null)
                    {
                        results.TryAdd(encoded.ChannelIndex, decoded);
                        if (results.Count >= targetSet.Count)
                        {
                            try { stepCts.Cancel(); } catch { }
                        }
                    }
                },
                null,
                null,
                stepCts.Token,
                playbackStartUnix: startUnix,
                playbackEndUnix: endUnix).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            // Expected once all channels grabbed a keyframe or step timeout elapsed
        }
        catch
        {
            // Skip transient network hiccups on individual time slices
        }

        return new Dictionary<int, DecodedBgraFrame>(results);
    }
}
