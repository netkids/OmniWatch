using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OmniWatch.AI.Models;

namespace OmniWatch.AI.Inference;

/// <summary>
/// Commercial-friendly (Apache-2.0) OpenCV Zoo YOLOX-S person &amp; vehicle detector powered by ONNX Runtime DirectML/CPU.
/// Model spec (object_detection_yolox_2022nov.onnx):
/// - Input: "images" [1, 3, 640, 640] float32, BGR order, 0..255 (no /255), top-left letterbox padded with 114.
/// - Output: "output" [1, 8400, 85] float32, raw grid offsets for strides [8, 16, 32] with Sigmoid already applied to obj/cls.
/// </summary>
public sealed class YoloxPersonVehicleDetector : IDisposable
{
    private const int InputSize = 640;
    private const int NumAnchors = 8400; // 80*80 + 40*40 + 20*20
    private const int StrideRow = 85;    // cx, cy, w, h, obj, 80 COCO classes

    private static readonly (int CocoId, DetectionCategory Category, string Label)[] TargetClasses =
    [
        (0, DetectionCategory.Person, "人員"),
        (1, DetectionCategory.Vehicle, "腳踏車"),
        (2, DetectionCategory.Vehicle, "汽車"),
        (3, DetectionCategory.Vehicle, "機車"),
        (5, DetectionCategory.Vehicle, "公車"),
        (7, DetectionCategory.Vehicle, "貨車"),
    ];

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _outputName;
    private readonly float[] _inputBuffer = new float[3 * InputSize * InputSize];
    private readonly float[] _gridX = new float[NumAnchors];
    private readonly float[] _gridY = new float[NumAnchors];
    private readonly float[] _gridStride = new float[NumAnchors];
    private readonly Lock _inferLock = new();
    private bool _disposed;

    public string ExecutionProvider { get; }

    public YoloxPersonVehicleDetector(string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("找不到 YOLOX 模型檔案", modelPath);

        (_session, ExecutionProvider) = CreateSession(modelPath);
        _inputName = _session.InputMetadata.Keys.First();
        _outputName = _session.OutputMetadata.Keys.First();

        BuildGridLookup();
    }

    internal static (InferenceSession Session, string Provider) CreateSession(string modelPath)
    {
        // Try DirectML GPU first (Windows AMD / Intel / NVIDIA)
        try
        {
            var dmlOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                EnableMemoryPattern = false // Required by DirectML EP
            };
            dmlOptions.AppendExecutionProvider_DML(0);
            return (new InferenceSession(modelPath, dmlOptions), "DirectML GPU");
        }
        catch
        {
            // Fallback gracefully to multi-threaded CPU
            var cpuOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6),
                InterOpNumThreads = 1
            };
            return (new InferenceSession(modelPath, cpuOptions), "CPU");
        }
    }

    private void BuildGridLookup()
    {
        int[] strides = [8, 16, 32];
        int idx = 0;
        foreach (int stride in strides)
        {
            int gridCount = InputSize / stride;
            for (int y = 0; y < gridCount; y++)
            {
                for (int x = 0; x < gridCount; x++)
                {
                    _gridX[idx] = x;
                    _gridY[idx] = y;
                    _gridStride[idx] = stride;
                    idx++;
                }
            }
        }
    }

    public List<DetectedBox> Detect(byte[] bgra, int width, int height, float confidenceThreshold = 0.45f, float iouThreshold = 0.45f)
    {
        if (_disposed || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return [];

        lock (_inferLock)
        {
            if (_disposed) return [];

            // Top-left letterbox resize into BGR CHW 0..255 float buffer padded with 114
            float scale = MathF.Min(InputSize / (float)width, InputSize / (float)height);
            int resizedW = Math.Clamp((int)MathF.Round(width * scale), 1, InputSize);
            int resizedH = Math.Clamp((int)MathF.Round(height * scale), 1, InputSize);

            Array.Fill(_inputBuffer, 114f);
            int planeSize = InputSize * InputSize;
            int planeG = planeSize;
            int planeR = planeSize * 2;

            float invScale = 1f / scale;
            for (int dy = 0; dy < resizedH; dy++)
            {
                int sy = Math.Min(height - 1, (int)(dy * invScale));
                int srcRow = sy * width * 4;
                int dstRow = dy * InputSize;

                for (int dx = 0; dx < resizedW; dx++)
                {
                    int sx = Math.Min(width - 1, (int)(dx * invScale));
                    int sp = srcRow + sx * 4;
                    int dp = dstRow + dx;
                    // OpenCV Zoo YOLOX expects BGR order 0..255
                    _inputBuffer[dp] = bgra[sp];              // B
                    _inputBuffer[planeG + dp] = bgra[sp + 1]; // G
                    _inputBuffer[planeR + dp] = bgra[sp + 2]; // R
                }
            }

            var inputTensor = new DenseTensor<float>(_inputBuffer, [1, 3, InputSize, InputSize]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(_inputName, inputTensor)
            };

            using var results = _session.Run(inputs);
            var outputTensor = results.First(r => r.Name == _outputName).AsTensor<float>();
            var span = outputTensor is DenseTensor<float> dense ? dense.Buffer.Span : outputTensor.ToArray().AsSpan();

            if (span.Length < NumAnchors * StrideRow)
                return [];

            var candidates = new List<RawDetection>(32);
            for (int i = 0; i < NumAnchors; i++)
            {
                int offset = i * StrideRow;
                float objConf = span[offset + 4];
                if (objConf < confidenceThreshold * 0.6f)
                    continue;

                float bestScore = 0f;
                int bestTargetIdx = -1;
                for (int t = 0; t < TargetClasses.Length; t++)
                {
                    float clsConf = span[offset + 5 + TargetClasses[t].CocoId];
                    float score = objConf * clsConf;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestTargetIdx = t;
                    }
                }

                if (bestTargetIdx < 0 || bestScore < confidenceThreshold)
                    continue;

                float stride = _gridStride[i];
                float cx = (span[offset] + _gridX[i]) * stride;
                float cy = (span[offset + 1] + _gridY[i]) * stride;
                float bw = MathF.Exp(Math.Clamp(span[offset + 2], -10f, 10f)) * stride;
                float bh = MathF.Exp(Math.Clamp(span[offset + 3], -10f, 10f)) * stride;

                float x1 = Math.Clamp((cx - bw * 0.5f) * invScale, 0f, width);
                float y1 = Math.Clamp((cy - bh * 0.5f) * invScale, 0f, height);
                float x2 = Math.Clamp((cx + bw * 0.5f) * invScale, 0f, width);
                float y2 = Math.Clamp((cy + bh * 0.5f) * invScale, 0f, height);

                float rw = x2 - x1;
                float rh = y2 - y1;
                if (rw < 10f || rh < 10f)
                    continue;

                var target = TargetClasses[bestTargetIdx];
                candidates.Add(new RawDetection(
                    target.Category,
                    target.Label,
                    bestScore,
                    x1 / width,
                    y1 / height,
                    rw / width,
                    rh / height));
            }

            return ApplyNms(candidates, iouThreshold);
        }
    }

    private static List<DetectedBox> ApplyNms(List<RawDetection> candidates, float iouThreshold)
    {
        if (candidates.Count == 0)
            return [];

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<DetectedBox>(candidates.Count);
        var suppressed = new bool[candidates.Count];

        for (int i = 0; i < candidates.Count; i++)
        {
            if (suppressed[i]) continue;
            var a = candidates[i];
            kept.Add(new DetectedBox(a.Category, a.Label, a.Score, a.X, a.Y, a.W, a.H));

            for (int j = i + 1; j < candidates.Count; j++)
            {
                if (suppressed[j]) continue;
                var b = candidates[j];
                if (a.Category != b.Category) continue;

                if (ComputeIoU(a, b) >= iouThreshold)
                    suppressed[j] = true;
            }
        }

        return kept;
    }

    private static float ComputeIoU(RawDetection a, RawDetection b)
    {
        float x1 = MathF.Max(a.X, b.X);
        float y1 = MathF.Max(a.Y, b.Y);
        float x2 = MathF.Min(a.X + a.W, b.X + b.W);
        float y2 = MathF.Min(a.Y + a.H, b.Y + b.H);

        float interW = MathF.Max(0f, x2 - x1);
        float interH = MathF.Max(0f, y2 - y1);
        float interArea = interW * interH;
        float unionArea = a.W * a.H + b.W * b.H - interArea;
        return unionArea > 0f ? interArea / unionArea : 0f;
    }

    private readonly record struct RawDetection(
        DetectionCategory Category,
        string Label,
        float Score,
        float X,
        float Y,
        float W,
        float H);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_inferLock)
        {
            _session.Dispose();
        }
    }
}
