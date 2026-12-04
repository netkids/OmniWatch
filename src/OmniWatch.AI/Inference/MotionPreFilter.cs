using System.Collections.Concurrent;

namespace OmniWatch.AI.Inference;

/// <summary>
/// Ultra-fast 32x24 grayscale grid motion pre-filter per camera channel.
/// Skips expensive ONNX inference on completely static scenes while still forcing periodic checks.
/// </summary>
public sealed class MotionPreFilter
{
    private const int GridW = 32;
    private const int GridH = 24;
    private const int GridSize = GridW * GridH;

    private sealed class ChannelState
    {
        public byte[]? LastGrid;
        public DateTime LastFullRunUtc = DateTime.MinValue;
    }

    private readonly ConcurrentDictionary<string, ChannelState> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns true if the frame has meaningful visual change or if the periodic refresh interval has elapsed.
    /// </summary>
    public bool ShouldAnalyze(string channelKey, byte[] bgra, int width, int height, double periodicFallbackSeconds = 5.0)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return false;

        var state = _states.GetOrAdd(channelKey, _ => new ChannelState());
        var grid = new byte[GridSize];

        for (int gy = 0; gy < GridH; gy++)
        {
            int sy = (int)((gy + 0.5) * height / GridH);
            if (sy >= height) sy = height - 1;
            int rowOffset = sy * width * 4;

            for (int gx = 0; gx < GridW; gx++)
            {
                int sx = (int)((gx + 0.5) * width / GridW);
                if (sx >= width) sx = width - 1;
                int p = rowOffset + sx * 4;
                // Fast BT.601 luma from BGRA
                int luma = (bgra[p] * 29 + bgra[p + 1] * 150 + bgra[p + 2] * 77) >> 8;
                grid[gy * GridW + gx] = (byte)luma;
            }
        }

        var now = DateTime.UtcNow;
        if (state.LastGrid is null)
        {
            state.LastGrid = grid;
            state.LastFullRunUtc = now;
            return true;
        }

        int changedCells = 0;
        int totalDiff = 0;
        var prev = state.LastGrid;
        for (int i = 0; i < GridSize; i++)
        {
            int d = Math.Abs(grid[i] - prev[i]);
            totalDiff += d;
            if (d >= 16)
                changedCells++;
        }

        // Update reference grid smoothly
        state.LastGrid = grid;

        double avgDiff = totalDiff / (double)GridSize;
        bool hasMotion = changedCells >= 8 || avgDiff >= 4.0;
        bool periodicDue = (now - state.LastFullRunUtc).TotalSeconds >= periodicFallbackSeconds;

        if (hasMotion || periodicDue)
        {
            state.LastFullRunUtc = now;
            return true;
        }

        return false;
    }

    public void ClearChannel(string channelKey) => _states.TryRemove(channelKey, out _);
}
