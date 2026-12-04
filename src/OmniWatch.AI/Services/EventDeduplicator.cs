using OmniWatch.AI.Models;

namespace OmniWatch.AI.Services;

/// <summary>
/// Represents a deduplicated event group for UI display, keeping the best representative event
/// (longest valid plate + highest confidence) while tracking how many duplicate hits were merged.
/// </summary>
public sealed class DeduplicatedEventGroup
{
    public required AiDetectionEvent Representative { get; set; }
    public int MergedCount { get; set; } = 1;
    public long FirstTimestampUnix { get; set; }
    public long LastTimestampUnix { get; set; }
    public string? BestVideoPath { get; set; }
}

/// <summary>
/// Smart similarity &amp; deduplication engine for CCTV AI events:
/// - Fuzzy Taiwan license plate matching (Levenshtein distance &lt;= 2 / subsequence / shared 4-digit core)
///   so partial OCR jitter like BCZ-9006 / BEZ-9006 / CZ-9006 / BZ-9006 / BZ-906 collapses into ONE best event (BCZ-9006).
/// - Time-window deduplication for repeated Person / Vehicle detections on the same channel.
/// - Fast 32x24 grayscale frame fingerprint similarity to skip stationary parked cars during remote scan.
/// </summary>
public static class EventDeduplicator
{
    public static string NormalizePlate(string? plate)
    {
        if (string.IsNullOrWhiteSpace(plate)) return string.Empty;
        Span<char> buf = stackalloc char[plate.Length];
        int len = 0;
        foreach (char c in plate)
        {
            char u = char.ToUpperInvariant(c);
            if ((u >= 'A' && u <= 'Z') || (u >= '0' && u <= '9'))
                buf[len++] = u;
        }
        return new string(buf[..len]);
    }

    /// <summary>
    /// Returns true if two license plate strings very likely belong to the exact same vehicle
    /// despite partial OCR drops or 1-2 character confusions (e.g. BCZ-9006 vs CZ-9006 / BZ-906 / BEZ-9006).
    /// </summary>
    public static bool ArePlatesSimilar(string? plateA, string? plateB)
    {
        var a = NormalizePlate(plateA);
        var b = NormalizePlate(plateB);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b) return true;

        int dist = LevenshteinDistance(a, b);
        int minLen = Math.Min(a.Length, b.Length);
        int maxLen = Math.Max(a.Length, b.Length);

        // 1-2 edits on 5..7 char plates (covers BCZ9006 <-> BEZ9006, CZ9006, BZ9006, BZ906)
        if (minLen >= 5 && dist <= 2)
            return true;

        // If one is a clean subsequence of the other with at most 2 dropped chars
        if (maxLen - minLen <= 2 && (IsSubsequence(a, b) || IsSubsequence(b, a)))
            return true;

        // Same trailing 4-digit block (e.g. "9006") and at least 1 shared prefix letter
        var digitsA = ExtractDigits(a);
        var digitsB = ExtractDigits(b);
        if (digitsA.Length >= 4 && digitsA == digitsB)
        {
            var lettersA = ExtractLetters(a);
            var lettersB = ExtractLetters(b);
            if (lettersA.Any(c => lettersB.Contains(c)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Scores plate quality so complete 7-char plates with higher confidence always win as representative.
    /// </summary>
    public static double ScoreEventQuality(AiDetectionEvent ev)
    {
        double score = ev.Confidence;
        if (ev.Category == DetectionCategory.LicensePlate && !string.IsNullOrWhiteSpace(ev.PlateNumber))
        {
            var normLen = NormalizePlate(ev.PlateNumber).Length;
            // Strongly prefer full 7-char (ABC-1234) > 6-char > 5-char truncated reads
            score += normLen switch
            {
                7 => 2.0,
                6 => 1.2,
                _ => 0.4
            };
        }
        if (ev.HasLocalVideo)
            score += 0.35;
        return score;
    }

    /// <summary>
    /// Collapses duplicate / jittery events from a time-ordered list (newest-first or oldest-first)
    /// into clean deduplicated groups, preserving newest-first ordering.
    /// </summary>
    public static List<DeduplicatedEventGroup> CollapseDuplicates(
        IReadOnlyList<AiDetectionEvent> events,
        int plateWindowSeconds = 180,
        int objectWindowSeconds = 60)
    {
        if (events.Count == 0)
            return [];

        // Process chronologically (oldest -> newest) so sliding time windows chain naturally
        var ordered = events.OrderBy(e => e.TimestampUnix).ThenBy(e => e.Id).ToList();
        var groups = new List<DeduplicatedEventGroup>(ordered.Count);

        foreach (var ev in ordered)
        {
            DeduplicatedEventGroup? match = null;

            // Search backward through recent groups on the same endpoint + channel
            for (int i = groups.Count - 1; i >= 0; i--)
            {
                var g = groups[i];
                if (g.Representative.EndpointId != ev.EndpointId ||
                    g.Representative.ChannelIndex != ev.ChannelIndex)
                {
                    continue;
                }

                long gap = Math.Abs(ev.TimestampUnix - g.LastTimestampUnix);

                if (ev.Category == DetectionCategory.LicensePlate &&
                    g.Representative.Category == DetectionCategory.LicensePlate)
                {
                    if (gap <= plateWindowSeconds && ArePlatesSimilar(g.Representative.PlateNumber, ev.PlateNumber))
                    {
                        match = g;
                        break;
                    }
                }
                else if (ev.Category == g.Representative.Category)
                {
                    if (gap <= objectWindowSeconds)
                    {
                        match = g;
                        break;
                    }
                }
            }

            if (match is null)
            {
                groups.Add(new DeduplicatedEventGroup
                {
                    Representative = ev,
                    MergedCount = 1,
                    FirstTimestampUnix = ev.TimestampUnix,
                    LastTimestampUnix = ev.TimestampUnix,
                    BestVideoPath = ev.HasLocalVideo ? ev.VideoPath : null
                });
            }
            else
            {
                match.MergedCount++;
                match.FirstTimestampUnix = Math.Min(match.FirstTimestampUnix, ev.TimestampUnix);
                match.LastTimestampUnix = Math.Max(match.LastTimestampUnix, ev.TimestampUnix);
                if (string.IsNullOrWhiteSpace(match.BestVideoPath) && ev.HasLocalVideo)
                    match.BestVideoPath = ev.VideoPath;

                if (ScoreEventQuality(ev) > ScoreEventQuality(match.Representative))
                {
                    match.Representative = ev;
                }
            }
        }

        // Propagate best video path if winner didn't have one directly
        foreach (var g in groups)
        {
            if (!g.Representative.HasLocalVideo && !string.IsNullOrWhiteSpace(g.BestVideoPath))
            {
                g.Representative.VideoPath = g.BestVideoPath;
            }
        }

        // Return newest-first for UI display
        groups.Sort((a, b) => b.LastTimestampUnix.CompareTo(a.LastTimestampUnix));
        return groups;
    }

    /// <summary>
    /// Computes a compact 32x24 grayscale visual fingerprint for static-scene comparison.
    /// </summary>
    public static byte[] ComputeVisualFingerprint(byte[] bgra, int width, int height)
    {
        const int gw = 32;
        const int gh = 24;
        var grid = new byte[gw * gh];
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return grid;

        for (int gy = 0; gy < gh; gy++)
        {
            int sy = Math.Min(height - 1, (int)((gy + 0.5) * height / gh));
            int row = sy * width * 4;
            for (int gx = 0; gx < gw; gx++)
            {
                int sx = Math.Min(width - 1, (int)((gx + 0.5) * width / gw));
                int p = row + sx * 4;
                grid[gy * gw + gx] = (byte)((bgra[p] * 29 + bgra[p + 1] * 150 + bgra[p + 2] * 77) >> 8);
            }
        }
        return grid;
    }

    /// <summary>
    /// Returns true if two frames look virtually identical (e.g. a parked car that hasn't moved).
    /// </summary>
    public static bool AreFramesVisuallyStatic(byte[]? prevGrid, byte[] currentGrid)
    {
        if (prevGrid is null || prevGrid.Length != currentGrid.Length)
            return false;

        int changedCells = 0;
        int sumDiff = 0;
        for (int i = 0; i < currentGrid.Length; i++)
        {
            int d = Math.Abs(currentGrid[i] - prevGrid[i]);
            sumDiff += d;
            if (d >= 18)
                changedCells++;
        }

        double avgDiff = sumDiff / (double)currentGrid.Length;
        return changedCells < 12 && avgDiff < 5.0;
    }

    private static int LevenshteinDistance(string s, string t)
    {
        int n = s.Length, m = t.Length;
        Span<int> prev = stackalloc int[m + 1];
        Span<int> curr = stackalloc int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
            }
            curr.CopyTo(prev);
        }
        return prev[m];
    }

    private static bool IsSubsequence(string shorter, string longer)
    {
        if (shorter.Length > longer.Length) return false;
        int i = 0;
        for (int j = 0; j < longer.Length && i < shorter.Length; j++)
        {
            if (shorter[i] == longer[j]) i++;
        }
        return i == shorter.Length;
    }

    private static string ExtractDigits(string s) => new(s.Where(char.IsDigit).ToArray());
    private static string ExtractLetters(string s) => new(s.Where(char.IsLetter).ToArray());
}
