using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OmniWatch.App.Controls;
using OmniWatch.App.ViewModels;
using OmniWatch.Core.Models;

namespace OmniWatch.App.Views;

public partial class MainWindow : Window
{
    private readonly List<VideoSlotView> _slotViews = [];
    private readonly List<(GridLayoutMode Mode, Button CardButton, LayoutIconControl Icon)> _layoutPickerCards = [];
    private bool _isLayoutPickerOpen;
    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private SmartSearchWindow? _smartSearchWindow;
    private RemoteBackupDialog? _remoteBackupWindow;
    private bool _isRestoringWindowState = true;

    // Sidebar smooth pointer-capture drag-to-reorder state (Endpoints & Presets)
    private sealed record SidebarDragItemSnapshot(
        Border Card,
        TranslateTransform Transform,
        double BaseTop,
        double Height,
        double StepHeight);

    private readonly DispatcherTimer _sidebarAutoScrollTimer;
    private Border? _dragCandidateCard;
    private Point _dragPressPoint;
    private double _dragPointerOffsetInCardY;
    private double _lastDragPointerOverlayY;
    private bool _isDraggingSidebarItem;
    private bool _draggingIsPreset;
    private ScrollViewer? _activeDragScrollViewer;
    private ItemsControl? _activeDragItemsControl;
    private readonly List<SidebarDragItemSnapshot> _dragSnapshots = [];
    private int _dragSourceIndex = -1;
    private int _dragTargetIndex = -1;
    private double _dragCardStep;
    private IPointer? _capturedDragPointer;

    // Video Wall smooth 60fps live-video ghost & live-swap glide state
    private sealed record WallSlotDragSnapshot(
        VideoSlotView View,
        VideoSlotViewModel Slot,
        TranslateTransform Transform,
        Rect BaseBounds);

    private bool _isDraggingWallSlot;
    private int _wallDragSourceIndex = -1;
    private int _wallDragTargetIndex = -1;
    private double _wallGhostAnchorRatioX = 0.5;
    private double _wallGhostAnchorRatioY = 0.5;
    private IPointer? _capturedWallDragPointer;
    private VideoSlotViewModel? _wallGhostLiveSlot;
    private readonly List<WallSlotDragSnapshot> _wallDragSnapshots = [];

    // FullScreen edge-hover dwell & auto-hide timers (prevents accidental triggers)
    private readonly DispatcherTimer _leftShowTimer;
    private readonly DispatcherTimer _leftHideTimer;
    private readonly DispatcherTimer _topShowTimer;
    private readonly DispatcherTimer _topHideTimer;

    public MainWindow()
    {
        InitializeComponent();

        _leftShowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _leftShowTimer.Tick += (_, _) =>
        {
            _leftShowTimer.Stop();
            if (Vm is { IsFullScreen: true })
                Vm.IsFullScreenSidebarVisible = true;
        };

        _leftHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _leftHideTimer.Tick += (_, _) =>
        {
            _leftHideTimer.Stop();
            if (Vm is { IsFullScreen: true } && !_isDraggingSidebarItem)
                Vm.IsFullScreenSidebarVisible = false;
        };

        _topShowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _topShowTimer.Tick += (_, _) =>
        {
            _topShowTimer.Stop();
            if (Vm is { IsFullScreen: true })
                Vm.IsFullScreenTopBarVisible = true;
        };

        _topHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _topHideTimer.Tick += (_, _) =>
        {
            _topHideTimer.Stop();
            if (Vm is { IsFullScreen: true } &&
                !IsTopBarPopupActive() &&
                !TopBarBorder.IsPointerOver &&
                !PlaybackBarBorder.IsPointerOver)
            {
                Vm.IsFullScreenTopBarVisible = false;
            }
        };

        _sidebarAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _sidebarAutoScrollTimer.Tick += OnSidebarAutoScrollTick;

        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        KeyDown += OnWindowKeyDown;
        PropertyChanged += OnWindowPropertyChanged;

        SidebarBorder.PointerMoved += OnSidebarOverlayPointerMoved;
        SidebarBorder.PointerReleased += OnSidebarOverlayPointerReleased;
        SidebarBorder.PointerCaptureLost += OnSidebarPointerCaptureLost;

        VideoWallHostGrid.PointerMoved += OnWallDragPointerMoved;
        VideoWallHostGrid.PointerReleased += OnWallDragPointerReleased;
        VideoWallHostGrid.PointerCaptureLost += OnWallDragPointerCaptureLost;

        BuildLayoutPickerCards();
        Closing += (_, _) =>
        {
            if (Vm is not null && WindowState is WindowState.Normal or WindowState.Maximized)
                Vm.SetLastMaximizedState(WindowState == WindowState.Maximized);
            _smartSearchWindow?.ForceClose();
        };
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty || _isRestoringWindowState || Vm is null)
            return;

        // Track Normal <-> Maximized without losing maximized preference when toggling FullScreen or minimizing
        if (WindowState == WindowState.Maximized)
        {
            _stateBeforeFullScreen = WindowState.Maximized;
            Vm.SetLastMaximizedState(true);
        }
        else if (WindowState == WindowState.Normal && !Vm.IsFullScreen)
        {
            _stateBeforeFullScreen = WindowState.Normal;
            Vm.SetLastMaximizedState(false);
        }
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is not null)
        {
            if (!Vm.WasFullScreenOnLastClose && Vm.WasMaximizedOnLastClose && WindowState != WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
            _isRestoringWindowState = false;
            await Vm.InitializeStartupPlaybackAsync();
        }
        else
        {
            _isRestoringWindowState = false;
        }
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;

        if (e.Key == Key.F11)
        {
            Vm.ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_isDraggingWallSlot)
            {
                EndWallSlotDrag(commit: false);
                e.Handled = true;
                return;
            }
            if (_isDraggingSidebarItem)
            {
                EndSidebarDrag(commit: false);
                e.Handled = true;
                return;
            }
            var activeRoi = Vm.AllSlots.FirstOrDefault(s => s.IsRoiMarkingMode);
            if (activeRoi is not null)
            {
                activeRoi.IsRoiMarkingMode = false;
                e.Handled = true;
            }
            else if (Vm.IsFullScreen)
            {
                Vm.ExitFullScreen();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Space && Vm.IsPlaybackMode && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            await Vm.TogglePlaybackPauseAsync();
            e.Handled = true;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (Vm is null) return;

        _slotViews.Clear();
        foreach (var slotVm in Vm.AllSlots)
        {
            var view = new VideoSlotView
            {
                DataContext = slotVm,
                CanDragReorder = () => Vm.AllowDragReorder && !Vm.IsZoomedSingleView
            };
            view.SlotSelected += idx => Vm.SelectSlot(idx);
            view.SlotDoubleTapped += async idx => await Vm.ToggleSlotZoomAsync(idx);
            view.SlotToggleQualityRequested += async idx => await Vm.ToggleManualSlotQualityAsync(idx);
            view.SlotToggleAudioRequested += async idx => await Vm.ToggleSlotAudioAsync(idx);
            view.SlotSnapshotRequested += idx => Vm.CaptureSlotSnapshot(idx);
            view.SlotRecordToggleRequested += async idx => await Vm.ToggleSlotRecordAsync(idx);
            view.SlotClearRequested += async idx => await Vm.ClearSlotAsync(idx);
            view.SlotDragStartRequested += OnSlotDragStartRequested;
            view.SlotForensicRegionSelected += OnSlotForensicRegionSelected;
            _slotViews.Add(view);
        }

        Vm.LayoutVisualChanged += RebuildVideoWallGrid;
        Vm.FullScreenChanged += _ => ApplyWorkspaceDockAndFullScreen();
        Vm.SidebarPositionChanged += _ => ApplyWorkspaceDockAndFullScreen();
        TopBarBorder.PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty && Vm is { IsFullScreen: true })
            {
                var topH = TopBarBorder.Bounds.Height > 0 ? TopBarBorder.Bounds.Height : 50;
                PlaybackBarBorder.Margin = new Thickness(0, topH, 0, 0);
            }
        };

        _stateBeforeFullScreen = Vm.WasMaximizedOnLastClose ? WindowState.Maximized : WindowState.Normal;
        if (!Vm.WasFullScreenOnLastClose && Vm.WasMaximizedOnLastClose)
            WindowState = WindowState.Maximized;

        ApplyWorkspaceDockAndFullScreen();
        RebuildVideoWallGrid();
    }

    private void ApplyWorkspaceDockAndFullScreen()
    {
        if (Vm is null) return;

        _leftShowTimer.Stop();
        _leftHideTimer.Stop();
        _topShowTimer.Stop();
        _topHideTimer.Stop();

        var isRight = Vm.SidebarPosition == SidebarDockPosition.Right;
        var fullScreen = Vm.IsFullScreen;

        SidebarBorder.BorderThickness = isRight ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
        SideEdgeTrigger.HorizontalAlignment = isRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;

        if (fullScreen)
        {
            if (WindowState != WindowState.FullScreen)
                _stateBeforeFullScreen = WindowState;

            WorkspaceGrid.ColumnDefinitions = new ColumnDefinitions("*");

            // Float top bar and sidebar as non-reflowing overlays over the fullscreen video wall
            Grid.SetRow(TopBarBorder, 0);
            Grid.SetRowSpan(TopBarBorder, 2);
            TopBarBorder.VerticalAlignment = VerticalAlignment.Top;

            Grid.SetColumn(CenterAreaGrid, 0);
            Grid.SetColumnSpan(CenterAreaGrid, 1);

            Grid.SetColumn(SidebarBorder, 0);
            Grid.SetColumnSpan(SidebarBorder, 1);
            SidebarBorder.HorizontalAlignment = isRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;

            Grid.SetColumn(SideEdgeTrigger, 0);
            Grid.SetColumnSpan(SideEdgeTrigger, 1);

            Grid.SetRow(PlaybackBarBorder, 0);
            Grid.SetRowSpan(PlaybackBarBorder, 2);
            PlaybackBarBorder.VerticalAlignment = VerticalAlignment.Top;
            var topH = TopBarBorder.Bounds.Height > 0 ? TopBarBorder.Bounds.Height : 50;
            PlaybackBarBorder.Margin = new Thickness(0, topH, 0, 0);

            if (WindowState != WindowState.FullScreen)
                WindowState = WindowState.FullScreen;
        }
        else
        {
            // Restore normal docked layout (Left or Right sidebar)
            Grid.SetRow(TopBarBorder, 0);
            Grid.SetRowSpan(TopBarBorder, 1);
            TopBarBorder.VerticalAlignment = VerticalAlignment.Stretch;

            if (isRight)
            {
                WorkspaceGrid.ColumnDefinitions = new ColumnDefinitions("*,Auto");
                Grid.SetColumn(CenterAreaGrid, 0);
                Grid.SetColumnSpan(CenterAreaGrid, 1);
                Grid.SetColumn(SidebarBorder, 1);
                Grid.SetColumnSpan(SidebarBorder, 1);
            }
            else
            {
                WorkspaceGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*");
                Grid.SetColumn(SidebarBorder, 0);
                Grid.SetColumnSpan(SidebarBorder, 1);
                Grid.SetColumn(CenterAreaGrid, 1);
                Grid.SetColumnSpan(CenterAreaGrid, 1);
            }

            SidebarBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(SideEdgeTrigger, 0);
            Grid.SetColumnSpan(SideEdgeTrigger, 2);

            Grid.SetRow(PlaybackBarBorder, 0);
            Grid.SetRowSpan(PlaybackBarBorder, 1);
            PlaybackBarBorder.VerticalAlignment = VerticalAlignment.Stretch;
            PlaybackBarBorder.Margin = new Thickness(0);

            if (WindowState == WindowState.FullScreen)
                WindowState = _stateBeforeFullScreen;
        }
    }

    // --- FullScreen Side-Edge Hover Handlers (Left or Right depending on SidebarPosition) ---
    private void OnSideEdgePointerEntered(object? sender, PointerEventArgs e)
    {
        if (Vm is not { IsFullScreen: true }) return;
        _leftHideTimer.Stop();
        if (!Vm.IsFullScreenSidebarVisible)
            _leftShowTimer.Start();
    }

    private void OnSideEdgePointerExited(object? sender, PointerEventArgs e)
    {
        _leftShowTimer.Stop();
    }

    private void OnSidebarPointerEntered(object? sender, PointerEventArgs e)
    {
        if (Vm is not { IsFullScreen: true }) return;
        _leftHideTimer.Stop();
    }

    private void OnSidebarPointerExited(object? sender, PointerEventArgs e)
    {
        if (Vm is not { IsFullScreen: true } || _isDraggingSidebarItem) return;
        _leftShowTimer.Stop();
        _leftHideTimer.Start();
    }

    // --- FullScreen Top-Edge Hover Handlers ---
    private void OnTopEdgePointerEntered(object? sender, PointerEventArgs e)
    {
        if (Vm is not { IsFullScreen: true }) return;
        _topHideTimer.Stop();
        if (!Vm.IsFullScreenTopBarVisible)
            _topShowTimer.Start();
    }

    private void OnTopEdgePointerExited(object? sender, PointerEventArgs e)
    {
        _topShowTimer.Stop();
    }

    private void OnTopBarPointerEntered(object? sender, PointerEventArgs e)
    {
        if (Vm is not { IsFullScreen: true }) return;
        _topHideTimer.Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    private static bool IsCursorOverControl(Control control)
    {
        if (!control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
            return false;
        if (!GetCursorPos(out var pt))
            return control.IsPointerOver;
        var local = control.PointToClient(new PixelPoint(pt.X, pt.Y));
        return local.X >= 0 && local.Y >= 0 &&
               local.X <= control.Bounds.Width && local.Y <= control.Bounds.Height;
    }

    private bool IsTopBarPopupActive() =>
        _isLayoutPickerOpen ||
        PlaybackDatePicker.IsDropDownOpen ||
        PlaybackHourCombo.IsDropDownOpen ||
        PlaybackMinuteCombo.IsDropDownOpen ||
        PlaybackSecondCombo.IsDropDownOpen;

    private void BuildLayoutPickerCards()
    {
        LayoutPickerWrapPanel.Children.Clear();
        _layoutPickerCards.Clear();

        foreach (var def in GridLayoutHelper.SelectableLayouts)
        {
            var mode = def.Mode;
            var icon = new LayoutIconControl
            {
                LayoutMode = mode,
                Width = 64,
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var title = new TextBlock
            {
                Text = def.ShortLabel,
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(Color.Parse("#F1F5F9")),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var sub = new TextBlock
            {
                Text = $"{def.SlotCount} 格",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var stack = new StackPanel
            {
                Spacing = 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { icon, title, sub }
            };

            var btn = new Button
            {
                Width = 98,
                Margin = new Thickness(3),
                Padding = new Thickness(6, 7),
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1.5),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = stack
            };
            ToolTip.SetTip(btn, $"{def.DisplayName} — {def.Description}");
            btn.Click += async (_, _) =>
            {
                LayoutPickerButton.Flyout?.Hide();
                if (Vm is not null)
                    await Vm.SetLayoutAsync(mode.ToString());
            };

            _layoutPickerCards.Add((mode, btn, icon));
            LayoutPickerWrapPanel.Children.Add(btn);
        }

        RefreshLayoutPickerSelection();
    }

    private void RefreshLayoutPickerSelection()
    {
        var activeMode = Vm is not null ? GridLayoutHelper.Normalize(Vm.CurrentLayout) : GridLayoutMode.Quad2x2;
        var activeBg = new SolidColorBrush(Color.Parse("#172A46"));
        var activeBorder = new SolidColorBrush(Color.Parse("#38BDF8"));
        var normalBg = new SolidColorBrush(Color.Parse("#131C2E"));
        var normalBorder = new SolidColorBrush(Color.Parse("#24344D"));

        foreach (var (mode, btn, icon) in _layoutPickerCards)
        {
            bool isSelected = mode == activeMode;
            icon.IsSelected = isSelected;
            btn.Background = isSelected ? activeBg : normalBg;
            btn.BorderBrush = isSelected ? activeBorder : normalBorder;
        }
    }

    private void OnLayoutPickerOpened(object? sender, EventArgs e)
    {
        _isLayoutPickerOpen = true;
        RefreshLayoutPickerSelection();
        OnTopBarPopupOpened(sender, e);
    }

    private void OnLayoutPickerClosed(object? sender, EventArgs e)
    {
        _isLayoutPickerOpen = false;
        OnTopBarPopupClosed(sender, e);
    }

    private void OnTopBarPopupOpened(object? sender, EventArgs e)
    {
        _topHideTimer.Stop();
        if (Vm is { IsFullScreen: true })
            Vm.IsFullScreenTopBarVisible = true;
    }

    private void OnTopBarPopupClosed(object? sender, EventArgs e)
    {
        // Seamless dropdown handoff: if user clicked another time/date picker while this dropdown was open,
        // immediately open the clicked picker instead of requiring a second click.
        Control? nextTarget = null;
        if (!ReferenceEquals(sender, PlaybackHourCombo) && IsCursorOverControl(PlaybackHourCombo))
            nextTarget = PlaybackHourCombo;
        else if (!ReferenceEquals(sender, PlaybackMinuteCombo) && IsCursorOverControl(PlaybackMinuteCombo))
            nextTarget = PlaybackMinuteCombo;
        else if (!ReferenceEquals(sender, PlaybackSecondCombo) && IsCursorOverControl(PlaybackSecondCombo))
            nextTarget = PlaybackSecondCombo;
        else if (!ReferenceEquals(sender, PlaybackDatePicker) && IsCursorOverControl(PlaybackDatePicker))
            nextTarget = PlaybackDatePicker;

        if (nextTarget is not null)
        {
            _topHideTimer.Stop();
            Dispatcher.UIThread.Post(() =>
            {
                if (nextTarget is ComboBox cb)
                    cb.IsDropDownOpen = true;
                else if (nextTarget is CalendarDatePicker dp)
                    dp.IsDropDownOpen = true;
            }, DispatcherPriority.Input);
            return;
        }

        if (Vm is not { IsFullScreen: true }) return;
        if (!IsTopBarPopupActive() && !TopBarBorder.IsPointerOver && !PlaybackBarBorder.IsPointerOver)
            _topHideTimer.Start();
    }

    private void OnTimeComboWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ComboBox combo || combo.IsDropDownOpen || combo.ItemCount <= 0)
            return;

        int step = e.Delta.Y > 0 ? 1 : -1;
        int next = (combo.SelectedIndex + step + combo.ItemCount) % combo.ItemCount;
        combo.SelectedIndex = next;
        e.Handled = true;
    }

    private void OnTopBarPointerExited(object? sender, PointerEventArgs e)
    {
        if (Vm is not { IsFullScreen: true }) return;
        _topShowTimer.Stop();
        if (IsTopBarPopupActive())
            return;
        _topHideTimer.Start();
    }

    private void RebuildVideoWallGrid()
    {
        if (Vm is null) return;

        VideoWallGrid.Children.Clear();
        VideoWallGrid.RowDefinitions.Clear();
        VideoWallGrid.ColumnDefinitions.Clear();

        if (Vm.IsZoomedSingleView && Vm.ZoomedSlot is not null)
        {
            VideoWallGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            VideoWallGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var view = _slotViews[Vm.ZoomedSlot.SlotIndex];
            Grid.SetRow(view, 0);
            Grid.SetColumn(view, 0);
            Grid.SetRowSpan(view, 1);
            Grid.SetColumnSpan(view, 1);
            VideoWallGrid.Children.Add(view);
            return;
        }

        var def = GridLayoutHelper.GetDefinition(Vm.CurrentLayout);
        for (var r = 0; r < def.Rows; r++)
            VideoWallGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        for (var c = 0; c < def.Cols; c++)
            VideoWallGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        for (var i = 0; i < def.Cells.Count && i < _slotViews.Count; i++)
        {
            var cell = def.Cells[i];
            var view = _slotViews[i];
            Grid.SetRow(view, cell.Row);
            Grid.SetColumn(view, cell.Col);
            Grid.SetRowSpan(view, cell.RowSpan);
            Grid.SetColumnSpan(view, cell.ColSpan);
            VideoWallGrid.Children.Add(view);
        }

        RefreshLayoutPickerSelection();
    }

    private void OnCloseAppClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void OnAddPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var dlg = new SiteGroupDialog(new LayoutPreset(), Vm.GetAllEndpoints());
        await dlg.ShowDialog(this);
        if (dlg.Result is not null)
            await Vm.AddOrUpdatePresetAsync(dlg.Result, isNew: true);
    }

    private async void OnEditPresetClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is null || sender is not Button { Tag: LayoutPreset preset }) return;
        var dlg = new SiteGroupDialog(preset, Vm.GetAllEndpoints());
        await dlg.ShowDialog(this);
        if (dlg.Result is not null)
            await Vm.AddOrUpdatePresetAsync(dlg.Result, isNew: false);
    }

    private void OnDeletePresetClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not null && sender is Button { Tag: LayoutPreset preset })
            Vm.DeletePreset(preset);
    }

    private async void OnPresetDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not null && sender is Border { Tag: LayoutPreset preset })
            await Vm.QuickOpenPresetAsync(preset);
    }

    private async void OnEndpointDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not null && sender is Border { Tag: DvrEndpointItemViewModel epVm })
            await Vm.QuickOpenEndpointAsync(epVm);
    }

    // --- Smooth 60fps Sidebar Drag-and-Drop Reordering (Floating Ghost + Live Shift + Auto-Scroll) ---
    private void OnSidebarCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isDraggingSidebarItem || sender is not Border card) return;
        if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;

        // Ignore clicks originating inside interactive child buttons (通道 / ⋯ / 編輯 / ✕ / channel buttons)
        if (e.Source is Visual src && (src is Button || src.FindAncestorOfType<Button>() is not null))
            return;

        _dragCandidateCard = card;
        _dragPressPoint = e.GetPosition(SidebarDragOverlay);
        _dragPointerOffsetInCardY = e.GetPosition(card).Y;
    }

    private void OnSidebarCardPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDraggingSidebarItem || _dragCandidateCard is null || sender is not Border card || !ReferenceEquals(card, _dragCandidateCard))
            return;

        if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
        {
            _dragCandidateCard = null;
            return;
        }

        var current = e.GetPosition(SidebarDragOverlay);
        var dx = current.X - _dragPressPoint.X;
        var dy = current.Y - _dragPressPoint.Y;
        if (dx * dx + dy * dy < 25) // 5px drag threshold so double-click opens cleanly without accidental drag
            return;

        _dragCandidateCard = null;
        StartSidebarDrag(card, e, current.Y);
    }

    private void OnSidebarCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragCandidateCard = null;
    }

    private void StartSidebarDrag(Border sourceCard, PointerEventArgs e, double pointerOverlayY)
    {
        if (Vm is null) return;

        if (sourceCard.Tag is DvrEndpointItemViewModel epVm)
        {
            _draggingIsPreset = false;
            _activeDragItemsControl = EndpointsItemsControl;
            _activeDragScrollViewer = EndpointsScrollViewer;
            _dragSourceIndex = Vm.Endpoints.IndexOf(epVm);
            SidebarGhostTitle.Text = epVm.Title;
            SidebarGhostSubtitle.Text = epVm.Subtitle;
            SidebarGhostDot.IsVisible = true;
            SidebarGhostDot.Background = TryParseBrush(epVm.StatusDotColor, "#38BDF8");
        }
        else if (sourceCard.Tag is LayoutPreset preset)
        {
            _draggingIsPreset = true;
            _activeDragItemsControl = PresetsItemsControl;
            _activeDragScrollViewer = PresetsScrollViewer;
            _dragSourceIndex = Vm.Presets.IndexOf(preset);
            SidebarGhostTitle.Text = preset.Name;
            SidebarGhostSubtitle.Text = $"{preset.Slots.Count} 路 · {GridLayoutHelper.ToDisplayName(preset.GridMode)}";
            SidebarGhostDot.IsVisible = false;
        }
        else
        {
            return;
        }

        if (_dragSourceIndex < 0 || _activeDragItemsControl is null || _activeDragScrollViewer is null)
            return;

        // Snapshot every item card in the list with an animated TranslateTransform for smooth 60fps live shifting
        _dragSnapshots.Clear();
        int count = _draggingIsPreset ? Vm.Presets.Count : Vm.Endpoints.Count;
        for (int i = 0; i < count; i++)
        {
            if (_activeDragItemsControl.ContainerFromIndex(i) is not Visual container)
                continue;
            var itemCard = FindDirectItemCard(container);
            if (itemCard is null)
                continue;

            var topPt = itemCard.TranslatePoint(new Point(0, 0), _activeDragItemsControl) ?? new Point(0, 0);
            var h = itemCard.Bounds.Height;
            var step = h + itemCard.Margin.Top + itemCard.Margin.Bottom;

            var tt = new TranslateTransform(0, 0);
            if (i != _dragSourceIndex)
            {
                tt.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = TranslateTransform.YProperty,
                        Duration = TimeSpan.FromMilliseconds(160),
                        Easing = new CubicEaseOut()
                    }
                ];
            }
            itemCard.RenderTransform = tt;
            _dragSnapshots.Add(new SidebarDragItemSnapshot(itemCard, tt, topPt.Y, h, step));
        }

        if (_dragSourceIndex >= _dragSnapshots.Count || _dragSnapshots.Count < 2)
        {
            CleanupSidebarDragVisuals();
            return;
        }

        _dragCardStep = _dragSnapshots[_dragSourceIndex].StepHeight;
        _dragTargetIndex = _dragSourceIndex;
        _isDraggingSidebarItem = true;
        _leftHideTimer.Stop();

        // Turn the original slot into a subtle placeholder
        var srcSnap = _dragSnapshots[_dragSourceIndex];
        srcSnap.Card.Opacity = 0.20;

        // Size and reveal elevated floating ghost card
        var cardLeftInOverlay = sourceCard.TranslatePoint(new Point(0, 0), SidebarDragOverlay)?.X ?? 8;
        SidebarDragGhost.Width = Math.Max(140, sourceCard.Bounds.Width);
        Canvas.SetLeft(SidebarDragGhost, cardLeftInOverlay);
        SidebarDragGhost.IsVisible = true;

        SidebarInsertIndicator.Width = Math.Max(120, sourceCard.Bounds.Width);
        Canvas.SetLeft(SidebarInsertIndicator, cardLeftInOverlay);

        _capturedDragPointer = e.Pointer;
        e.Pointer.Capture(SidebarBorder);
        _lastDragPointerOverlayY = pointerOverlayY;
        UpdateSidebarDragPosition(pointerOverlayY);
        _sidebarAutoScrollTimer.Start();
    }

    private void OnSidebarOverlayPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSidebarItem) return;

        var pos = e.GetPosition(SidebarDragOverlay);
        _lastDragPointerOverlayY = pos.Y;
        UpdateSidebarDragPosition(pos.Y);
        e.Handled = true;
    }

    private void OnSidebarOverlayPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingSidebarItem) return;
        EndSidebarDrag(commit: true);
        e.Handled = true;
    }

    private void OnSidebarPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_isDraggingSidebarItem)
            EndSidebarDrag(commit: false);
    }

    private void OnSidebarAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_isDraggingSidebarItem || _activeDragScrollViewer is null)
            return;

        var svTopLeft = _activeDragScrollViewer.TranslatePoint(new Point(0, 0), SidebarDragOverlay);
        if (svTopLeft is null) return;

        double topEdge = svTopLeft.Value.Y;
        double bottomEdge = topEdge + _activeDragScrollViewer.Bounds.Height;
        const double hotZone = 34.0;
        double deltaY = 0;

        if (_lastDragPointerOverlayY < topEdge + hotZone)
        {
            double ratio = Math.Clamp((topEdge + hotZone - _lastDragPointerOverlayY) / hotZone, 0.15, 1.0);
            deltaY = -ratio * 9.0;
        }
        else if (_lastDragPointerOverlayY > bottomEdge - hotZone)
        {
            double ratio = Math.Clamp((_lastDragPointerOverlayY - (bottomEdge - hotZone)) / hotZone, 0.15, 1.0);
            deltaY = ratio * 9.0;
        }

        if (Math.Abs(deltaY) < 0.1)
            return;

        var current = _activeDragScrollViewer.Offset;
        double maxScrollY = Math.Max(0, _activeDragScrollViewer.Extent.Height - _activeDragScrollViewer.Viewport.Height);
        double nextY = Math.Clamp(current.Y + deltaY, 0, maxScrollY);
        if (Math.Abs(nextY - current.Y) > 0.05)
        {
            _activeDragScrollViewer.Offset = new Vector(current.X, nextY);
            UpdateSidebarDragPosition(_lastDragPointerOverlayY);
        }
    }

    private void UpdateSidebarDragPosition(double pointerOverlayY)
    {
        if (!_isDraggingSidebarItem || _activeDragItemsControl is null || _activeDragScrollViewer is null)
            return;

        var svOrigin = _activeDragScrollViewer.TranslatePoint(new Point(0, 0), SidebarDragOverlay) ?? new Point(0, 0);
        double svTop = svOrigin.Y;
        double svBottom = svTop + _activeDragScrollViewer.Bounds.Height;

        double ghostHeight = SidebarDragGhost.Bounds.Height > 0 ? SidebarDragGhost.Bounds.Height : 54;
        double ghostTop = pointerOverlayY - Math.Min(_dragPointerOffsetInCardY, ghostHeight * 0.75);
        ghostTop = Math.Clamp(ghostTop, Math.Max(4, svTop - 8), Math.Max(4, svBottom - ghostHeight + 8));
        Canvas.SetTop(SidebarDragGhost, ghostTop);

        // Map ghost center into ItemsControl coordinates (automatically accounts for ScrollViewer offset)
        var listOrigin = _activeDragItemsControl.TranslatePoint(new Point(0, 0), SidebarDragOverlay) ?? new Point(0, 0);
        double ghostCenterInListY = (ghostTop + ghostHeight * 0.5) - listOrigin.Y;

        int newTarget = 0;
        for (int i = 0; i < _dragSnapshots.Count; i++)
        {
            if (i == _dragSourceIndex) continue;
            var item = _dragSnapshots[i];
            double midY = item.BaseTop + item.Height * 0.5;
            if (ghostCenterInListY > midY)
                newTarget++;
        }
        newTarget = Math.Clamp(newTarget, 0, _dragSnapshots.Count - 1);
        _dragTargetIndex = newTarget;

        // Smoothly slide displaced cards out of the way to open a real visual gap!
        for (int i = 0; i < _dragSnapshots.Count; i++)
        {
            if (i == _dragSourceIndex) continue;

            double targetOffset = 0;
            if (newTarget > _dragSourceIndex && i > _dragSourceIndex && i <= newTarget)
            {
                targetOffset = -_dragCardStep;
            }
            else if (newTarget < _dragSourceIndex && i >= newTarget && i < _dragSourceIndex)
            {
                targetOffset = _dragCardStep;
            }

            if (Math.Abs(_dragSnapshots[i].Transform.Y - targetOffset) > 0.1)
                _dragSnapshots[i].Transform.Y = targetOffset;
        }

        // Position glowing insertion indicator line right inside the opened gap
        if (newTarget == _dragSourceIndex)
        {
            SidebarInsertIndicator.IsVisible = false;
        }
        else
        {
            double lineYInList = newTarget > _dragSourceIndex
                ? _dragSnapshots[newTarget].BaseTop + _dragSnapshots[newTarget].Height - _dragCardStep + 1
                : _dragSnapshots[newTarget].BaseTop - 4;
            double lineYOverlay = listOrigin.Y + lineYInList - 4;
            SidebarInsertIndicator.IsVisible = lineYOverlay >= svTop - 4 && lineYOverlay <= svBottom + 2;
            Canvas.SetTop(SidebarInsertIndicator, lineYOverlay);
        }
    }

    private void EndSidebarDrag(bool commit)
    {
        _sidebarAutoScrollTimer.Stop();

        var sourceIndex = _dragSourceIndex;
        var targetIndex = _dragTargetIndex;
        var isPreset = _draggingIsPreset;

        CleanupSidebarDragVisuals();

        if (commit && Vm is not null && sourceIndex >= 0 && targetIndex >= 0 && sourceIndex != targetIndex)
        {
            if (isPreset)
                Vm.MovePresetByIndex(sourceIndex, targetIndex);
            else
                Vm.MoveEndpointByIndex(sourceIndex, targetIndex);
        }
    }

    private void CleanupSidebarDragVisuals()
    {
        foreach (var snap in _dragSnapshots)
        {
            snap.Transform.Transitions = null;
            snap.Transform.Y = 0;
            snap.Card.RenderTransform = null;
            snap.Card.Opacity = 1.0;
        }
        _dragSnapshots.Clear();

        SidebarDragGhost.IsVisible = false;
        SidebarInsertIndicator.IsVisible = false;

        if (_capturedDragPointer is not null)
        {
            try { _capturedDragPointer.Capture(null); } catch { }
            _capturedDragPointer = null;
        }

        _isDraggingSidebarItem = false;
        _dragCandidateCard = null;
        _dragSourceIndex = -1;
        _dragTargetIndex = -1;
        _activeDragItemsControl = null;
        _activeDragScrollViewer = null;
    }

    private static Border? FindDirectItemCard(Visual container)
    {
        if (container is Border b && (b.Tag is DvrEndpointItemViewModel || b.Tag is LayoutPreset))
            return b;

        foreach (var desc in container.GetVisualDescendants())
        {
            if (desc is Border child && (child.Tag is DvrEndpointItemViewModel || child.Tag is LayoutPreset))
                return child;
        }
        return null;
    }

    private static IBrush TryParseBrush(string? colorHex, string fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(colorHex))
                return new SolidColorBrush(Color.Parse(colorHex));
        }
        catch { }
        return new SolidColorBrush(Color.Parse(fallback));
    }

    // --- Smooth 60fps Video Wall Drag-and-Swap (Live Video Ghost + Dual-Axis Glide Animation) ---
    private void OnSlotDragStartRequested(int sourceSlotIndex, PointerEventArgs e, Point pressOffsetInSlot)
    {
        if (Vm is null || _isDraggingWallSlot || _isDraggingSidebarItem)
            return;

        if (!Vm.AllowDragReorder || Vm.IsZoomedSingleView)
            return;

        _wallDragSnapshots.Clear();
        WallSlotDragSnapshot? sourceSnap = null;

        foreach (var child in VideoWallGrid.Children)
        {
            if (child is not VideoSlotView view || view.DataContext is not VideoSlotViewModel slotVm)
                continue;

            var origin = view.TranslatePoint(new Point(0, 0), VideoWallDragOverlay);
            if (origin is null || view.Bounds.Width <= 0 || view.Bounds.Height <= 0)
                continue;

            var rect = new Rect(origin.Value, view.Bounds.Size);
            var tt = new TranslateTransform(0, 0);
            if (slotVm.SlotIndex != sourceSlotIndex)
            {
                tt.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = TranslateTransform.XProperty,
                        Duration = TimeSpan.FromMilliseconds(200),
                        Easing = new CubicEaseOut()
                    },
                    new DoubleTransition
                    {
                        Property = TranslateTransform.YProperty,
                        Duration = TimeSpan.FromMilliseconds(200),
                        Easing = new CubicEaseOut()
                    }
                ];
            }
            view.RenderTransform = tt;
            view.ZIndex = 0;

            var snap = new WallSlotDragSnapshot(view, slotVm, tt, rect);
            _wallDragSnapshots.Add(snap);
            if (slotVm.SlotIndex == sourceSlotIndex)
                sourceSnap = snap;
        }

        if (sourceSnap is null || _wallDragSnapshots.Count < 2)
        {
            CleanupWallSlotDragVisuals();
            return;
        }

        _isDraggingWallSlot = true;
        _wallDragSourceIndex = sourceSlotIndex;
        _wallDragTargetIndex = sourceSlotIndex;

        // Turn source slot into subtle placeholder
        sourceSnap.View.Opacity = 0.24;

        // Compute comfortable floating live-video ghost card size (scaled proportionally so it never blocks the whole wall)
        double srcW = sourceSnap.BaseBounds.Width;
        double srcH = sourceSnap.BaseBounds.Height;
        double ghostW = Math.Clamp(srcW * 0.88, 176, 360);
        double aspect = srcH > 1 ? srcH / srcW : 0.62;
        double ghostH = Math.Clamp(ghostW * aspect, 110, 240);

        _wallGhostAnchorRatioX = srcW > 1 ? Math.Clamp(pressOffsetInSlot.X / srcW, 0.15, 0.85) : 0.5;
        _wallGhostAnchorRatioY = srcH > 1 ? Math.Clamp(pressOffsetInSlot.Y / srcH, 0.15, 0.85) : 0.5;

        VideoWallDragGhost.Width = ghostW;
        VideoWallDragGhost.Height = ghostH;
        VideoWallGhostTitle.Text = string.IsNullOrWhiteSpace(sourceSnap.Slot.Title)
            ? $"畫面格 #{sourceSlotIndex + 1}"
            : sourceSnap.Slot.Title;
        VideoWallGhostHint.Text = "拖曳至目標畫面格即可互換 · Esc 取消";

        // Attach live decoding surface directly to floating ghost so video keeps playing while dragging!
        _wallGhostLiveSlot = sourceSnap.Slot;
        VideoWallGhostImage.Source = sourceSnap.Slot.FrameBitmap;
        _wallGhostLiveSlot.FrameSurfaceUpdated += OnWallGhostLiveFrameUpdated;

        VideoWallDragGhost.IsVisible = true;
        VideoWallDropTargetBox.IsVisible = false;

        _capturedWallDragPointer = e.Pointer;
        e.Pointer.Capture(VideoWallHostGrid);

        UpdateWallSlotDragPosition(e.GetPosition(VideoWallDragOverlay));
        e.Handled = true;
    }

    private void OnWallGhostLiveFrameUpdated()
    {
        if (!_isDraggingWallSlot || _wallGhostLiveSlot is null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDraggingWallSlot || _wallGhostLiveSlot is null)
                return;
            VideoWallGhostImage.Source = _wallGhostLiveSlot.FrameBitmap;
            VideoWallGhostImage.InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private void OnWallDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingWallSlot) return;
        UpdateWallSlotDragPosition(e.GetPosition(VideoWallDragOverlay));
        e.Handled = true;
    }

    private void OnWallDragPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingWallSlot) return;
        EndWallSlotDrag(commit: true);
        e.Handled = true;
    }

    private void OnWallDragPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_isDraggingWallSlot)
            EndWallSlotDrag(commit: false);
    }

    private void UpdateWallSlotDragPosition(Point pointerOverlayPos)
    {
        if (!_isDraggingWallSlot) return;

        double overlayW = VideoWallDragOverlay.Bounds.Width;
        double overlayH = VideoWallDragOverlay.Bounds.Height;
        double ghostW = VideoWallDragGhost.Width;
        double ghostH = VideoWallDragGhost.Height;

        double ghostLeft = pointerOverlayPos.X - ghostW * _wallGhostAnchorRatioX;
        double ghostTop = pointerOverlayPos.Y - ghostH * _wallGhostAnchorRatioY;
        if (overlayW > ghostW)
            ghostLeft = Math.Clamp(ghostLeft, 4, overlayW - ghostW - 4);
        if (overlayH > ghostH)
            ghostTop = Math.Clamp(ghostTop, 4, overlayH - ghostH - 4);

        Canvas.SetLeft(VideoWallDragGhost, ghostLeft);
        Canvas.SetTop(VideoWallDragGhost, ghostTop);

        // Hit-test target slot using original bounds
        WallSlotDragSnapshot? sourceSnap = null;
        WallSlotDragSnapshot? hoveredSnap = null;
        foreach (var snap in _wallDragSnapshots)
        {
            if (snap.Slot.SlotIndex == _wallDragSourceIndex)
                sourceSnap = snap;
            if (snap.BaseBounds.Contains(pointerOverlayPos))
                hoveredSnap = snap;
        }

        int newTargetIdx = hoveredSnap is not null ? hoveredSnap.Slot.SlotIndex : _wallDragSourceIndex;
        if (newTargetIdx == _wallDragTargetIndex)
            return;

        _wallDragTargetIndex = newTargetIdx;

        // Smoothly glide the hovered target slot into the source slot's position so user sees the live swap preview!
        foreach (var snap in _wallDragSnapshots)
        {
            if (snap.Slot.SlotIndex == _wallDragSourceIndex)
                continue;

            if (sourceSnap is not null && snap.Slot.SlotIndex == newTargetIdx && newTargetIdx != _wallDragSourceIndex)
            {
                double dx = sourceSnap.BaseBounds.Center.X - snap.BaseBounds.Center.X;
                double dy = sourceSnap.BaseBounds.Center.Y - snap.BaseBounds.Center.Y;
                snap.View.ZIndex = 12;
                snap.Transform.X = dx;
                snap.Transform.Y = dy;
            }
            else
            {
                snap.View.ZIndex = 0;
                snap.Transform.X = 0;
                snap.Transform.Y = 0;
            }
        }

        if (hoveredSnap is not null && newTargetIdx != _wallDragSourceIndex)
        {
            var r = hoveredSnap.BaseBounds;
            Canvas.SetLeft(VideoWallDropTargetBox, r.X + 2);
            Canvas.SetTop(VideoWallDropTargetBox, r.Y + 2);
            VideoWallDropTargetBox.Width = Math.Max(20, r.Width - 4);
            VideoWallDropTargetBox.Height = Math.Max(20, r.Height - 4);
            var targetTitle = string.IsNullOrWhiteSpace(hoveredSnap.Slot.Title)
                ? $"格 #{newTargetIdx + 1}"
                : hoveredSnap.Slot.Title;
            VideoWallDropTargetLabel.Text = $"⇄ 放開與「{targetTitle}」互換";
            VideoWallGhostHint.Text = $"放開即與「{targetTitle}」交換位置";
            VideoWallDropTargetBox.IsVisible = true;
        }
        else
        {
            VideoWallDropTargetBox.IsVisible = false;
            VideoWallGhostHint.Text = "拖曳至目標畫面格即可互換 · Esc 取消";
        }
    }

    private async void EndWallSlotDrag(bool commit)
    {
        int srcIdx = _wallDragSourceIndex;
        int dstIdx = _wallDragTargetIndex;

        CleanupWallSlotDragVisuals();

        if (commit && Vm is not null && srcIdx >= 0 && dstIdx >= 0 && srcIdx != dstIdx)
        {
            await Vm.SwapSlotsAsync(srcIdx, dstIdx);
        }
    }

    private void CleanupWallSlotDragVisuals()
    {
        if (_wallGhostLiveSlot is not null)
        {
            _wallGhostLiveSlot.FrameSurfaceUpdated -= OnWallGhostLiveFrameUpdated;
            _wallGhostLiveSlot = null;
        }

        foreach (var snap in _wallDragSnapshots)
        {
            snap.Transform.Transitions = null;
            snap.Transform.X = 0;
            snap.Transform.Y = 0;
            snap.View.RenderTransform = null;
            snap.View.Opacity = 1.0;
            snap.View.ZIndex = 0;
        }
        _wallDragSnapshots.Clear();

        VideoWallDragGhost.IsVisible = false;
        VideoWallDropTargetBox.IsVisible = false;
        VideoWallGhostImage.Source = null;

        if (_capturedWallDragPointer is not null)
        {
            try { _capturedWallDragPointer.Capture(null); } catch { }
            _capturedWallDragPointer = null;
        }

        _isDraggingWallSlot = false;
        _wallDragSourceIndex = -1;
        _wallDragTargetIndex = -1;
    }

    private async void OnAddEndpointClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var dlg = new EndpointDialog();
        await dlg.ShowDialog(this);
        if (dlg.Result is not null)
            Vm.AddOrUpdateEndpoint(dlg.Result, isNew: true);
    }

    private void OnToggleExpandEndpointClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: DvrEndpointItemViewModel epVm })
            epVm.IsExpanded = !epVm.IsExpanded;
    }

    private async void OnChannelClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not null && sender is Button { Tag: DvrChannelItemViewModel chVm })
            await Vm.AssignChannelToSelectedSlotAsync(chVm);
    }

    private void OnEndpointMenuClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is null || sender is not Button { Tag: DvrEndpointItemViewModel epVm } btn)
            return;

        var openItem = new MenuItem { Header = "快速開啟此站點（自動合適切割）" };
        openItem.Click += async (_, _) => await Vm.QuickOpenEndpointAsync(epVm);

        var editItem = new MenuItem { Header = "編輯站點設定" };
        editItem.Click += async (_, _) =>
        {
            var dlg = new EndpointDialog(epVm.Endpoint);
            await dlg.ShowDialog(this);
            if (dlg.Result is not null)
                Vm.AddOrUpdateEndpoint(dlg.Result, isNew: false);
        };

        var deleteItem = new MenuItem { Header = "刪除此 DVR 端點" };
        deleteItem.Click += async (_, _) => await Vm.DeleteEndpointAsync(epVm);

        var menu = new ContextMenu
        {
            ItemsSource = new Control[] { openItem, editItem, new Separator(), deleteItem }
        };
        menu.Open(btn);
    }

    private void OnSlotForensicRegionSelected(int slotIndex, float normX, float normY, float normW, float normH)
    {
        if (Vm is null || slotIndex < 0 || slotIndex >= Vm.AllSlots.Count)
            return;

        var slot = Vm.AllSlots[slotIndex];
        if (!slot.TryCopyLatestFrameBgra(out var bgra, out var w, out var h))
        {
            Vm.ActivityStatusText = "尚未收到有效影像畫面，無法進行區域清晰化分析";
            return;
        }

        // Keep the sharpest frame frozen while the forensic window is open; unfreeze automatically on close
        slot.HoldFrozenForForensicWindow(true);

        // If currently in active remote playback (not yet paused), auto-pause playback so the moment stays parked
        if (Vm.IsPlaybackMode && !Vm.IsPlaybackPaused)
            _ = Vm.TogglePlaybackPauseAsync();

        var win = new ForensicEnhanceWindow(
            Vm,
            slot.EndpointId ?? string.Empty,
            string.IsNullOrWhiteSpace(slot.EndpointDisplayName) ? slot.Title : slot.EndpointDisplayName,
            Math.Max(0, slot.ChannelIndex),
            slot.LastObservedTimestampUnix,
            bgra,
            w,
            h,
            normX,
            normY,
            normW,
            normH,
            plate =>
            {
                if (_smartSearchWindow is null)
                {
                    _smartSearchWindow = new SmartSearchWindow(Vm);
                    _smartSearchWindow.Closed += (_, _) => _smartSearchWindow = null;
                }
                _smartSearchWindow.SearchByPlateKeyword(this, plate);
            });

        win.Closed += (_, _) => slot.HoldFrozenForForensicWindow(false);
        win.Show(this);
    }

    private async void OnSaveLayoutChangesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null || !Vm.HasUnsavedLayoutChanges)
            return;

        if (Vm.RequiresNewPresetNameOnSave)
        {
            var (suggested, siteCount, slotCount) = Vm.GetSuggestedIntegratedPresetInfo();
            var dlg = new SavePresetNameDialog(suggested, siteCount, slotCount);
            await dlg.ShowDialog(this);
            if (!string.IsNullOrWhiteSpace(dlg.PresetName))
                Vm.SaveCurrentLayoutAsNewPreset(dlg.PresetName);
            return;
        }

        Vm.SaveCurrentLayoutInPlace();
    }

    private async void OnOpenSettingsDialogClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var dlg = new SettingsDialog(Vm);
        await dlg.ShowDialog(this);
    }

    private async void OnOpenLicenseDialogClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var dlg = new LicenseDialog(Vm);
        await dlg.ShowDialog(this);
    }

    private void OnOpenSmartSearchClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;

        if (_smartSearchWindow is null)
        {
            _smartSearchWindow = new SmartSearchWindow(Vm);
            _smartSearchWindow.Closed += (_, _) => _smartSearchWindow = null;
            _smartSearchWindow.Show(this);
            return;
        }

        _smartSearchWindow.ShowAndRestore(this);
    }

    private async void OnOpenUpdateDialogClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var info = Vm.AvailableUpdateInfo;
        if (info is null)
        {
            try
            {
                info = await Vm.CheckForUpdateAsync(silent: false);
            }
            catch (Exception ex)
            {
                Vm.ActivityStatusText = $"檢查更新失敗：{ex.Message}";
                return;
            }
        }

        if (info is not null && info.IsUpdateAvailable)
        {
            var dlg = new UpdateDialog(Vm, info);
            await dlg.ShowDialog(this);
        }
    }

    private void OnOpenRemoteBackupClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;

        if (_remoteBackupWindow is null)
        {
            _remoteBackupWindow = new RemoteBackupDialog(Vm);
            _remoteBackupWindow.Closed += (_, _) => _remoteBackupWindow = null;
            _remoteBackupWindow.Show(this);
            return;
        }

        if (_remoteBackupWindow.WindowState == WindowState.Minimized)
            _remoteBackupWindow.WindowState = WindowState.Normal;
        _remoteBackupWindow.Activate();
    }
}
