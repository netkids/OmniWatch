using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace OmniWatch.AI.Inference;

/// <summary>
/// Commercial-friendly (Apache-2.0) dedicated license plate detector powered by YOLOX-Tiny (640x640)
/// on ONNX Runtime DirectML GPU / CPU.
/// Model spec (plate_yolox_tiny_640.onnx, Megvii YOLOX Apache-2.0):
/// - Input: [1, 3, 640, 640] float32, RGB order, 0..255 (no /255), centered letterbox padded with 114.
/// - Output: [1, 8400, 6] float32, decoded [cx, cy, w, h, obj_conf, plate_cls_conf] in letterbox pixel space.
/// - Uses dual-scale detection (standard letterbox + 1:1 native-scale pass for crops &lt; 640px) so small vehicle
///   crops remain inside the detector's native training scale distribution.
/// </summary>
public sealed class YoloxPlateDetector : IDisposable
{
    public readonly record struct PlateBox(int X, int Y, int Width, int Height, float Confidence);

    private const int InputSize = 640;
    private const int NumAnchors = 8400; // 80*80 + 40*40 + 20*20
    private const int StrideRow = 6;     // cx, cy, w, h, obj_conf, cls0_conf

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _outputName;
    private readonly float[] _inputBuffer = new float[3 * InputSize * InputSize];
    private readonly Lock _inferLock = new();
    private bool _disposed;

    public string ExecutionProvider { get; }

    public YoloxPlateDetector(string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("找不到專用車牌偵測模型", modelPath);

        (_session, ExecutionProvider) = YoloxPersonVehicleDetector.CreateSession(modelPath);
        _inputName = _session.InputMetadata.Keys.First();
        _outputName = _session.OutputMetadata.Keys.First();
    }

    /// <summary>
    /// Detects license plate bounding boxes inside the specified ROI of a BGRA frame.
    /// Returned coordinates are relative to the ROI origin (0..roiW, 0..roiH).
    /// </summary>
    public List<PlateBox> DetectInRegion(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int roiX,
        int roiY,
        int roiW,
        int roiH,
        float confidenceThreshold = 0.28f,
        float nmsIouThreshold = 0.45f)
    {
        if (_disposed || roiW < 16 || roiH < 10 || frameWidth <= 0 || frameHeight <= 0 || bgra.Length < frameWidth * frameHeight * 4)
            return [];

        lock (_inferLock)
        {
            if (_disposed) return [];

            // Pass 1: standard centered letterbox filling the 640x640 canvas
            var candidates = RunSinglePassLocked(
                bgra, frameWidth, frameHeight, roiX, roiY, roiW, roiH,
                maxScale: null, confidenceThreshold);

            // Pass 2: 1:1 native-scale pass when the ROI is smaller than 640px (prevents blowing up tiny
            // car crops out of the training scale distribution, significantly boosting recall on small plates)
            if (Math.Max(roiW, roiH) < InputSize)
            {
                var nativeCandidates = RunSinglePassLocked(
                    bgra, frameWidth, frameHeight, roiX, roiY, roiW, roiH,
                    maxScale: 1.0f, confidenceThreshold);
                if (nativeCandidates.Count > 0)
                    candidates.AddRange(nativeCandidates);
            }

            if (candidates.Count == 0)
                return [];

            return ApplyNms(candidates, nmsIouThreshold);
        }
    }

    private List<PlateBox> RunSinglePassLocked(
        byte[] bgra,
        int frameWidth,
        int frameHeight,
        int roiX,
        int roiY,
        int roiW,
        int roiH,
        float? maxScale,
        float confidenceThreshold)
    {
        float scale = MathF.Min(InputSize / (float)roiW, InputSize / (float)roiH);
        if (maxScale.HasValue && scale > maxScale.Value)
            scale = maxScale.Value;

        int newW = Math.Clamp((int)MathF.Round(roiW * scale), 1, InputSize);
        int newH = Math.Clamp((int)MathF.Round(roiH * scale), 1, InputSize);
        float padX = (InputSize - newW) * 0.5f;
        float padY = (InputSize - newH) * 0.5f;
        int padXInt = (int)MathF.Round(padX);
        int padYInt = (int)MathF.Round(padY);

        Array.Fill(_inputBuffer, 114f);
        int planeSize = InputSize * InputSize;
        int planeG = planeSize;
        int planeB = planeSize * 2;

        // Bilinear sample into centered RGB CHW 0..255 float buffer
        float invScaleX = roiW / (float)newW;
        float invScaleY = roiH / (float)newH;

        for (int dy = 0; dy < newH; dy++)
        {
            float fy = roiY + (dy + 0.5f) * invScaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, frameHeight - 1);
            int y1 = Math.Min(frameHeight - 1, y0 + 1);
            float wy = Math.Clamp(fy - y0, 0f, 1f);
            float wy0 = 1f - wy;

            int row0 = y0 * frameWidth * 4;
            int row1 = y1 * frameWidth * 4;
            int dstRow = (padYInt + dy) * InputSize + padXInt;

            for (int dx = 0; dx < newW; dx++)
            {
                float fx = roiX + (dx + 0.5f) * invScaleX - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, frameWidth - 1);
                int x1 = Math.Min(frameWidth - 1, x0 + 1);
                float wx = Math.Clamp(fx - x0, 0f, 1f);
                float wx0 = 1f - wx;

                int p00 = row0 + x0 * 4;
                int p10 = row0 + x1 * 4;
                int p01 = row1 + x0 * 4;
                int p11 = row1 + x1 * 4;

                float w00 = wx0 * wy0;
                float w10 = wx * wy0;
                float w01 = wx0 * wy;
                float w11 = wx * wy;

                float b = bgra[p00] * w00 + bgra[p10] * w10 + bgra[p01] * w01 + bgra[p11] * w11;
                float g = bgra[p00 + 1] * w00 + bgra[p10 + 1] * w10 + bgra[p01 + 1] * w01 + bgra[p11 + 1] * w11;
                float r = bgra[p00 + 2] * w00 + bgra[p10 + 2] * w10 + bgra[p01 + 2] * w01 + bgra[p11 + 2] * w11;

                int dp = dstRow + dx;
                // open-lpr plate_yolox_tiny_640.onnx expects RGB order 0..255
                _inputBuffer[dp] = r;
                _inputBuffer[planeG + dp] = g;
                _inputBuffer[planeB + dp] = b;
            }
        }

        var inputTensor = new DenseTensor<float>(_inputBuffer, [1, 3, InputSize, InputSize]);
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, inputTensor)]);
        var outputTensor = results.First(r => r.Name == _outputName).AsTensor<float>();
        var span = outputTensor is DenseTensor<float> dense ? dense.Buffer.Span : outputTensor.ToArray().AsSpan();

        int rowWidth = outputTensor.Dimensions.Length == 3 ? outputTensor.Dimensions[2] : StrideRow;
        int anchors = outputTensor.Dimensions.Length == 3 ? outputTensor.Dimensions[1] : NumAnchors;
        if (rowWidth < 6 || span.Length < anchors * rowWidth)
            return [];

        var list = new List<PlateBox>(8);
        float invScale = 1f / scale;

        for (int i = 0; i < anchors; i++)
        {
            int off = i * rowWidth;
            float objConf = span[off + 4];
            if (objConf < confidenceThreshold)
                continue;

            float bestCls = span[off + 5];
            for (int c = 6; c < rowWidth; c++)
            {
                if (span[off + c] > bestCls)
                    bestCls = span[off + c];
            }

            float score = objConf * bestCls;
            if (score < confidenceThreshold)
                continue;

            // Output cx, cy, w, h are already decoded in letterboxed pixel coordinates
            float cx = span[off];
            float cy = span[off + 1];
            float bw = span[off + 2];
            float bh = span[off + 3];
            if (bw <= 2f || bh <= 2f)
                continue;

            float x1 = (cx - bw * 0.5f - padX) * invScale;
            float y1 = (cy - bh * 0.5f - padY) * invScale;
            float x2 = (cx + bw * 0.5f - padX) * invScale;
            float y2 = (cy + bh * 0.5f - padY) * invScale;

            int ix1 = Math.Clamp((int)MathF.Floor(x1), 0, roiW - 1);
            int iy1 = Math.Clamp((int)MathF.Floor(y1), 0, roiH - 1);
            int ix2 = Math.Clamp((int)MathF.Ceiling(x2), ix1 + 1, roiW);
            int iy2 = Math.Clamp((int)MathF.Ceiling(y2), iy1 + 1, roiH);

            int pw = ix2 - ix1;
            int ph = iy2 - iy1;
            if (pw < 12 || ph < 6)
                continue;

            list.Add(new PlateBox(ix1, iy1, pw, ph, score));
        }

        return list;
    }

    private static List<PlateBox> ApplyNms(List<PlateBox> boxes, float iouThreshold)
    {
        boxes.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));
        var kept = new List<PlateBox>(Math.Min(8, boxes.Count));

        foreach (var cand in boxes)
        {
            bool suppressed = false;
            foreach (var existing in kept)
            {
                if (ComputeIoU(cand, existing) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }

            if (!suppressed)
                kept.Add(cand);
        }

        return kept;
    }

    private static float ComputeIoU(PlateBox a, PlateBox b)
    {
        int x1 = Math.Max(a.X, b.X);
        int y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        int y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        int iw = Math.Max(0, x2 - x1);
        int ih = Math.Max(0, y2 - y1);
        float inter = iw * (float)ih;
        if (inter <= 0f)
            return 0f;

        float union = a.Width * (float)a.Height + b.Width * (float)b.Height - inter;
        return union > 0f ? inter / union : 0f;
    }

    public void Dispose()
    {
        lock (_inferLock)
        {
            if (_disposed) return;
            _disposed = true;
            _session.Dispose();
        }
    }
}
