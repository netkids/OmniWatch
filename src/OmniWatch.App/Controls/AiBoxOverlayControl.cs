using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OmniWatch.AI.Models;

namespace OmniWatch.App.Controls;

/// <summary>
/// High-performance GPU-friendly Avalonia DrawingContext overlay that renders
/// real-time AI Person / Vehicle / Taiwan License Plate bounding boxes over video slots.
/// </summary>
public sealed class AiBoxOverlayControl : Control
{
    private static readonly Pen PersonPen = new(new SolidColorBrush(Color.Parse("#10B981")), 2.0);
    private static readonly IBrush PersonTagBg = new SolidColorBrush(Color.Parse("#D9059669"));

    private static readonly Pen VehiclePen = new(new SolidColorBrush(Color.Parse("#38BDF8")), 2.0);
    private static readonly IBrush VehicleTagBg = new SolidColorBrush(Color.Parse("#D90284C7"));

    private static readonly Pen PlatePen = new(new SolidColorBrush(Color.Parse("#FACC15")), 2.5);
    private static readonly IBrush PlateTagBg = new SolidColorBrush(Color.Parse("#F2FACC15"));

    private static readonly IBrush WhiteBrush = Brushes.White;
    private static readonly IBrush DarkTextBrush = new SolidColorBrush(Color.Parse("#0F172A"));
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);

    private IReadOnlyList<DetectedBox> _boxes = [];
    private Stretch _imageStretch = Stretch.Fill;
    private PixelSize _sourcePixelSize;

    public AiBoxOverlayControl()
    {
        IsHitTestVisible = false;
    }

    public void UpdateOverlay(IReadOnlyList<DetectedBox> boxes, Stretch stretch, PixelSize sourcePixelSize)
    {
        _boxes = boxes;
        _imageStretch = stretch;
        _sourcePixelSize = sourcePixelSize;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_boxes.Count == 0 || Bounds.Width <= 10 || Bounds.Height <= 10)
            return;

        var destRect = ComputeVideoRenderRect(Bounds.Size, _sourcePixelSize, _imageStretch);
        if (destRect.Width <= 1 || destRect.Height <= 1)
            return;

        double fontSize = Math.Clamp(destRect.Height * 0.032, 10.5, 16.0);

        foreach (var box in _boxes)
        {
            double x = destRect.X + box.X * destRect.Width;
            double y = destRect.Y + box.Y * destRect.Height;
            double w = box.Width * destRect.Width;
            double h = box.Height * destRect.Height;
            var rect = new Rect(x, y, Math.Max(4, w), Math.Max(4, h));

            Pen pen;
            IBrush tagBg;
            IBrush tagFg;
            string caption;

            switch (box.Category)
            {
                case DetectionCategory.LicensePlate:
                    pen = PlatePen;
                    tagBg = PlateTagBg;
                    tagFg = DarkTextBrush;
                    caption = !string.IsNullOrWhiteSpace(box.PlateNumber)
                        ? $"🔢 {box.PlateNumber}"
                        : $"車牌 {box.Confidence:P0}";
                    break;

                case DetectionCategory.Person:
                    pen = PersonPen;
                    tagBg = PersonTagBg;
                    tagFg = WhiteBrush;
                    caption = $"👤 {box.Label} {box.Confidence:P0}";
                    break;

                default:
                    pen = VehiclePen;
                    tagBg = VehicleTagBg;
                    tagFg = WhiteBrush;
                    caption = !string.IsNullOrWhiteSpace(box.PlateNumber)
                        ? $"🚗 {box.Label} [{box.PlateNumber}]"
                        : $"🚗 {box.Label} {box.Confidence:P0}";
                    break;
            }

            context.DrawRectangle(null, pen, rect, 3, 3);

            var formatted = new FormattedText(
                caption,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                fontSize,
                tagFg);

            double padX = 5;
            double padY = 2;
            double tagW = formatted.Width + padX * 2;
            double tagH = formatted.Height + padY * 2;
            double tagX = Math.Clamp(rect.X, 2, Math.Max(2, Bounds.Width - tagW - 2));
            double tagY = rect.Y - tagH - 1;
            if (tagY < 2)
                tagY = Math.Min(rect.Y + 2, Math.Max(2, Bounds.Height - tagH - 2));

            var tagRect = new Rect(tagX, tagY, tagW, tagH);
            context.DrawRectangle(tagBg, null, tagRect, 3, 3);
            context.DrawText(formatted, new Point(tagX + padX, tagY + padY));
        }
    }

    private static Rect ComputeVideoRenderRect(Size bounds, PixelSize srcSize, Stretch stretch)
    {
        if (stretch == Stretch.Fill || srcSize.Width <= 0 || srcSize.Height <= 0)
            return new Rect(0, 0, bounds.Width, bounds.Height);

        double srcAspect = srcSize.Width / (double)srcSize.Height;
        double dstAspect = bounds.Width / bounds.Height;

        if (stretch == Stretch.Uniform)
        {
            if (srcAspect > dstAspect)
            {
                double h = bounds.Width / srcAspect;
                return new Rect(0, (bounds.Height - h) * 0.5, bounds.Width, h);
            }
            else
            {
                double w = bounds.Height * srcAspect;
                return new Rect((bounds.Width - w) * 0.5, 0, w, bounds.Height);
            }
        }
        else // UniformToFill
        {
            if (srcAspect > dstAspect)
            {
                double w = bounds.Height * srcAspect;
                return new Rect((bounds.Width - w) * 0.5, 0, w, bounds.Height);
            }
            else
            {
                double h = bounds.Width / srcAspect;
                return new Rect(0, (bounds.Height - h) * 0.5, bounds.Width, h);
            }
        }
    }
}
