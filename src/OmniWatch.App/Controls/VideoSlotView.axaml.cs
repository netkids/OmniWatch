using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using OmniWatch.AI.Models;
using OmniWatch.App.ViewModels;

namespace OmniWatch.App.Controls;

public partial class VideoSlotView : UserControl
{
    private const string DragFormatSlotIndex = "OmniWatch.SlotIndex";
    private const double MinZoom = 1.0;
    private const double MaxZoom = 8.0;

    private VideoSlotViewModel? _subscribedSlot;
    private Point? _dragStartPoint;
    private bool _isDragging;

    // Digital zoom & pan state (active in single-view focus mode)
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool _isPanning;
    private Point _panLastPoint;

    // Forensic ROI selection rectangle state
    private bool _isDrawingRoi;
    private Point _roiStartPoint;

    public Func<bool>? CanDragReorder { get; set; }

    public event Action<int>? SlotSelected;
    public event Action<int>? SlotDoubleTapped;
    public event Action<int>? SlotToggleQualityRequested;
    public event Action<int>? SlotToggleAudioRequested;
    public event Action<int>? SlotSnapshotRequested;
    public event Action<int>? SlotRecordToggleRequested;
    public event Action<int>? SlotClearRequested;
    public event Action<int, int>? SlotSwapRequested;

    /// <summary>Raised when user completes drawing a forensic ROI box: (slotIndex, normX, normY, normW, normH).</summary>
    public event Action<int, float, float, float, float>? SlotForensicRegionSelected;

    public VideoSlotView()
    {
        InitializeComponent();
        DataContextChanged += OnSlotDataContextChanged;
        SizeChanged += (_, _) => ApplyZoomTransform();

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private VideoSlotViewModel? Slot => DataContext as VideoSlotViewModel;

    private void OnSlotDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedSlot is not null)
        {
            _subscribedSlot.FrameSurfaceUpdated -= OnFrameSurfaceUpdated;
            _subscribedSlot.AiOverlayUpdated -= OnAiOverlayUpdated;
            _subscribedSlot.PropertyChanged -= OnSlotPropertyChanged;
            _subscribedSlot = null;
        }

        if (DataContext is VideoSlotViewModel vm)
        {
            _subscribedSlot = vm;
            _subscribedSlot.FrameSurfaceUpdated += OnFrameSurfaceUpdated;
            _subscribedSlot.AiOverlayUpdated += OnAiOverlayUpdated;
            _subscribedSlot.PropertyChanged += OnSlotPropertyChanged;
            ResetZoomAndRoi();
        }
    }

    private void OnSlotPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoSlotViewModel.IsSingleViewFocused))
        {
            if (Slot is not { IsSingleViewFocused: true })
                ResetZoomAndRoi();
        }
        else if (e.PropertyName == nameof(VideoSlotViewModel.IsRoiMarkingMode))
        {
            UpdateCursor();
            if (Slot is not { IsRoiMarkingMode: true })
            {
                _isDrawingRoi = false;
                RoiSelectionRect.IsVisible = false;
            }
        }
    }

    private void ResetZoomAndRoi()
    {
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        _isPanning = false;
        _isDrawingRoi = false;
        RoiSelectionRect.IsVisible = false;
        ApplyZoomTransform();
        UpdateCursor();
    }

    private void UpdateCursor()
    {
        if (Slot is { IsSingleViewFocused: true, IsRoiMarkingMode: true })
            RootBorder.Cursor = new Cursor(StandardCursorType.Cross);
        else if (Slot is { IsSingleViewFocused: true } && _zoom > 1.01)
            RootBorder.Cursor = new Cursor(StandardCursorType.Hand);
        else
            RootBorder.Cursor = Cursor.Default;
    }

    private void ApplyZoomTransform()
    {
        var w = ViewportHost.Bounds.Width;
        var h = ViewportHost.Bounds.Height;

        if (_zoom <= 1.001 || w <= 0 || h <= 0)
        {
            _zoom = 1.0;
            _panX = 0;
            _panY = 0;
            ZoomTransformHost.RenderTransform = null;
        }
        else
        {
            double minPanX = w * (1.0 - _zoom);
            double minPanY = h * (1.0 - _zoom);
            _panX = Math.Clamp(_panX, minPanX, 0);
            _panY = Math.Clamp(_panY, minPanY, 0);

            ZoomTransformHost.RenderTransform = new MatrixTransform(
                new Matrix(_zoom, 0, 0, _zoom, _panX, _panY));
        }

        if (Slot is not null && Math.Abs(Slot.DigitalZoomScale - _zoom) > 0.01)
            Slot.DigitalZoomScale = _zoom;

        UpdateCursor();
    }

    private void ZoomAroundPoint(double newZoom, Point anchorInViewport)
    {
        newZoom = Math.Clamp(newZoom, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - _zoom) < 0.001)
            return;

        if (newZoom <= 1.001)
        {
            _zoom = 1.0;
            _panX = 0;
            _panY = 0;
        }
        else
        {
            // Keep the pixel currently under the mouse cursor fixed on screen
            double contentX = (anchorInViewport.X - _panX) / _zoom;
            double contentY = (anchorInViewport.Y - _panY) / _zoom;
            _zoom = newZoom;
            _panX = anchorInViewport.X - contentX * _zoom;
            _panY = anchorInViewport.Y - contentY * _zoom;
        }

        ApplyZoomTransform();
    }

    private void OnFrameSurfaceUpdated()
    {
        VideoImage.InvalidateVisual();
    }

    private void OnAiOverlayUpdated(IReadOnlyList<DetectedBox> boxes, Stretch stretch, PixelSize sourcePixelSize)
    {
        AiOverlay.UpdateOverlay(boxes, stretch, sourcePixelSize);
    }

    private void OnRootPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Slot is not { IsSingleViewFocused: true, IsStreaming: true })
            return;

        double factor = e.Delta.Y > 0 ? 1.25 : 0.8;
        var pos = e.GetPosition(ViewportHost);
        ZoomAroundPoint(_zoom * factor, pos);
        e.Handled = true;
    }

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Slot is null) return;
        SlotSelected?.Invoke(Slot.SlotIndex);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // Priority 1: Single-View Forensic ROI Marking drag box
        if (Slot.IsSingleViewFocused && Slot.IsRoiMarkingMode && Slot.IsStreaming)
        {
            _isDrawingRoi = true;
            _roiStartPoint = ClampToViewport(e.GetPosition(ViewportHost));
            Canvas.SetLeft(RoiSelectionRect, _roiStartPoint.X);
            Canvas.SetTop(RoiSelectionRect, _roiStartPoint.Y);
            RoiSelectionRect.Width = 0;
            RoiSelectionRect.Height = 0;
            RoiSelectionRect.IsVisible = true;
            e.Pointer.Capture(RootBorder);
            e.Handled = true;
            return;
        }

        // Priority 2: Single-View Digital Zoom Pan
        if (Slot.IsSingleViewFocused && _zoom > 1.01)
        {
            _isPanning = true;
            _panLastPoint = e.GetPosition(ViewportHost);
            e.Pointer.Capture(RootBorder);
            e.Handled = true;
            return;
        }

        // Priority 3: Multi-View Drag-and-Drop Slot Reorder
        if (Slot.IsAssigned && CanDragReorder?.Invoke() == true)
        {
            _dragStartPoint = e.GetPosition(this);
            _isDragging = false;
        }
    }

    private async void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        if (Slot is null) return;

        if (_isDrawingRoi)
        {
            var cur = ClampToViewport(e.GetPosition(ViewportHost));
            double x = Math.Min(_roiStartPoint.X, cur.X);
            double y = Math.Min(_roiStartPoint.Y, cur.Y);
            double w = Math.Abs(cur.X - _roiStartPoint.X);
            double h = Math.Abs(cur.Y - _roiStartPoint.Y);

            Canvas.SetLeft(RoiSelectionRect, x);
            Canvas.SetTop(RoiSelectionRect, y);
            RoiSelectionRect.Width = w;
            RoiSelectionRect.Height = h;
            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            var cur = e.GetPosition(ViewportHost);
            var delta = cur - _panLastPoint;
            _panLastPoint = cur;
            _panX += delta.X;
            _panY += delta.Y;
            ApplyZoomTransform();
            e.Handled = true;
            return;
        }

        if (_dragStartPoint is null || _isDragging)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = null;
            return;
        }

        var current = e.GetPosition(this);
        var moveDelta = current - _dragStartPoint.Value;
        if (Math.Abs(moveDelta.X) < 10 && Math.Abs(moveDelta.Y) < 10)
            return;

        if (CanDragReorder?.Invoke() != true)
        {
            _dragStartPoint = null;
            return;
        }

        _isDragging = true;
        _dragStartPoint = null;

#pragma warning disable CS0618
        var data = new DataObject();
        data.Set(DragFormatSlotIndex, Slot.SlotIndex);
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
#pragma warning restore CS0618
        _isDragging = false;
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isDrawingRoi && Slot is not null)
        {
            _isDrawingRoi = false;
            e.Pointer.Capture(null);
            RoiSelectionRect.IsVisible = false;

            var endPt = ClampToViewport(e.GetPosition(ViewportHost));
            double vx1 = Math.Min(_roiStartPoint.X, endPt.X);
            double vy1 = Math.Min(_roiStartPoint.Y, endPt.Y);
            double vx2 = Math.Max(_roiStartPoint.X, endPt.X);
            double vy2 = Math.Max(_roiStartPoint.Y, endPt.Y);

            if (vx2 - vx1 >= 12 && vy2 - vy1 >= 10)
            {
                if (TryMapViewportRectToNormalizedImage(vx1, vy1, vx2, vy2, out float nx, out float ny, out float nw, out float nh))
                {
                    Slot.IsRoiMarkingMode = false;
                    SlotForensicRegionSelected?.Invoke(Slot.SlotIndex, nx, ny, nw, nh);
                }
            }

            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            _isPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        _dragStartPoint = null;
        _isDragging = false;
    }

    private Point ClampToViewport(Point p)
    {
        return new Point(
            Math.Clamp(p.X, 0, Math.Max(0, ViewportHost.Bounds.Width)),
            Math.Clamp(p.Y, 0, Math.Max(0, ViewportHost.Bounds.Height)));
    }

    /// <summary>
    /// Accurately maps a screen rectangle drawn inside the (possibly zoomed &amp; panned) ViewportHost
    /// back into normalized (0..1) coordinates on the original decoded video bitmap.
    /// </summary>
    private bool TryMapViewportRectToNormalizedImage(
        double vx1, double vy1, double vx2, double vy2,
        out float normX, out float normY, out float normW, out float normH)
    {
        normX = normY = normW = normH = 0;
        var vw = ViewportHost.Bounds.Width;
        var vh = ViewportHost.Bounds.Height;
        if (vw <= 1 || vh <= 1 || Slot?.FrameBitmap is null)
            return false;

        // Undo digital zoom & pan transform first -> coordinates in unzoomed ZoomTransformHost
        double ux1 = (vx1 - _panX) / _zoom;
        double uy1 = (vy1 - _panY) / _zoom;
        double ux2 = (vx2 - _panX) / _zoom;
        double uy2 = (vy2 - _panY) / _zoom;

        // Map unzoomed coordinates against the actual rendered image rect (accounting for Stretch mode)
        var renderRect = ComputeImageRenderRect(new Size(vw, vh), Slot.FrameBitmap.PixelSize, Slot.ImageStretch);
        if (renderRect.Width <= 1 || renderRect.Height <= 1)
            return false;

        float x1 = (float)Math.Clamp((ux1 - renderRect.X) / renderRect.Width, 0.0, 1.0);
        float y1 = (float)Math.Clamp((uy1 - renderRect.Y) / renderRect.Height, 0.0, 1.0);
        float x2 = (float)Math.Clamp((ux2 - renderRect.X) / renderRect.Width, 0.0, 1.0);
        float y2 = (float)Math.Clamp((uy2 - renderRect.Y) / renderRect.Height, 0.0, 1.0);

        normX = x1;
        normY = y1;
        normW = x2 - x1;
        normH = y2 - y1;
        return normW >= 0.01f && normH >= 0.01f;
    }

    private static Rect ComputeImageRenderRect(Size bounds, PixelSize srcSize, Stretch stretch)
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
            double w = bounds.Height * srcAspect;
            return new Rect((bounds.Width - w) * 0.5, 0, w, bounds.Height);
        }

        if (srcAspect > dstAspect)
        {
            double w = bounds.Height * srcAspect;
            return new Rect((bounds.Width - w) * 0.5, 0, w, bounds.Height);
        }
        double hh = bounds.Width / srcAspect;
        return new Rect(0, (bounds.Height - hh) * 0.5, bounds.Width, hh);
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var center = new Point(ViewportHost.Bounds.Width * 0.5, ViewportHost.Bounds.Height * 0.5);
        ZoomAroundPoint(_zoom * 1.4, center);
    }

    private void OnZoomOutClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var center = new Point(ViewportHost.Bounds.Width * 0.5, ViewportHost.Bounds.Height * 0.5);
        ZoomAroundPoint(_zoom / 1.4, center);
    }

    private void OnZoomResetClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        ApplyZoomTransform();
    }

    private void OnToggleRoiMarkingClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Slot is not null)
            Slot.IsRoiMarkingMode = !Slot.IsRoiMarkingMode;
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (CanAcceptDrop(e) && Slot is not null)
            Slot.IsDragOverTarget = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (Slot is not null)
            Slot.IsDragOverTarget = false;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = CanAcceptDrop(e) ? DragDropEffects.Move : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (Slot is not null)
            Slot.IsDragOverTarget = false;

        if (!CanAcceptDrop(e) || Slot is null)
            return;

#pragma warning disable CS0618
        if (e.Data.Get(DragFormatSlotIndex) is int sourceIndex && sourceIndex != Slot.SlotIndex)
        {
            SlotSwapRequested?.Invoke(sourceIndex, Slot.SlotIndex);
        }
#pragma warning restore CS0618
    }

    private bool CanAcceptDrop(DragEventArgs e)
    {
        if (CanDragReorder?.Invoke() != true || Slot is null)
            return false;
#pragma warning disable CS0618
        return e.Data.Contains(DragFormatSlotIndex);
#pragma warning restore CS0618
    }

    private void OnRootDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Do not accidentally exit single view while actively drawing ROI
        if (Slot is { IsRoiMarkingMode: true })
            return;

        _dragStartPoint = null;
        if (Slot is not null)
            SlotDoubleTapped?.Invoke(Slot.SlotIndex);
    }

    private void OnToggleAudioClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Slot is not null)
            SlotToggleAudioRequested?.Invoke(Slot.SlotIndex);
    }

    private void OnSnapshotClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Slot is not null)
            SlotSnapshotRequested?.Invoke(Slot.SlotIndex);
    }

    private void OnRecordClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Slot is not null)
            SlotRecordToggleRequested?.Invoke(Slot.SlotIndex);
    }

    private void OnToggleQualityClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Slot is not null)
            SlotToggleQualityRequested?.Invoke(Slot.SlotIndex);
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Slot is not null)
            SlotClearRequested?.Invoke(Slot.SlotIndex);
    }
}
