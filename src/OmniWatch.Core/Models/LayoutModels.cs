namespace OmniWatch.Core.Models;

public enum GridLayoutMode
{
    Single1x1 = 1,
    Quad2x2 = 4,
    Six1Plus5 = 6,
    Eight1Plus7 = 8,
    Nine3x3 = 9,
    Ten2Plus8 = 10,
    Ten1Plus9 = 101,
    Thirteen1Plus12 = 13,
    Thirteen4Plus9 = 131,
    Sixteen4x4 = 16,
    Eighteen6Plus12 = 18,
    TwentyTwo1Plus21 = 22,
    TwentyFour4Plus20Left = 24,
    TwentyFour4Plus20Right = 241,
    TwentyFive5x5 = 25,
    TwentySeven3Plus24 = 27,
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

public sealed record GridCellSpec(
    int Row,
    int Col,
    int RowSpan = 1,
    int ColSpan = 1,
    bool AutoMainStreamHero = false);

public sealed record GridLayoutDefinition(
    GridLayoutMode Mode,
    string ShortLabel,
    string DisplayName,
    string Description,
    int Rows,
    int Cols,
    IReadOnlyList<GridCellSpec> Cells)
{
    public int SlotCount => Cells.Count;
}

public static class GridLayoutHelper
{
    private static readonly Dictionary<GridLayoutMode, GridLayoutDefinition> Definitions = BuildDefinitions();

    /// <summary>
    /// All 16 user-selectable multi-view layouts shown in the 4x4 visual dropdown picker
    /// (Single 1x1 is omitted because double-clicking any slot immediately zooms to full single view).
    /// </summary>
    public static IReadOnlyList<GridLayoutDefinition> SelectableLayouts { get; } =
    [
        Definitions[GridLayoutMode.Quad2x2],
        Definitions[GridLayoutMode.Six1Plus5],
        Definitions[GridLayoutMode.Eight1Plus7],
        Definitions[GridLayoutMode.Nine3x3],
        Definitions[GridLayoutMode.Ten2Plus8],
        Definitions[GridLayoutMode.Ten1Plus9],
        Definitions[GridLayoutMode.Thirteen1Plus12],
        Definitions[GridLayoutMode.Thirteen4Plus9],
        Definitions[GridLayoutMode.Sixteen4x4],
        Definitions[GridLayoutMode.Eighteen6Plus12],
        Definitions[GridLayoutMode.TwentyTwo1Plus21],
        Definitions[GridLayoutMode.TwentyFour4Plus20Left],
        Definitions[GridLayoutMode.TwentyFour4Plus20Right],
        Definitions[GridLayoutMode.TwentyFive5x5],
        Definitions[GridLayoutMode.TwentySeven3Plus24],
        Definitions[GridLayoutMode.ThirtySix6x6]
    ];

    public static GridLayoutMode Normalize(GridLayoutMode mode)
    {
        if ((int)mode == 32)
            return GridLayoutMode.ThirtySix6x6;
        return Definitions.ContainsKey(mode) ? mode : GridLayoutMode.Quad2x2;
    }

    public static GridLayoutDefinition GetDefinition(GridLayoutMode mode) =>
        Definitions[Normalize(mode)];

    public static int GetSlotCount(GridLayoutMode mode) =>
        GetDefinition(mode).SlotCount;

    public static GridLayoutMode RecommendForChannelCount(int count) => count switch
    {
        <= 4 => GridLayoutMode.Quad2x2,
        <= 6 => GridLayoutMode.Six1Plus5,
        <= 8 => GridLayoutMode.Eight1Plus7,
        <= 9 => GridLayoutMode.Nine3x3,
        <= 10 => GridLayoutMode.Ten2Plus8,
        <= 13 => GridLayoutMode.Thirteen1Plus12,
        <= 16 => GridLayoutMode.Sixteen4x4,
        <= 18 => GridLayoutMode.Eighteen6Plus12,
        <= 22 => GridLayoutMode.TwentyTwo1Plus21,
        <= 24 => GridLayoutMode.TwentyFour4Plus20Left,
        <= 25 => GridLayoutMode.TwentyFive5x5,
        <= 27 => GridLayoutMode.TwentySeven3Plus24,
        _ => GridLayoutMode.ThirtySix6x6
    };

    public static string ToDisplayName(GridLayoutMode mode) =>
        GetDefinition(mode).DisplayName;

    private static Dictionary<GridLayoutMode, GridLayoutDefinition> BuildDefinitions()
    {
        var dict = new Dictionary<GridLayoutMode, GridLayoutDefinition>
        {
            [GridLayoutMode.Single1x1] = new(
                GridLayoutMode.Single1x1,
                "1×1",
                "1 格 (1×1)",
                "單畫面主碼流",
                1, 1,
                [new GridCellSpec(0, 0, 1, 1, AutoMainStreamHero: true)]),

            [GridLayoutMode.Quad2x2] = BuildUniform(
                GridLayoutMode.Quad2x2, "2×2", "4 格 (2×2)", "4 格均分", 2, 2),

            [GridLayoutMode.Six1Plus5] = new(
                GridLayoutMode.Six1Plus5,
                "1+5",
                "6 格 (1+5)",
                "3×3 基底：左上 1 大主碼流 + 5 小",
                3, 3,
                [
                    new(0, 0, 2, 2, AutoMainStreamHero: true),
                    new(0, 2), new(1, 2),
                    new(2, 0), new(2, 1), new(2, 2)
                ]),

            [GridLayoutMode.Eight1Plus7] = new(
                GridLayoutMode.Eight1Plus7,
                "1+7",
                "8 格 (1+7)",
                "4×4 基底：左上 1 大主碼流 + 7 小",
                4, 4,
                [
                    new(0, 0, 3, 3, AutoMainStreamHero: true),
                    new(0, 3), new(1, 3), new(2, 3),
                    new(3, 0), new(3, 1), new(3, 2), new(3, 3)
                ]),

            [GridLayoutMode.Nine3x3] = BuildUniform(
                GridLayoutMode.Nine3x3, "3×3", "9 格 (3×3)", "9 格均分", 3, 3),

            [GridLayoutMode.Ten2Plus8] = new(
                GridLayoutMode.Ten2Plus8,
                "2+8",
                "10 格 (2+8)",
                "4×4 基底：上方 2 大主碼流 + 下方 8 小",
                4, 4,
                [
                    new(0, 0, 2, 2, AutoMainStreamHero: true),
                    new(0, 2, 2, 2, AutoMainStreamHero: true),
                    new(2, 0), new(2, 1), new(2, 2), new(2, 3),
                    new(3, 0), new(3, 1), new(3, 2), new(3, 3)
                ]),

            [GridLayoutMode.Ten1Plus9] = new(
                GridLayoutMode.Ten1Plus9,
                "1+9",
                "10 格 (1+9)",
                "5×5 基底：左上超大 4×4 主碼流 + 右 4 下 5",
                5, 5,
                [
                    new(0, 0, 4, 4, AutoMainStreamHero: true),
                    new(0, 4), new(1, 4), new(2, 4), new(3, 4),
                    new(4, 0), new(4, 1), new(4, 2), new(4, 3), new(4, 4)
                ]),

            [GridLayoutMode.Thirteen1Plus12] = new(
                GridLayoutMode.Thirteen1Plus12,
                "1+12",
                "13 格 (1+12)",
                "4×4 基底：中央 2×2 主碼流 + 周圍 12 小",
                4, 4,
                [
                    new(1, 1, 2, 2, AutoMainStreamHero: true),
                    new(0, 0), new(0, 1), new(0, 2), new(0, 3),
                    new(1, 0),                       new(1, 3),
                    new(2, 0),                       new(2, 3),
                    new(3, 0), new(3, 1), new(3, 2), new(3, 3)
                ]),

            [GridLayoutMode.Thirteen4Plus9] = new(
                GridLayoutMode.Thirteen4Plus9,
                "4+9",
                "13 格 (4+9)",
                "5×5 基底：左上 4 大格 (2×2) + 右 4 下 5 共 9 小",
                5, 5,
                [
                    new(0, 0, 2, 2), new(0, 2, 2, 2),
                    new(2, 0, 2, 2), new(2, 2, 2, 2),
                    new(0, 4), new(1, 4), new(2, 4), new(3, 4),
                    new(4, 0), new(4, 1), new(4, 2), new(4, 3), new(4, 4)
                ]),

            [GridLayoutMode.Sixteen4x4] = BuildUniform(
                GridLayoutMode.Sixteen4x4, "4×4", "16 格 (4×4)", "16 格均分", 4, 4),

            // 6x6 base: top 4 rows = 6 large 2x2 cells (2 rows of 3), bottom 2 rows = 12 small cells
            [GridLayoutMode.Eighteen6Plus12] = BuildSixBySixTopLarge(
                GridLayoutMode.Eighteen6Plus12, "6+12", "18 格 (6+12)", "6×6 基底：上 4 排共 6 大格 (2×2) + 下 2 排 12 小格",
                largeBandCount: 2),

            // 5x5 base: top-left 1 large 2x2 hero cell + 21 small cells
            [GridLayoutMode.TwentyTwo1Plus21] = BuildFiveByFiveOnePlusTwentyOne(),

            // 6x6 base: top-left 4 large 2x2 cells + 20 small cells
            [GridLayoutMode.TwentyFour4Plus20Left] = BuildSixBySixFourPlusTwenty(alignRight: false),

            // 6x6 base: top-right 4 large 2x2 cells + 20 small cells
            [GridLayoutMode.TwentyFour4Plus20Right] = BuildSixBySixFourPlusTwenty(alignRight: true),

            [GridLayoutMode.TwentyFive5x5] = BuildUniform(
                GridLayoutMode.TwentyFive5x5, "5×5", "25 格 (5×5)", "25 格均分", 5, 5),

            // 6x6 base: top 2 rows = 3 large 2x2 cells, bottom 4 rows = 24 small cells
            [GridLayoutMode.TwentySeven3Plus24] = BuildSixBySixTopLarge(
                GridLayoutMode.TwentySeven3Plus24, "3+24", "27 格 (3+24)", "6×6 基底：上 2 排共 3 大格 (2×2) + 下 4 排 24 小格",
                largeBandCount: 1),

            [GridLayoutMode.ThirtySix6x6] = BuildUniform(
                GridLayoutMode.ThirtySix6x6, "6×6", "36 格 (6×6)", "36 格均分", 6, 6)
        };

        return dict;
    }

    private static GridLayoutDefinition BuildUniform(
        GridLayoutMode mode, string shortLabel, string displayName, string description, int rows, int cols)
    {
        var cells = new List<GridCellSpec>(rows * cols);
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
                cells.Add(new GridCellSpec(r, c));
        return new GridLayoutDefinition(mode, shortLabel, displayName, description, rows, cols, cells);
    }

    /// <summary>
    /// 6x6 (36-unit) base where top <paramref name="largeBandCount"/> bands each hold 3 large 2x2 cells
    /// (consuming 2 grid rows per band) and remaining bottom rows hold 6 standard 1x1 cells each.
    /// largeBandCount=1 -> 3+24 (27 slots); largeBandCount=2 -> 6+12 (18 slots).
    /// </summary>
    private static GridLayoutDefinition BuildSixBySixTopLarge(
        GridLayoutMode mode, string shortLabel, string displayName, string description, int largeBandCount)
    {
        const int totalRows = 6;
        const int totalCols = 6;
        var cells = new List<GridCellSpec>(largeBandCount * 3 + (totalRows - largeBandCount * 2) * totalCols);

        for (var band = 0; band < largeBandCount; band++)
        {
            int r = band * 2;
            for (var c = 0; c < totalCols; c += 2)
                cells.Add(new GridCellSpec(r, c, RowSpan: 2, ColSpan: 2));
        }

        for (var r = largeBandCount * 2; r < totalRows; r++)
        {
            for (var c = 0; c < totalCols; c++)
                cells.Add(new GridCellSpec(r, c));
        }

        return new GridLayoutDefinition(mode, shortLabel, displayName, description, totalRows, totalCols, cells);
    }

    /// <summary>
    /// 5x5 (25-unit) base: top-left 2x2 hero cell (Auto MainStream) + 21 surrounding 1x1 cells = 22 slots.
    /// </summary>
    private static GridLayoutDefinition BuildFiveByFiveOnePlusTwentyOne()
    {
        var cells = new List<GridCellSpec>(22)
        {
            new(0, 0, RowSpan: 2, ColSpan: 2, AutoMainStreamHero: true)
        };

        // Rows 0..1 right side (cols 2..4) -> 6 cells
        for (var r = 0; r < 2; r++)
            for (var c = 2; c < 5; c++)
                cells.Add(new GridCellSpec(r, c));

        // Rows 2..4 full width (cols 0..4) -> 15 cells
        for (var r = 2; r < 5; r++)
            for (var c = 0; c < 5; c++)
                cells.Add(new GridCellSpec(r, c));

        return new GridLayoutDefinition(
            GridLayoutMode.TwentyTwo1Plus21,
            "1+21",
            "22 格 (1+21)",
            "5×5 基底：左上 1 大主碼流 (2×2) + 21 小格",
            5, 5, cells);
    }

    /// <summary>
    /// 6x6 (36-unit) base: 4 large 2x2 cells in top-left or top-right 4x4 quadrant + 20 small 1x1 cells = 24 slots.
    /// </summary>
    private static GridLayoutDefinition BuildSixBySixFourPlusTwenty(bool alignRight)
    {
        var cells = new List<GridCellSpec>(24);
        int largeColStart = alignRight ? 2 : 0;

        // 4 large 2x2 cells (2x2 block)
        cells.Add(new GridCellSpec(0, largeColStart, 2, 2));
        cells.Add(new GridCellSpec(0, largeColStart + 2, 2, 2));
        cells.Add(new GridCellSpec(2, largeColStart, 2, 2));
        cells.Add(new GridCellSpec(2, largeColStart + 2, 2, 2));

        // Side 2 columns x 4 rows = 8 small cells
        int sideColStart = alignRight ? 0 : 4;
        for (var r = 0; r < 4; r++)
            for (var c = sideColStart; c < sideColStart + 2; c++)
                cells.Add(new GridCellSpec(r, c));

        // Bottom 2 rows x 6 columns = 12 small cells
        for (var r = 4; r < 6; r++)
            for (var c = 0; c < 6; c++)
                cells.Add(new GridCellSpec(r, c));

        return alignRight
            ? new GridLayoutDefinition(
                GridLayoutMode.TwentyFour4Plus20Right,
                "4+20 右",
                "24 格 (4+20 右上)",
                "6×6 基底：右上 4 大格 (2×2) + 左 8 下 12 共 20 小格",
                6, 6, cells)
            : new GridLayoutDefinition(
                GridLayoutMode.TwentyFour4Plus20Left,
                "4+20 左",
                "24 格 (4+20 左上)",
                "6×6 基底：左上 4 大格 (2×2) + 右 8 下 12 共 20 小格",
                6, 6, cells);
    }
}

public sealed class LayoutSlotAssignment
{
    public int SlotIndex { get; set; }
    public string EndpointId { get; set; } = string.Empty;
    public int ChannelIndex { get; set; }
}

/// <summary>
/// Represents a multi-DVR integrated site / view group (e.g. combining DVR 1 + DVR 2 + DVR 3
/// into a 4 ~ 36 grid with per-site layout memory and drag-reorder lock).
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
    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
    public string? SkippedUpdateVersion { get; set; }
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
