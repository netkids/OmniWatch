using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OmniWatch.Core.Models;

namespace OmniWatch.App.Controls;

/// <summary>
/// Crisp vector thumbnail renderer for any <see cref="GridLayoutMode"/>.
/// Draws the exact cell geometry from <see cref="GridLayoutHelper.GetDefinition"/> with
/// sky-blue accent highlighting for enlarged hero cells so every layout is recognizable at a glance.
/// </summary>
public sealed class LayoutIconControl : Control
{
    public static readonly StyledProperty<GridLayoutMode> LayoutModeProperty =
        AvaloniaProperty.Register<LayoutIconControl, GridLayoutMode>(nameof(LayoutMode), GridLayoutMode.Quad2x2);

    public static readonly StyledProperty<bool> IsSelectedProperty =
        AvaloniaProperty.Register<LayoutIconControl, bool>(nameof(IsSelected), false);

    private static readonly IBrush NormalCellFill = new SolidColorBrush(Color.Parse("#1E293B"));
    private static readonly IBrush SelectedCellFill = new SolidColorBrush(Color.Parse("#243A57"));
    private static readonly IBrush HeroCellFill = new SolidColorBrush(Color.Parse("#4438BDF8"));
    private static readonly IBrush SelectedHeroCellFill = new SolidColorBrush(Color.Parse("#6B38BDF8"));

    private static readonly IPen NormalCellPen = new Pen(new SolidColorBrush(Color.Parse("#64748B")), 0.9);
    private static readonly IPen SelectedCellPen = new Pen(new SolidColorBrush(Color.Parse("#93C5FD")), 1.0);
    private static readonly IPen HeroCellPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1.1);
    private static readonly IPen SelectedHeroCellPen = new Pen(new SolidColorBrush(Color.Parse("#7DD3FC")), 1.2);

    static LayoutIconControl()
    {
        AffectsRender<LayoutIconControl>(LayoutModeProperty, IsSelectedProperty);
    }

    public GridLayoutMode LayoutMode
    {
        get => GetValue(LayoutModeProperty);
        set => SetValue(LayoutModeProperty, value);
    }

    public bool IsSelected
    {
        get => GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 6 || h < 6)
            return;

        var def = GridLayoutHelper.GetDefinition(LayoutMode);
        if (def.Rows <= 0 || def.Cols <= 0 || def.Cells.Count == 0)
            return;

        // Adapt inter-cell gap cleanly for both small toolbar icons (24x16) and large picker cards (60x40)
        double maxGridDim = Math.Max(def.Rows, def.Cols);
        double gap = w >= 40
            ? (maxGridDim >= 7 ? 1.1 : 1.8)
            : (maxGridDim >= 6 ? 0.65 : 1.0);
        double pad = 0.75;

        double innerW = Math.Max(2, w - pad * 2);
        double innerH = Math.Max(2, h - pad * 2);
        double unitW = (innerW - gap * (def.Cols - 1)) / def.Cols;
        double unitH = (innerH - gap * (def.Rows - 1)) / def.Rows;
        if (unitW <= 0.5 || unitH <= 0.5)
            return;

        bool selected = IsSelected;
        double radius = w >= 40 ? 1.8 : 0.9;

        foreach (var cell in def.Cells)
        {
            double x = pad + cell.Col * (unitW + gap);
            double y = pad + cell.Row * (unitH + gap);
            double cw = cell.ColSpan * unitW + (cell.ColSpan - 1) * gap;
            double ch = cell.RowSpan * unitH + (cell.RowSpan - 1) * gap;

            bool isLarge = cell.RowSpan > 1 || cell.ColSpan > 1;
            var fill = isLarge
                ? (selected ? SelectedHeroCellFill : HeroCellFill)
                : (selected ? SelectedCellFill : NormalCellFill);
            var pen = isLarge
                ? (selected ? SelectedHeroCellPen : HeroCellPen)
                : (selected ? SelectedCellPen : NormalCellPen);

            context.DrawRectangle(fill, pen, new RoundedRect(new Rect(x, y, cw, ch), radius));
        }
    }
}
