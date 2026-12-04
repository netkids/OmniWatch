using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace OmniWatch.App.Controls;

/// <summary>
/// Interactive 4-corner quadrilateral locator overlaid on the original cropped plate image.
/// Users can drag TL / TR / BR / BL handles directly onto the four corners of a tilted or perspective-skewed
/// license plate to perform exact 3x3 Homography rectification in real time.
/// </summary>
public sealed class QuadPointOverlayControl : Control
{
    private const double HandleRadius = 9.0;
    private const double HitRadius = 18.0;

    private static readonly Pen QuadEdgePen = new(new SolidColorBrush(Color.Parse("#38BDF8")), 2.0);
    private static readonly Pen ActiveQuadEdgePen = new(new SolidColorBrush(Color.Parse("#FACC15")), 2.2);
    private static readonly IBrush QuadFillBrush = new SolidColorBrush(Color.Parse("#1A38BDF8"));
    private static readonly IBrush HandleFillBrush = new SolidColorBrush(Color.Parse("#E60F172A"));
    private static readonly IBrush ActiveHandleFillBrush = new SolidColorBrush(Color.Parse("#FACC15"));
    private static readonly Pen HandleRingPen = new(new SolidColorBrush(Color.Parse("#38BDF8")), 2.0);
    private static readonly Pen ActiveHandleRingPen = new(new SolidColorBrush(Color.Parse("#FFFFFF")), 2.2);
    private static readonly Typeface BadgeTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
    private static readonly string[] CornerLabels = ["1", "2", "3", "4"];

    // Normalized (0..1) corner points relative to the source image: 0=TL, 1=TR, 2=BR, 3=BL
    private readonly (float X, float Y)[] _corners =
    [
        (0.08f, 0.14f),
        (0.92f, 0.14f),
        (0.92f, 0.86f),
        (0.08f, 0.86f)
    ];

    private PixelSize _imagePixelSize;
    private int _draggedIndex = -1;
    private int _hoverIndex = -1;
    private bool _isActive;

    public bool IsQuadActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            IsHitTestVisible = value;
            InvalidateVisual();
        }
    }

    public bool HasUserAdjusted { get; private set; }

    public (float X, float Y) TopLeft => _corners[0];
    public (float X, float Y) TopRight => _corners[1];
    public (float X, float Y) BottomRight => _corners[2];
    public (float X, float Y) BottomLeft => _corners[3];

    /// <summary>Raised continuously while dragging a corner (for live preview warp).</summary>
    public event Action? QuadChanged;

    /// <summary>Raised when pointer is released after adjusting a corner (for auto OCR re-recognition).</summary>
    public event Action? QuadCommitted;

    public QuadPointOverlayControl()
    {
        IsHitTestVisible = false;
    }

    public void SetImagePixelSize(PixelSize size)
    {
        _imagePixelSize = size;
        InvalidateVisual();
    }

    public void ResetCorners()
    {
        _corners[0] = (0.08f, 0.14f);
        _corners[1] = (0.92f, 0.14f);
        _corners[2] = (0.92f, 0.86f);
        _corners[3] = (0.08f, 0.86f);
        HasUserAdjusted = false;
        InvalidateVisual();
    }

    private Rect ComputeUniformImageRect()
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 1 || h <= 1 || _imagePixelSize.Width <= 0 || _imagePixelSize.Height <= 0)
            return new Rect(0, 0, Math.Max(0, w), Math.Max(0, h));

        double srcAspect = _imagePixelSize.Width / (double)_imagePixelSize.Height;
        double dstAspect = w / h;

        if (srcAspect > dstAspect)
        {
            double rh = w / srcAspect;
            return new Rect(0, (h - rh) * 0.5, w, rh);
        }
        else
        {
            double rw = h * srcAspect;
            return new Rect((w - rw) * 0.5, 0, rw, h);
        }
    }

    private Point ToScreenPoint((float X, float Y) norm, Rect imgRect) =>
        new(imgRect.X + norm.X * imgRect.Width, imgRect.Y + norm.Y * imgRect.Height);

    private (float X, float Y) ToNormalizedPoint(Point screenPt, Rect imgRect)
    {
        if (imgRect.Width <= 1 || imgRect.Height <= 1)
            return (0.5f, 0.5f);
        float nx = (float)Math.Clamp((screenPt.X - imgRect.X) / imgRect.Width, 0.0, 1.0);
        float ny = (float)Math.Clamp((screenPt.Y - imgRect.Y) / imgRect.Height, 0.0, 1.0);
        return (nx, ny);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_isActive || Bounds.Width <= 10 || Bounds.Height <= 10)
            return;

        var imgRect = ComputeUniformImageRect();
        if (imgRect.Width <= 4 || imgRect.Height <= 4)
            return;

        var pts = new Point[4];
        for (int i = 0; i < 4; i++)
            pts[i] = ToScreenPoint(_corners[i], imgRect);

        // Draw translucent quadrilateral polygon
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: true);
            ctx.LineTo(pts[1]);
            ctx.LineTo(pts[2]);
            ctx.LineTo(pts[3]);
            ctx.EndFigure(isClosed: true);
        }

        var edgePen = _draggedIndex >= 0 || HasUserAdjusted ? ActiveQuadEdgePen : QuadEdgePen;
        context.DrawGeometry(QuadFillBrush, edgePen, geo);

        // Draw crosshair guide lines connecting midpoints to visually verify plate alignment
        var midTop = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
        var midBot = new Point((pts[3].X + pts[2].X) * 0.5, (pts[3].Y + pts[2].Y) * 0.5);
        var midLeft = new Point((pts[0].X + pts[3].X) * 0.5, (pts[0].Y + pts[3].Y) * 0.5);
        var midRight = new Point((pts[1].X + pts[2].X) * 0.5, (pts[1].Y + pts[2].Y) * 0.5);
        var guidePen = new Pen(new SolidColorBrush(Color.Parse("#66FACC15")), 1.0, DashStyle.Dash);
        context.DrawLine(guidePen, midLeft, midRight);
        context.DrawLine(guidePen, midTop, midBot);

        // Draw 4 draggable corner handles
        for (int i = 0; i < 4; i++)
        {
            bool highlighted = i == _draggedIndex || i == _hoverIndex;
            double r = highlighted ? HandleRadius + 2.0 : HandleRadius;
            var fill = highlighted ? ActiveHandleFillBrush : HandleFillBrush;
            var ring = highlighted ? ActiveHandleRingPen : HandleRingPen;
            var fg = highlighted ? Brushes.Black : Brushes.White;

            context.DrawEllipse(fill, ring, pts[i], r, r);

            var label = new FormattedText(
                CornerLabels[i],
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                BadgeTypeface,
                11,
                fg);

            context.DrawText(label, new Point(pts[i].X - label.Width * 0.5, pts[i].Y - label.Height * 0.5));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_isActive || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var pos = e.GetPosition(this);
        var idx = HitTestCorner(pos);
        if (idx >= 0)
        {
            _draggedIndex = idx;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isActive) return;

        var pos = e.GetPosition(this);
        if (_draggedIndex >= 0)
        {
            var imgRect = ComputeUniformImageRect();
            _corners[_draggedIndex] = ToNormalizedPoint(pos, imgRect);
            HasUserAdjusted = true;
            InvalidateVisual();
            QuadChanged?.Invoke();
            e.Handled = true;
            return;
        }

        int hovered = HitTestCorner(pos);
        if (hovered != _hoverIndex)
        {
            _hoverIndex = hovered;
            Cursor = hovered >= 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_draggedIndex >= 0)
        {
            _draggedIndex = -1;
            e.Pointer.Capture(null);
            InvalidateVisual();
            QuadCommitted?.Invoke();
            e.Handled = true;
        }
    }

    private int HitTestCorner(Point pt)
    {
        var imgRect = ComputeUniformImageRect();
        int bestIdx = -1;
        double bestDist = HitRadius;

        for (int i = 0; i < 4; i++)
        {
            var c = ToScreenPoint(_corners[i], imgRect);
            double d = double.Hypot(pt.X - c.X, pt.Y - c.Y);
            if (d <= bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }
}
