using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OmniWatch.AI.Models;

namespace OmniWatch.AI.Inference;

/// <summary>
/// Commercial-friendly (Apache-2.0) Taiwan License Plate Recognizer (ALPR)
/// combining dedicated YOLOX-Tiny license plate detection (plate_yolox_tiny_640.onnx)
/// + RapidOCR DBNet text detection fallback (en_PP-OCRv3_det)
/// + PaddleOCR en_PP-OCRv4 / en_PP-OCRv3 CTC text recognition
/// with Taiwan 5/6/7-character license plate normalization and OCR confusion correction.
/// </summary>
public sealed class TaiwanPlateRecognizer : IDisposable
{
    // Fixed input dimensions prevent DirectML from recompiling kernels per crop.
    private const int DetW = 384;
    private const int DetH = 256;
    private const int RecH = 48;
    private const int RecW = 256;

    private static readonly float[] DetMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] DetStd = [0.229f, 0.224f, 0.225f];

    private readonly YoloxPlateDetector? _plateDetector;
    private readonly InferenceSession? _detSession;
    private readonly InferenceSession _recSession;
    private readonly string _detInputName = string.Empty;
    private readonly string _detOutputName = string.Empty;
    private readonly string _recInputName;
    private readonly string _recOutputName;
    private readonly string[] _dictChars;

    private readonly float[] _detInputBuffer = new float[3 * DetH * DetW];
    private readonly float[] _recInputBuffer = new float[3 * RecH * RecW];
    private readonly Lock _inferLock = new();
    private bool _disposed;

    public string ExecutionProvider { get; }
    public bool HasDedicatedPlateDetector => _plateDetector is not null;
    public string OcrModelVersion { get; }

    public TaiwanPlateRecognizer(
        string? detModelPath,
        string recModelPath,
        string dictPath,
        string? plateDetModelPath = null)
    {
        if (!File.Exists(recModelPath))
            throw new FileNotFoundException("找不到 OCR 文字辨識模型", recModelPath);

        if (!string.IsNullOrWhiteSpace(plateDetModelPath) && File.Exists(plateDetModelPath))
        {
            try
            {
                _plateDetector = new YoloxPlateDetector(plateDetModelPath);
            }
            catch
            {
                _plateDetector = null;
            }
        }

        string? detEp = null;
        if (!string.IsNullOrWhiteSpace(detModelPath) && File.Exists(detModelPath))
        {
            (_detSession, detEp) = YoloxPersonVehicleDetector.CreateSession(detModelPath);
            _detInputName = _detSession.InputMetadata.Keys.First();
            _detOutputName = _detSession.OutputMetadata.Keys.First();
        }

        if (_plateDetector is null && _detSession is null)
            throw new FileNotFoundException("找不到專用車牌偵測模型或 OCR 文字偵測模型", detModelPath ?? plateDetModelPath);

        (_recSession, var recEp) = YoloxPersonVehicleDetector.CreateSession(recModelPath);
        ExecutionProvider = _plateDetector?.ExecutionProvider ?? detEp ?? recEp;
        OcrModelVersion = Path.GetFileName(recModelPath).Contains("v4", StringComparison.OrdinalIgnoreCase)
            ? "PP-OCRv4"
            : "PP-OCRv3";

        _recInputName = _recSession.InputMetadata.Keys.First();
        _recOutputName = _recSession.OutputMetadata.Keys.First();

        _dictChars = LoadDictionary(dictPath);
    }

    private static string[] LoadDictionary(string dictPath)
    {
        // PaddleOCR en_PP-OCRv3_rec output has 97 classes:
        // 0 = CTC blank, 1..95 = en_dict.txt lines, 96 = extra space
        var list = new List<string>(98) { string.Empty };
        if (File.Exists(dictPath))
        {
            foreach (var line in File.ReadAllLines(dictPath))
                list.Add(line.Length == 0 ? " " : line);
        }
        else
        {
            const string fallback = "0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~!\"#$%&'()*+,-./ ";
            foreach (char c in fallback)
                list.Add(c.ToString());
        }
        list.Add(" ");
        return [.. list];
    }

    public sealed record PlateRecognitionResult(
        string PlateNumber,
        float Confidence,
        float NormX,
        float NormY,
        float NormWidth,
        float NormHeight);

    public sealed record PlateCandidate(
        string PlateNumber,
        float Confidence,
        int HitCount,
        string SourceNote);

    /// <summary>
    /// Deep forensic multi-variant license plate recognition for a user-marked ROI.
    /// Runs both direct full-crop OCR (for tight plate crops) and DBNet text detection (for wider car crops),
    /// across multiple contrast/sharpen passes, expanding Top-K uncertain CTC character branches
    /// and ranking all valid Taiwan license plate possibilities by aggregated confidence.
    /// </summary>
    public List<PlateCandidate> RecognizeDeepCandidates(byte[] roiBgra, int width, int height, int maxResults = 10)
    {
        if (_disposed || width < 10 || height < 6 || roiBgra.Length < width * height * 4)
            return [];

        lock (_inferLock)
        {
            if (_disposed) return [];

            var votes = new Dictionary<string, (float BestConf, float WeightedSum, int Hits, string BestNote)>(StringComparer.Ordinal);

            void RecordVote(string rawText, float rawConf, string note)
            {
                if (rawConf < 0.30f || string.IsNullOrWhiteSpace(rawText))
                    return;

                foreach (var (plate, qScore) in TaiwanPlateFormatter.EnumerateNormalized(rawText, rawConf))
                {
                    float lenBonus = plate.Length >= 8 ? 1.08f : 1.0f;
                    float score = Math.Clamp(rawConf * qScore * lenBonus, 0.05f, 0.99f);

                    if (votes.TryGetValue(plate, out var cur))
                    {
                        float bestC = MathF.Max(cur.BestConf, score);
                        string bestN = score > cur.BestConf ? note : cur.BestNote;
                        votes[plate] = (bestC, cur.WeightedSum + score, cur.Hits + 1, bestN);
                    }
                    else
                    {
                        votes[plate] = (score, score, 1, note);
                    }
                }
            }

            // Strategy A: Direct full-crop OCR (when user drew ROI directly around the plate)
            float roiAspect = width / (float)Math.Max(1, height);
            if (roiAspect is >= 1.0f and <= 8.0f)
            {
                foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, 0, 0, width, height, enhanceNightContrast: false))
                    RecordVote(text, conf, branchNote == "主解碼" ? "直接辨識" : $"直接·{branchNote}");

                foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, 0, 0, width, height, enhanceNightContrast: true))
                    RecordVote(text, conf, branchNote == "主解碼" ? "夜間強化" : $"夜間強化·{branchNote}");

                // Slightly trimmed inner border crop (removes plate frame / bumper border noise)
                int trimX = Math.Max(1, (int)(width * 0.05f));
                int trimY = Math.Max(1, (int)(height * 0.08f));
                if (width - trimX * 2 >= 14 && height - trimY * 2 >= 8)
                {
                    foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, trimX, trimY, width - trimX * 2, height - trimY * 2, enhanceNightContrast: true))
                        RecordVote(text, conf, branchNote == "主解碼" ? "去邊框強化" : $"去邊框·{branchNote}");
                }

                // Auto deskew test (-7 deg and +7 deg) for angled roadside camera shots
                foreach (double angle in new[] { -7.0, 7.0 })
                {
                    var rotated = Services.ForensicImageEnhancer.CropRegion(
                        roiBgra, width, height, 0f, 0f, 1f, 1f,
                        upscaleFactor: 1.0, rotationDegrees: angle, maxDimension: 640);
                    foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(rotated.BgraPixels, rotated.Width, rotated.Height, 0, 0, rotated.Width, rotated.Height, enhanceNightContrast: true))
                        RecordVote(text, conf, branchNote == "主解碼" ? $"自動轉正({angle:+0;-0}°)" : $"轉正({angle:+0;-0}°)·{branchNote}");
                }
            }

            // Strategy B: Dedicated YOLOX-Tiny license plate detector inside ROI (ideal for wide car / bumper ROIs)
            if (_plateDetector is not null)
            {
                var plateBoxes = _plateDetector.DetectInRegion(roiBgra, width, height, 0, 0, width, height, confidenceThreshold: 0.22f);
                foreach (var pb in plateBoxes.Take(4))
                {
                    int padX = Math.Max(2, (int)MathF.Round(pb.Width * 0.08f));
                    int padY = Math.Max(2, (int)MathF.Round(pb.Height * 0.10f));
                    int px1 = Math.Clamp(pb.X - padX, 0, width - 2);
                    int py1 = Math.Clamp(pb.Y - padY, 0, height - 2);
                    int px2 = Math.Clamp(pb.X + pb.Width + padX, px1 + 2, width);
                    int py2 = Math.Clamp(pb.Y + pb.Height + padY, py1 + 2, height);
                    int pw = px2 - px1;
                    int ph = py2 - py1;
                    if (pw < 14 || ph < 7) continue;

                    foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, px1, py1, pw, ph, enhanceNightContrast: false))
                        RecordVote(text, conf, branchNote == "主解碼" ? "專用車牌定位" : $"車牌定位·{branchNote}");

                    foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, px1, py1, pw, ph, enhanceNightContrast: true))
                        RecordVote(text, conf, branchNote == "主解碼" ? "專用定位夜間強化" : $"車牌定位強化·{branchNote}");
                }
            }

            // Strategy C: DBNet text-region detection inside ROI (fallback / complementary consensus)
            if (_detSession is not null)
            {
                var textBoxes = DetectTextRegions(roiBgra, width, height, 0, 0, width, height);
                foreach (var tb in textBoxes.Take(8))
                {
                    if (tb.W < 14 || tb.H < 7) continue;

                    foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, tb.X, tb.Y, tb.W, tb.H, enhanceNightContrast: false))
                        RecordVote(text, conf, branchNote == "主解碼" ? "文字框定位" : $"文字框·{branchNote}");

                    foreach (var (text, conf, branchNote) in RecognizeTextCropTopK(roiBgra, width, height, tb.X, tb.Y, tb.W, tb.H, enhanceNightContrast: true))
                        RecordVote(text, conf, branchNote == "主解碼" ? "文字框夜間強化" : $"文字框強化·{branchNote}");
                }
            }

            // Rank candidates by combined confidence + multi-pass consensus bonus
            return votes
                .Select(kv =>
                {
                    var (bestConf, _, hits, bestNote) = kv.Value;
                    // Multi-pass consistency bonus (up to +14%)
                    float consensusBonus = MathF.Min(0.14f, (hits - 1) * 0.035f);
                    float finalConf = Math.Clamp(bestConf + consensusBonus, 0.05f, 0.99f);
                    string note = hits >= 2 ? $"{bestNote} · 一致命中 {hits} 次" : bestNote;
                    return new PlateCandidate(kv.Key, finalConf, hits, note);
                })
                .OrderByDescending(c => c.Confidence)
                .ThenByDescending(c => c.HitCount)
                .ThenByDescending(c => c.PlateNumber.Length)
                .Take(maxResults)
                .ToList();
        }
    }

    /// <summary>
    /// Searches for a Taiwan license plate inside the given normalized vehicle bounding box.
    /// </summary>
    public PlateRecognitionResult? RecognizeInVehicleRegion(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        DetectedBox vehicleBox)
    {
        if (_disposed || frameWidth <= 0 || frameHeight <= 0 || bgra.Length < frameWidth * frameHeight * 4)
            return null;

        // Expand slightly around the vehicle box to ensure front/rear bumper plates aren't clipped
        int vx1 = Math.Clamp((int)MathF.Floor((vehicleBox.X - vehicleBox.Width * 0.04f) * frameWidth), 0, frameWidth - 1);
        int vy1 = Math.Clamp((int)MathF.Floor((vehicleBox.Y - vehicleBox.Height * 0.02f) * frameHeight), 0, frameHeight - 1);
        int vx2 = Math.Clamp((int)MathF.Ceiling((vehicleBox.X + vehicleBox.Width * 1.04f) * frameWidth), vx1 + 1, frameWidth);
        int vy2 = Math.Clamp((int)MathF.Ceiling((vehicleBox.Y + vehicleBox.Height * 1.04f) * frameHeight), vy1 + 1, frameHeight);

        int roiW = vx2 - vx1;
        int roiH = vy2 - vy1;
        if (roiW < 40 || roiH < 28)
            return null;

        lock (_inferLock)
        {
            if (_disposed) return null;

            PlateRecognitionResult? best = null;

            // Stage 1: Dedicated YOLOX-Tiny license plate detector (immune to truck body lettering & signage)
            if (_plateDetector is not null)
            {
                best = TryFindPlateWithDedicatedDetector(bgra, frameWidth, frameHeight, vx1, vy1, roiW, roiH);
                if (best is not null && best.Confidence >= 0.72f)
                    return best;
            }

            // Stage 2: DBNet text detection fallback (full vehicle ROI + lower bumper zoom)
            if (_detSession is not null)
            {
                var dbBest = TryFindPlateInRoi(bgra, frameWidth, frameHeight, vx1, vy1, roiW, roiH);
                if (dbBest is not null && (best is null || dbBest.Confidence > best.Confidence))
                    best = dbBest;
                if (best is not null && best.Confidence >= 0.72f)
                    return best;

                // Bumper Zoom Fallback: for smaller / nighttime vehicles where the plate is tiny in the full car ROI,
                // zoom into the lower 40%..98% bumper zone (front/rear license plate area) and re-run detection!
                int by1 = Math.Clamp(vy1 + (int)(roiH * 0.38f), 0, frameHeight - 2);
                int by2 = Math.Clamp(vy2 + (int)(roiH * 0.04f), by1 + 2, frameHeight);
                int bH = by2 - by1;
                if (bH >= 20 && bH < roiH * 0.85f)
                {
                    var bumperBest = TryFindPlateInRoi(bgra, frameWidth, frameHeight, vx1, by1, roiW, bH);
                    if (bumperBest is not null && (best is null || bumperBest.Confidence > best.Confidence))
                        best = bumperBest;
                }
            }

            return best;
        }
    }

    private PlateRecognitionResult? TryFindPlateWithDedicatedDetector(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int roiX,
        int roiY,
        int roiW,
        int roiH)
    {
        var plateBoxes = _plateDetector!.DetectInRegion(bgra, frameWidth, frameHeight, roiX, roiY, roiW, roiH, confidenceThreshold: 0.25f);
        if (plateBoxes.Count == 0)
            return null;

        PlateRecognitionResult? best = null;
        float bestScore = 0f;

        foreach (var pb in plateBoxes.Take(4))
        {
            // Gentle padding ensures leading/trailing characters of 7-char Taiwan plates are never clipped
            int padX = Math.Max(2, (int)MathF.Round(pb.Width * 0.08f));
            int padY = Math.Max(2, (int)MathF.Round(pb.Height * 0.10f));
            int px1 = Math.Clamp(roiX + pb.X - padX, 0, frameWidth - 2);
            int py1 = Math.Clamp(roiY + pb.Y - padY, 0, frameHeight - 2);
            int px2 = Math.Clamp(roiX + pb.X + pb.Width + padX, px1 + 2, frameWidth);
            int py2 = Math.Clamp(roiY + pb.Y + pb.Height + padY, py1 + 2, frameHeight);

            int pw = px2 - px1;
            int ph = py2 - py1;
            if (pw < 14 || ph < 7)
                continue;

            var (rawText, recConf) = RecognizeTextCrop(bgra, frameWidth, frameHeight, px1, py1, pw, ph, enhanceNightContrast: false);
            TryUpdateBest(rawText, recConf, px1, py1, pw, ph, frameWidth, frameHeight, ref best, ref bestScore);

            if (best is null || recConf < 0.80f)
            {
                var (enhText, enhConf) = RecognizeTextCrop(bgra, frameWidth, frameHeight, px1, py1, pw, ph, enhanceNightContrast: true);
                TryUpdateBest(enhText, enhConf, px1, py1, pw, ph, frameWidth, frameHeight, ref best, ref bestScore);
            }

            // Tight inner crop pass (strips dark license plate border frame if needed)
            if (best is null || best.Confidence < 0.72f)
            {
                int ix1 = Math.Clamp(roiX + pb.X, 0, frameWidth - 2);
                int iy1 = Math.Clamp(roiY + pb.Y, 0, frameHeight - 2);
                int ix2 = Math.Clamp(roiX + pb.X + pb.Width, ix1 + 2, frameWidth);
                int iy2 = Math.Clamp(roiY + pb.Y + pb.Height, iy1 + 2, frameHeight);
                int iw = ix2 - ix1;
                int ih = iy2 - iy1;
                if (iw >= 14 && ih >= 7 && (iw != pw || ih != ph))
                {
                    var (innerText, innerConf) = RecognizeTextCrop(bgra, frameWidth, frameHeight, ix1, iy1, iw, ih, enhanceNightContrast: true);
                    TryUpdateBest(innerText, innerConf, ix1, iy1, iw, ih, frameWidth, frameHeight, ref best, ref bestScore);
                }
            }
        }

        return best;
    }

    private PlateRecognitionResult? TryFindPlateInRoi(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int roiX,
        int roiY,
        int roiW,
        int roiH)
    {
        var textBoxes = DetectTextRegions(bgra, frameWidth, frameHeight, roiX, roiY, roiW, roiH);
        if (textBoxes.Count == 0)
            return null;

        PlateRecognitionResult? best = null;
        float bestScore = 0f;

        // Evaluate up to 8 most plate-like text regions inside the ROI
        foreach (var tb in textBoxes.Take(8))
        {
            int px1 = Math.Clamp(roiX + tb.X, 0, frameWidth - 2);
            int py1 = Math.Clamp(roiY + tb.Y, 0, frameHeight - 2);
            int px2 = Math.Clamp(roiX + tb.X + tb.W, px1 + 2, frameWidth);
            int py2 = Math.Clamp(roiY + tb.Y + tb.H, py1 + 2, frameHeight);

            int pw = px2 - px1;
            int ph = py2 - py1;
            if (pw < 14 || ph < 7)
                continue;

            // Pass 1: Smooth Bilinear crop recognition
            var (rawText, recConf) = RecognizeTextCrop(bgra, frameWidth, frameHeight, px1, py1, pw, ph, enhanceNightContrast: false);
            TryUpdateBest(rawText, recConf, px1, py1, pw, ph, frameWidth, frameHeight, ref best, ref bestScore);

            // Pass 2: Nighttime glare / low-contrast enhancement pass (percentile contrast stretch + highlight gamma + sharpen)
            if (best is null || recConf < 0.78f)
            {
                var (enhText, enhConf) = RecognizeTextCrop(bgra, frameWidth, frameHeight, px1, py1, pw, ph, enhanceNightContrast: true);
                TryUpdateBest(enhText, enhConf, px1, py1, pw, ph, frameWidth, frameHeight, ref best, ref bestScore);
            }
        }

        return best;
    }

    private static void TryUpdateBest(
        string rawText,
        float recConf,
        int px1,
        int py1,
        int pw,
        int ph,
        int frameWidth,
        int frameHeight,
        ref PlateRecognitionResult? best,
        ref float bestScore)
    {
        if (recConf < 0.45f || string.IsNullOrWhiteSpace(rawText))
            return;

        if (TaiwanPlateFormatter.TryNormalize(rawText, recConf, out var plate, out float qualityScore))
        {
            // Prefer complete 7-char plates over truncated 5/6-char reads
            float lenBonus = plate.Length >= 8 ? 1.15f : 1.0f;
            float combined = recConf * qualityScore * lenBonus;
            if (combined > bestScore)
            {
                bestScore = combined;
                best = new PlateRecognitionResult(
                    plate,
                    Math.Clamp(recConf, 0f, 1f),
                    px1 / (float)frameWidth,
                    py1 / (float)frameHeight,
                    pw / (float)frameWidth,
                    ph / (float)frameHeight);
            }
        }
    }

    private readonly record struct PixelRect(int X, int Y, int W, int H, float Score);

    private List<PixelRect> DetectTextRegions(byte[] bgra, int frameWidth, int frameHeight, int roiX, int roiY, int roiW, int roiH)
    {
        if (_detSession is null)
            return [];

        float scale = MathF.Min(DetW / (float)roiW, DetH / (float)roiH);
        int dstW = Math.Clamp((int)MathF.Round(roiW * scale), 1, DetW);
        int dstH = Math.Clamp((int)MathF.Round(roiH * scale), 1, DetH);
        float invScale = 1f / scale;

        Array.Clear(_detInputBuffer, 0, _detInputBuffer.Length);
        int plane = DetW * DetH;

        for (int dy = 0; dy < dstH; dy++)
        {
            float fy = roiY + (dy + 0.5f) * invScale - 0.5f;
            int dstRow = dy * DetW;

            for (int dx = 0; dx < dstW; dx++)
            {
                float fx = roiX + (dx + 0.5f) * invScale - 0.5f;
                SampleBilinearBgr(bgra, frameWidth, frameHeight, fx, fy, out float b, out float g, out float r);
                int dp = dstRow + dx;

                _detInputBuffer[dp] = (r / 255f - DetMean[0]) / DetStd[0];
                _detInputBuffer[plane + dp] = (g / 255f - DetMean[1]) / DetStd[1];
                _detInputBuffer[plane * 2 + dp] = (b / 255f - DetMean[2]) / DetStd[2];
            }
        }

        var tensor = new DenseTensor<float>(_detInputBuffer, [1, 3, DetH, DetW]);
        using var results = _detSession.Run([NamedOnnxValue.CreateFromTensor(_detInputName, tensor)]);
        var probTensor = results.First(r => r.Name == _detOutputName).AsTensor<float>();
        var prob = probTensor is DenseTensor<float> d ? d.Buffer.Span : probTensor.ToArray().AsSpan();

        if (prob.Length < DetW * DetH)
            return [];

        // Extract connected components over probability map inside valid region [0..dstW, 0..dstH]
        // Lowered threshold (0.22) improves recall on nighttime reflective / distant plates
        const float threshold = 0.22f;
        var visited = new bool[dstW * dstH];
        var queue = new Queue<int>(128);
        var boxes = new List<PixelRect>(12);

        for (int y = 0; y < dstH; y++)
        {
            int pRow = y * DetW;
            int vRow = y * dstW;
            for (int x = 0; x < dstW; x++)
            {
                int vi = vRow + x;
                if (visited[vi] || prob[pRow + x] < threshold)
                    continue;

                visited[vi] = true;
                queue.Clear();
                queue.Enqueue(vi);

                int minX = x, maxX = x, minY = y, maxY = y;
                int area = 0;
                float sumProb = 0f;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int cy = cur / dstW;
                    int cx = cur - cy * dstW;
                    area++;
                    sumProb += prob[cy * DetW + cx];

                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    if (cx > 0)
                    {
                        int n = cur - 1;
                        if (!visited[n] && prob[cy * DetW + (cx - 1)] >= threshold) { visited[n] = true; queue.Enqueue(n); }
                    }
                    if (cx + 1 < dstW)
                    {
                        int n = cur + 1;
                        if (!visited[n] && prob[cy * DetW + (cx + 1)] >= threshold) { visited[n] = true; queue.Enqueue(n); }
                    }
                    if (cy > 0)
                    {
                        int n = cur - dstW;
                        if (!visited[n] && prob[(cy - 1) * DetW + cx] >= threshold) { visited[n] = true; queue.Enqueue(n); }
                    }
                    if (cy + 1 < dstH)
                    {
                        int n = cur + dstW;
                        if (!visited[n] && prob[(cy + 1) * DetW + cx] >= threshold) { visited[n] = true; queue.Enqueue(n); }
                    }
                }

                if (area < 9)
                    continue;

                int bw = maxX - minX + 1;
                int bh = maxY - minY + 1;
                float aspect = bw / (float)Math.Max(1, bh);
                // Taiwan license plates are wider than tall (~1.1 to 7.0 depending on camera angle)
                if (aspect < 1.10f || aspect > 7.5f)
                    continue;

                float meanProb = sumProb / area;
                if (meanProb < 0.32f)
                    continue;

                // Generous horizontal unclip so leading/trailing characters of 7-char plates are never clipped
                float padX = bw * 0.22f + 3f;
                float padY = bh * 0.30f + 2.5f;

                int rx1 = Math.Clamp((int)MathF.Floor((minX - padX) * invScale), 0, roiW - 1);
                int ry1 = Math.Clamp((int)MathF.Floor((minY - padY) * invScale), 0, roiH - 1);
                int rx2 = Math.Clamp((int)MathF.Ceiling((maxX + 1 + padX) * invScale), rx1 + 1, roiW);
                int ry2 = Math.Clamp((int)MathF.Ceiling((maxY + 1 + padY) * invScale), ry1 + 1, roiH);

                float aspectFitness = aspect is >= 1.5f and <= 4.5f ? 1.25f : 0.9f;
                boxes.Add(new PixelRect(rx1, ry1, rx2 - rx1, ry2 - ry1, meanProb * aspectFitness));
            }
        }

        boxes.Sort((a, b) => b.Score.CompareTo(a.Score));
        return boxes;
    }

    private (string Text, float Confidence) RecognizeTextCrop(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int x,
        int y,
        int w,
        int h,
        bool enhanceNightContrast)
    {
        float ratio = w / (float)Math.Max(1, h);
        int targetW = Math.Clamp((int)MathF.Ceiling(RecH * ratio), 12, RecW);

        // Zero-fill corresponds to 127.5 gray after (v/255 - 0.5)/0.5 normalization
        Array.Clear(_recInputBuffer, 0, _recInputBuffer.Length);
        int plane = RecH * RecW;

        if (!enhanceNightContrast)
        {
            for (int dy = 0; dy < RecH; dy++)
            {
                float fy = y + (dy + 0.5f) * h / RecH - 0.5f;
                int dstRow = dy * RecW;

                for (int dx = 0; dx < targetW; dx++)
                {
                    float fx = x + (dx + 0.5f) * w / targetW - 0.5f;
                    SampleBilinearBgr(bgra, frameWidth, frameHeight, fx, fy, out float b, out float g, out float r);
                    int dp = dstRow + dx;

                    _recInputBuffer[dp] = (b / 255f - 0.5f) / 0.5f;
                    _recInputBuffer[plane + dp] = (g / 255f - 0.5f) / 0.5f;
                    _recInputBuffer[plane * 2 + dp] = (r / 255f - 0.5f) / 0.5f;
                }
            }
        }
        else
        {
            // Nighttime plate enhancement: Bilinear upscale -> luma percentile contrast stretch -> highlight gamma -> 3x3 unsharp
            int count = RecH * targetW;
            var luma = new float[count];
            var sorted = new float[count];

            for (int dy = 0; dy < RecH; dy++)
            {
                float fy = y + (dy + 0.5f) * h / RecH - 0.5f;
                int rowOff = dy * targetW;
                for (int dx = 0; dx < targetW; dx++)
                {
                    float fx = x + (dx + 0.5f) * w / targetW - 0.5f;
                    SampleBilinearBgr(bgra, frameWidth, frameHeight, fx, fy, out float b, out float g, out float r);
                    float yVal = 0.114f * b + 0.587f * g + 0.299f * r;
                    luma[rowOff + dx] = yVal;
                    sorted[rowOff + dx] = yVal;
                }
            }

            Array.Sort(sorted);
            float low = sorted[Math.Clamp((int)(count * 0.03f), 0, count - 1)];
            float high = sorted[Math.Clamp((int)(count * 0.97f), 0, count - 1)];
            float spanVal = MathF.Max(12f, high - low);

            // Stretch + gamma > 1.0 darkens washed-out white reflective night plates so dark characters pop
            float avgNorm = ((low + high) * 0.5f) / 255f;
            float gamma = avgNorm > 0.55f ? 1.45f : 0.95f;

            var stretched = new float[count];
            for (int i = 0; i < count; i++)
            {
                float n = Math.Clamp((luma[i] - low) / spanVal, 0f, 1f);
                stretched[i] = MathF.Pow(n, gamma);
            }

            // Light 3x3 unsharp mask to crisp blurred character strokes
            for (int dy = 0; dy < RecH; dy++)
            {
                int dstRow = dy * RecW;
                int rowOff = dy * targetW;
                int upOff = Math.Max(0, dy - 1) * targetW;
                int dnOff = Math.Min(RecH - 1, dy + 1) * targetW;

                for (int dx = 0; dx < targetW; dx++)
                {
                    int lx = Math.Max(0, dx - 1);
                    int rx = Math.Min(targetW - 1, dx + 1);
                    float c = stretched[rowOff + dx];
                    float blur = (stretched[upOff + dx] + stretched[dnOff + dx] +
                                  stretched[rowOff + lx] + stretched[rowOff + rx] + c * 4f) * 0.125f;
                    float sharp = Math.Clamp(c + (c - blur) * 1.15f, 0f, 1f);
                    float norm = (sharp - 0.5f) / 0.5f;

                    int dp = dstRow + dx;
                    _recInputBuffer[dp] = norm;
                    _recInputBuffer[plane + dp] = norm;
                    _recInputBuffer[plane * 2 + dp] = norm;
                }
            }
        }

        var tensor = new DenseTensor<float>(_recInputBuffer, [1, 3, RecH, RecW]);
        using var results = _recSession.Run([NamedOnnxValue.CreateFromTensor(_recInputName, tensor)]);
        var outTensor = results.First(r => r.Name == _recOutputName).AsTensor<float>();

        int timeSteps = outTensor.Dimensions[1];
        int numClasses = outTensor.Dimensions[2];
        var span = outTensor is DenseTensor<float> dense ? dense.Buffer.Span : outTensor.ToArray().AsSpan();

        var sb = new StringBuilder(16);
        int prevIdx = 0;
        float confSum = 0f;
        int charCount = 0;

        for (int t = 0; t < timeSteps; t++)
        {
            int rowOffset = t * numClasses;
            int bestIdx = 0;
            float bestProb = span[rowOffset];
            for (int c = 1; c < numClasses; c++)
            {
                float p = span[rowOffset + c];
                if (p > bestProb)
                {
                    bestProb = p;
                    bestIdx = c;
                }
            }

            // CTC greedy decode: collapse duplicates & ignore blank (0)
            if (bestIdx > 0 && bestIdx != prevIdx && bestIdx < _dictChars.Length)
            {
                sb.Append(_dictChars[bestIdx]);
                confSum += bestProb;
                charCount++;
            }
            prevIdx = bestIdx;
        }

        float avgConf = charCount > 0 ? confSum / charCount : 0f;
        return (sb.ToString(), avgConf);
    }

    /// <summary>
    /// Runs PP-OCRv3 recognition and expands Top-K plausible alphanumeric alternatives at uncertain CTC positions
    /// so forensic analysis can present a ranked list of possible license plate numbers.
    /// </summary>
    private List<(string Text, float Confidence, string Note)> RecognizeTextCropTopK(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int x,
        int y,
        int w,
        int h,
        bool enhanceNightContrast)
    {
        PrepareRecInputBuffer(bgra, frameWidth, frameHeight, x, y, w, h, enhanceNightContrast);

        var tensor = new DenseTensor<float>(_recInputBuffer, [1, 3, RecH, RecW]);
        using var results = _recSession.Run([NamedOnnxValue.CreateFromTensor(_recInputName, tensor)]);
        var outTensor = results.First(r => r.Name == _recOutputName).AsTensor<float>();

        int timeSteps = outTensor.Dimensions[1];
        int numClasses = outTensor.Dimensions[2];
        var span = outTensor is DenseTensor<float> dense ? dense.Buffer.Span : outTensor.ToArray().AsSpan();

        // Collect per-character slot top-1 and runner-up alphanumeric choices
        var slots = new List<(char TopChar, float TopProb, char AltChar, float AltProb)>(16);
        int prevIdx = 0;

        for (int t = 0; t < timeSteps; t++)
        {
            int rowOffset = t * numClasses;
            int bestIdx = 0;
            float bestProb = span[rowOffset];
            int secondIdx = 0;
            float secondProb = 0f;

            for (int c = 1; c < numClasses; c++)
            {
                float p = span[rowOffset + c];
                if (p > bestProb)
                {
                    if (bestIdx > 0)
                    {
                        secondIdx = bestIdx;
                        secondProb = bestProb;
                    }
                    bestProb = p;
                    bestIdx = c;
                }
                else if (p > secondProb)
                {
                    secondProb = p;
                    secondIdx = c;
                }
            }

            if (bestIdx > 0 && bestIdx != prevIdx && bestIdx < _dictChars.Length)
            {
                char topCh = ExtractAlnumChar(_dictChars[bestIdx]);
                char altCh = secondIdx > 0 && secondIdx < _dictChars.Length
                    ? ExtractAlnumChar(_dictChars[secondIdx])
                    : '\0';

                if (topCh != '\0')
                {
                    slots.Add((topCh, bestProb, altCh, secondProb));
                }
            }
            prevIdx = bestIdx;
        }

        if (slots.Count == 0)
            return [];

        var output = new List<(string Text, float Confidence, string Note)>(8);
        var baseChars = slots.Select(s => s.TopChar).ToArray();
        float baseConf = slots.Average(s => s.TopProb);
        output.Add((new string(baseChars), baseConf, "主解碼"));

        // Expand up to 4 most ambiguous positions where runner-up probability is significant (>= 0.12)
        var ambiguous = slots
            .Select((s, idx) => (Slot: s, Index: idx))
            .Where(x => x.Slot.AltChar != '\0' && x.Slot.AltChar != x.Slot.TopChar && x.Slot.AltProb >= 0.12f)
            .OrderByDescending(x => x.Slot.AltProb)
            .Take(4)
            .ToList();

        foreach (var amb in ambiguous)
        {
            var variant = (char[])baseChars.Clone();
            variant[amb.Index] = amb.Slot.AltChar;
            float vConf = Math.Clamp(baseConf - (amb.Slot.TopProb - amb.Slot.AltProb) / Math.Max(1, slots.Count), 0.1f, 0.98f);
            output.Add((new string(variant), vConf, $"第{amb.Index + 1}碼推測({amb.Slot.TopChar}→{amb.Slot.AltChar})"));
        }

        // Also test combining top-2 ambiguous slots if both are very close
        if (ambiguous.Count >= 2 && ambiguous[1].Slot.AltProb >= 0.22f)
        {
            var variant = (char[])baseChars.Clone();
            variant[ambiguous[0].Index] = ambiguous[0].Slot.AltChar;
            variant[ambiguous[1].Index] = ambiguous[1].Slot.AltChar;
            float penalty = ((ambiguous[0].Slot.TopProb - ambiguous[0].Slot.AltProb) +
                             (ambiguous[1].Slot.TopProb - ambiguous[1].Slot.AltProb)) / Math.Max(1, slots.Count);
            output.Add((new string(variant), Math.Clamp(baseConf - penalty, 0.1f, 0.95f), "雙碼推測"));
        }

        return output;
    }

    private static char ExtractAlnumChar(string s)
    {
        if (string.IsNullOrEmpty(s)) return '\0';
        char c = char.ToUpperInvariant(s[0]);
        return (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') ? c : '\0';
    }

    private void PrepareRecInputBuffer(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int x,
        int y,
        int w,
        int h,
        bool enhanceNightContrast)
    {
        float ratio = w / (float)Math.Max(1, h);
        int targetW = Math.Clamp((int)MathF.Ceiling(RecH * ratio), 12, RecW);

        Array.Clear(_recInputBuffer, 0, _recInputBuffer.Length);
        int plane = RecH * RecW;

        if (!enhanceNightContrast)
        {
            for (int dy = 0; dy < RecH; dy++)
            {
                float fy = y + (dy + 0.5f) * h / RecH - 0.5f;
                int dstRow = dy * RecW;

                for (int dx = 0; dx < targetW; dx++)
                {
                    float fx = x + (dx + 0.5f) * w / targetW - 0.5f;
                    SampleBilinearBgr(bgra, frameWidth, frameHeight, fx, fy, out float b, out float g, out float r);
                    int dp = dstRow + dx;

                    _recInputBuffer[dp] = (b / 255f - 0.5f) / 0.5f;
                    _recInputBuffer[plane + dp] = (g / 255f - 0.5f) / 0.5f;
                    _recInputBuffer[plane * 2 + dp] = (r / 255f - 0.5f) / 0.5f;
                }
            }
            return;
        }

        int count = RecH * targetW;
        var luma = new float[count];
        var sorted = new float[count];

        for (int dy = 0; dy < RecH; dy++)
        {
            float fy = y + (dy + 0.5f) * h / RecH - 0.5f;
            int rowOff = dy * targetW;
            for (int dx = 0; dx < targetW; dx++)
            {
                float fx = x + (dx + 0.5f) * w / targetW - 0.5f;
                SampleBilinearBgr(bgra, frameWidth, frameHeight, fx, fy, out float b, out float g, out float r);
                float yVal = 0.114f * b + 0.587f * g + 0.299f * r;
                luma[rowOff + dx] = yVal;
                sorted[rowOff + dx] = yVal;
            }
        }

        Array.Sort(sorted);
        float low = sorted[Math.Clamp((int)(count * 0.03f), 0, count - 1)];
        float high = sorted[Math.Clamp((int)(count * 0.97f), 0, count - 1)];
        float spanVal = MathF.Max(12f, high - low);
        float avgNorm = ((low + high) * 0.5f) / 255f;
        float gamma = avgNorm > 0.55f ? 1.45f : 0.95f;

        var stretched = new float[count];
        for (int i = 0; i < count; i++)
        {
            float n = Math.Clamp((luma[i] - low) / spanVal, 0f, 1f);
            stretched[i] = MathF.Pow(n, gamma);
        }

        for (int dy = 0; dy < RecH; dy++)
        {
            int dstRow = dy * RecW;
            int rowOff = dy * targetW;
            int upOff = Math.Max(0, dy - 1) * targetW;
            int dnOff = Math.Min(RecH - 1, dy + 1) * targetW;

            for (int dx = 0; dx < targetW; dx++)
            {
                int lx = Math.Max(0, dx - 1);
                int rx = Math.Min(targetW - 1, dx + 1);
                float c = stretched[rowOff + dx];
                float blur = (stretched[upOff + dx] + stretched[dnOff + dx] +
                              stretched[rowOff + lx] + stretched[rowOff + rx] + c * 4f) * 0.125f;
                float sharp = Math.Clamp(c + (c - blur) * 1.15f, 0f, 1f);
                float norm = (sharp - 0.5f) / 0.5f;

                int dp = dstRow + dx;
                _recInputBuffer[dp] = norm;
                _recInputBuffer[plane + dp] = norm;
                _recInputBuffer[plane * 2 + dp] = norm;
            }
        }
    }

    private static void SampleBilinearBgr(
        byte[] bgra,
        int width,
        int height,
        float fx,
        float fy,
        out float b,
        out float g,
        out float r)
    {
        fx = Math.Clamp(fx, 0f, width - 1.001f);
        fy = Math.Clamp(fy, 0f, height - 1.001f);

        int x0 = (int)fx;
        int y0 = (int)fy;
        int x1 = Math.Min(width - 1, x0 + 1);
        int y1 = Math.Min(height - 1, y0 + 1);

        float tx = fx - x0;
        float ty = fy - y0;
        float itx = 1f - tx;
        float ity = 1f - ty;

        int row0 = y0 * width * 4;
        int row1 = y1 * width * 4;
        int p00 = row0 + x0 * 4;
        int p10 = row0 + x1 * 4;
        int p01 = row1 + x0 * 4;
        int p11 = row1 + x1 * 4;

        float w00 = itx * ity;
        float w10 = tx * ity;
        float w01 = itx * ty;
        float w11 = tx * ty;

        b = bgra[p00] * w00 + bgra[p10] * w10 + bgra[p01] * w01 + bgra[p11] * w11;
        g = bgra[p00 + 1] * w00 + bgra[p10 + 1] * w10 + bgra[p01 + 1] * w01 + bgra[p11 + 1] * w11;
        r = bgra[p00 + 2] * w00 + bgra[p10 + 2] * w10 + bgra[p01 + 2] * w01 + bgra[p11 + 2] * w11;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_inferLock)
        {
            _plateDetector?.Dispose();
            _detSession?.Dispose();
            _recSession.Dispose();
        }
    }
}

/// <summary>
/// Normalizes raw OCR strings into standard Taiwan license plate formats (6 or 7 alphanumeric characters)
/// and repairs common OCR confusions (O/0, I/1, B/8, S/5, Z/2, G/6) based on expected letter/digit slots.
/// </summary>
public static class TaiwanPlateFormatter
{
    private readonly record struct PlatePattern(string Mask, int DashPos, float BasePriority);

    // Complete Taiwan (ROC) license plate format definitions:
    // L = Letter (A-Z), D = Digit (0-9)
    private static readonly PlatePattern[] Patterns =
    [
        // New 7-char cars / EVs / heavy motorcycles
        new("LLLDDDD", 3, 1.00f), // ABC-1234

        // Classic 6-char cars (2-char prefix + 4 digits, including mixed digit+letter like 7D-4529, A7-1234)
        new("LLDDDD",  2, 0.97f), // AB-1234
        new("DLDDDD",  2, 0.97f), // 7D-4529 (classic Taiwan mixed prefix)
        new("LDDDDD",  2, 0.96f), // A7-1234 (classic Taiwan mixed prefix)

        // Classic 6-char cars (4 digits + 2-char suffix, including mixed like 4529-7D, 1234-A7)
        new("DDDDLL",  4, 0.97f), // 1234-AB
        new("DDDDDL",  4, 0.96f), // 4529-7D
        new("DDDDLD",  4, 0.96f), // 1234-A7

        // 6-char motorcycles / scooters (standard + classic mixed prefix/suffix)
        new("LLLDDD",  3, 0.96f), // ABC-123
        new("DDDLLL",  3, 0.95f), // 123-ABC
        new("LLDDDD",  3, 0.92f), // AB1-234 (fallback)
        new("LDLDDD",  3, 0.93f), // A2B-123
        new("DLLDDD",  3, 0.93f), // 2AB-123
        new("DDLDDD",  3, 0.92f), // 23A-123
        new("DDDLLD",  3, 0.92f), // 123-AB4
        new("DDDDLL",  3, 0.90f), // 123-4AB

        // Special / commercial / older 5-char plates
        new("LLDDD",   2, 0.85f), // AB-123
        new("DLDDD",   2, 0.85f), // 7D-123
        new("LDDDD",   2, 0.84f), // A7-123
        new("DDDLL",   3, 0.85f), // 123-AB
        new("DDDDL",   3, 0.84f), // 123-7D
        new("DDDLD",   3, 0.84f), // 123-A7
    ];

    public static bool TryNormalize(string rawText, float rawConfidence, out string normalized, out float qualityScore)
    {
        normalized = string.Empty;
        qualityScore = 0f;

        if (string.IsNullOrWhiteSpace(rawText))
            return false;

        // Keep only ASCII alphanumeric characters
        var cleanChars = new List<char>(rawText.Length);
        foreach (char c in rawText.ToUpperInvariant())
        {
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                cleanChars.Add(c);
        }

        if (cleanChars.Count < 5 || cleanChars.Count > 8)
            return false;

        // If 8 chars (e.g. a stray border artifact at start/end), also test 7-char substrings
        var candidates = new List<string>(3);
        if (cleanChars.Count <= 7)
        {
            candidates.Add(new string(cleanChars.ToArray()));
        }
        else
        {
            var full = new string(cleanChars.ToArray());
            candidates.Add(full[..7]);
            candidates.Add(full[1..]);
        }

        string? bestPlate = null;
        float bestQuality = 0f;

        foreach (var cand in candidates)
        {
            foreach (var pattern in Patterns)
            {
                if (pattern.Mask.Length != cand.Length)
                    continue;

                // 5-char plates require higher confidence to avoid false positives
                if (cand.Length == 5 && rawConfidence < 0.72f)
                    continue;

                if (TryFitPattern(cand, pattern, out var fitted, out int corrections))
                {
                    if (corrections > 2)
                        continue;

                    float q = pattern.BasePriority - corrections * 0.12f;
                    if (q > bestQuality)
                    {
                        bestQuality = q;
                        bestPlate = fitted;
                    }
                }
            }
        }

        if (bestPlate is null)
            return false;

        normalized = bestPlate;
        qualityScore = Math.Clamp(bestQuality, 0.4f, 1.0f);
        return true;
    }

    /// <summary>
    /// Enumerates all plausible Taiwan license plate format interpretations for deep forensic ranking.
    /// </summary>
    public static List<(string Plate, float QualityScore)> EnumerateNormalized(string rawText, float rawConfidence)
    {
        var results = new Dictionary<string, float>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(rawText))
            return [];

        var cleanChars = new List<char>(rawText.Length);
        foreach (char c in rawText.ToUpperInvariant())
        {
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                cleanChars.Add(c);
        }

        if (cleanChars.Count < 5 || cleanChars.Count > 9)
            return [];

        var full = new string(cleanChars.ToArray());
        var substrings = new List<string>(6);
        if (full.Length <= 7)
        {
            substrings.Add(full);
        }
        else
        {
            for (int start = 0; start <= full.Length - 7; start++)
                substrings.Add(full.Substring(start, 7));
            if (full.Length == 8)
            {
                substrings.Add(full[..6]);
                substrings.Add(full[2..]);
            }
        }

        // Track the minimum correction count per substring so a native 0-correction plate (e.g. 7D-4529)
        // is never polluted by forced 1-2 char substitutions (like 7045-Z9 or TD-4529) from the exact same OCR read!
        foreach (var cand in substrings)
        {
            var matched = new List<(string Plate, int Corrections, float Quality)>(4);
            foreach (var pattern in Patterns)
            {
                if (pattern.Mask.Length != cand.Length)
                    continue;

                if (TryFitPattern(cand, pattern, out var fitted, out int corrections))
                {
                    if (corrections > 2)
                        continue;

                    // Stronger penalty for forced character substitutions so exact reads always rank #1
                    float q = Math.Clamp(pattern.BasePriority - corrections * 0.22f, 0.30f, 1.0f);
                    matched.Add((fitted, corrections, q));
                }
            }

            if (matched.Count == 0)
                continue;

            int minCorr = matched.Min(m => m.Corrections);
            // If exact 0-correction match exists, discard forced substitutions from this same OCR string
            int maxAllowedCorr = minCorr == 0 ? 0 : Math.Min(2, minCorr + 1);

            foreach (var m in matched)
            {
                if (m.Corrections > maxAllowedCorr)
                    continue;

                if (!results.TryGetValue(m.Plate, out var existing) || m.Quality > existing)
                    results[m.Plate] = m.Quality;
            }
        }

        return results.Select(kv => (kv.Key, kv.Value)).OrderByDescending(x => x.Value).ToList();
    }

    private static bool TryFitPattern(string text, PlatePattern pattern, out string formatted, out int corrections)
    {
        formatted = string.Empty;
        corrections = 0;
        var chars = new char[text.Length];

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (pattern.Mask[i] == 'L')
            {
                if (c is >= 'A' and <= 'Z')
                {
                    chars[i] = c;
                }
                else
                {
                    char mapped = c switch
                    {
                        '0' => 'Q',
                        '1' => 'L',
                        '2' => 'Z',
                        '5' => 'S',
                        '6' => 'G',
                        '8' => 'B',
                        _ => '\0'
                    };
                    if (mapped == '\0') return false;
                    chars[i] = mapped;
                    corrections++;
                }
            }
            else // Digit
            {
                if (c is >= '0' and <= '9')
                {
                    chars[i] = c;
                }
                else
                {
                    char mapped = c switch
                    {
                        'O' or 'D' or 'Q' => '0',
                        'I' or 'L' or 'T' => '1',
                        'Z' => '2',
                        'S' => '5',
                        'G' => '6',
                        'B' => '8',
                        _ => '\0'
                    };
                    if (mapped == '\0') return false;
                    chars[i] = mapped;
                    corrections++;
                }
            }
        }

        var raw = new string(chars);
        formatted = $"{raw[..pattern.DashPos]}-{raw[pattern.DashPos..]}";
        return true;
    }
}
