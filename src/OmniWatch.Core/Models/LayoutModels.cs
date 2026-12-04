namespace OmniWatch.Core.Models;

public enum GridLayoutMode
{
    Single1x1 = 1,
    Quad2x2 = 4,
    Six1Plus5 = 6,
    Nine3x3 = 9,
    Sixteen4x4 = 16,
    TwentyFive5x5 = 25,
    ThirtySix6x6 = 36
}

public enum VideoStretchMode
{
    Fill = 0,
    Uniform = 1,
    UniformToFill = 2
}

public enum UiFontScale
{
    Small = 0,
    Medium = 1,
    Large = 2
}

public enum SidebarDockPosition
{
    Left = 0,
    Right = 1
}

public static class GridLayoutHelper
{
    public static GridLayoutMode Normalize(GridLayoutMode mode) =>
        (int)mode == 32 ? GridLayoutMode.ThirtySix6x6 : mode;

    public static GridLayoutMode RecommendForChannelCount(int count) => count switch
    {
        <= 1 => GridLayoutMode.Single1x1,
        <= 4 => GridLayoutMode.Quad2x2,
        <= 6 => GridLayoutMode.Six1Plus5,
        <= 9 => GridLayoutMode.Nine3x3,
        <= 16 => GridLayoutMode.Sixteen4x4,
        <= 25 => GridLayoutMode.TwentyFive5x5,
        _ => GridLayoutMode.ThirtySix6x6
    };

    public static string ToDisplayName(GridLayoutMode mode) => Normalize(mode) switch
    {
        GridLayoutMode.Single1x1 => "1 格 (1×1)",
        GridLayoutMode.Quad2x2 => "4 格 (2×2)",
        GridLayoutMode.Six1Plus5 => "6 格 (1+5)",
        GridLayoutMode.Nine3x3 => "9 格 (3×3)",
        GridLayoutMode.Sixteen4x4 => "16 格 (4×4)",
        GridLayoutMode.TwentyFive5x5 => "25 格 (5×5)",
        GridLayoutMode.ThirtySix6x6 => "36 格 (6×6)",
        _ => $"{(int)mode} 格"
    };
}

public sealed class LayoutSlotAssignment
{
    public int SlotIndex { get; set; }
    public string EndpointId { get; set; } = string.Empty;
    public int ChannelIndex { get; set; }
}

/// <summary>
/// Represents a multi-DVR integrated site / view group (e.g. combining DVR 1 + DVR 2 + DVR 3
/// into a 4 / 6 / 9 / 16 / 25 / 36 grid with per-site layout memory and drag-reorder lock).
/// </summary>
public sealed class LayoutPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "綜合視牆 (4 格)";
    public GridLayoutMode GridMode { get; set; } = GridLayoutMode.Quad2x2;
    public GridLayoutMode? LastSelectedGridMode { get; set; }
    public bool AllowDragReorder { get; set; } = true;
    public bool AutoFitGrid { get; set; } = true;
    public List<LayoutSlotAssignment> Slots { get; set; } = [];
}

public sealed class OmniWatchConfig
{
    public bool PreferHardwareDecode { get; set; } = true;
    public bool AutoMainStreamOnSingleView { get; set; } = true;
    public bool AutoMainStreamOnHeroSlot { get; set; } = true;
    public bool AutoPlayOnStartup { get; set; } = true;
    public bool WasPlayingOnLastClose { get; set; } = true;
    public bool WasFullScreenOnLastClose { get; set; }
    public bool WasMaximizedOnLastClose { get; set; }
    public bool ShowOverlayInfo { get; set; } = false;
    public bool EnableAudioNoiseReduction { get; set; } = true;
    public bool EnableAiDetection { get; set; }
    public bool EnableAiAutoRecord { get; set; }
    public float AiConfidenceThreshold { get; set; } = 0.45f;
    public string? AiModelsDirectory { get; set; }
    public VideoStretchMode StretchMode { get; set; } = VideoStretchMode.Fill;
    public UiFontScale FontScale { get; set; } = UiFontScale.Medium;
    public SidebarDockPosition SidebarPosition { get; set; } = SidebarDockPosition.Right;
    public string? FfmpegDirectory { get; set; }
    public string? TutkLicenseKey { get; set; }
    public string? LicenseApiUrl { get; set; }
    public string? LicenseActivationCode { get; set; }
    public string? SnapshotDirectory { get; set; }
    public string? RecordDirectory { get; set; }
    public string? ActivePresetId { get; set; }
    public string? ActiveEndpointId { get; set; }
    public List<DvrEndpoint> Endpoints { get; set; } = [];
    public List<LayoutPreset> Presets { get; set; } = [];
}
