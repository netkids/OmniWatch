using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using OmniWatch.App.Controls;
using OmniWatch.App.ViewModels;
using OmniWatch.Core.Models;

namespace OmniWatch.App.Views;

public partial class MainWindow : Window
{
    private readonly List<VideoSlotView> _slotViews = [];
    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private SmartSearchWindow? _smartSearchWindow;
    private bool _isRestoringWindowState = true;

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
            if (Vm is { IsFullScreen: true })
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

        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        KeyDown += OnWindowKeyDown;
        PropertyChanged += OnWindowPropertyChanged;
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
            view.SlotSwapRequested += async (from, to) => await Vm.SwapSlotsAsync(from, to);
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
        if (Vm is not { IsFullScreen: true }) return;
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
        PlaybackDatePicker.IsDropDownOpen ||
        PlaybackHourCombo.IsDropDownOpen ||
        PlaybackMinuteCombo.IsDropDownOpen ||
        PlaybackSecondCombo.IsDropDownOpen;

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

        switch (GridLayoutHelper.Normalize(Vm.CurrentLayout))
        {
            case GridLayoutMode.Single1x1:
                BuildUniformGrid(1, 1);
                break;
            case GridLayoutMode.Quad2x2:
                BuildUniformGrid(2, 2);
                break;
            case GridLayoutMode.Six1Plus5:
                BuildOnePlusFiveGrid();
                break;
            case GridLayoutMode.Nine3x3:
                BuildUniformGrid(3, 3);
                break;
            case GridLayoutMode.Sixteen4x4:
                BuildUniformGrid(4, 4);
                break;
            case GridLayoutMode.TwentyFive5x5:
                BuildUniformGrid(5, 5);
                break;
            case GridLayoutMode.ThirtySix6x6:
                BuildUniformGrid(6, 6);
                break;
        }
    }

    private void BuildUniformGrid(int rows, int cols)
    {
        for (var r = 0; r < rows; r++)
            VideoWallGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        for (var c = 0; c < cols; c++)
            VideoWallGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        var idx = 0;
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                if (idx >= _slotViews.Count) return;
                var view = _slotViews[idx++];
                Grid.SetRow(view, r);
                Grid.SetColumn(view, c);
                Grid.SetRowSpan(view, 1);
                Grid.SetColumnSpan(view, 1);
                VideoWallGrid.Children.Add(view);
            }
        }
    }

    private void BuildOnePlusFiveGrid()
    {
        for (var i = 0; i < 3; i++)
        {
            VideoWallGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            VideoWallGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        }

        var hero = _slotViews[0];
        Grid.SetRow(hero, 0);
        Grid.SetColumn(hero, 0);
        Grid.SetRowSpan(hero, 2);
        Grid.SetColumnSpan(hero, 2);
        VideoWallGrid.Children.Add(hero);

        (int Row, int Col)[] subPositions =
        [
            (0, 2),
            (1, 2),
            (2, 0),
            (2, 1),
            (2, 2)
        ];

        for (var i = 0; i < subPositions.Length; i++)
        {
            var view = _slotViews[i + 1];
            Grid.SetRow(view, subPositions[i].Row);
            Grid.SetColumn(view, subPositions[i].Col);
            Grid.SetRowSpan(view, 1);
            Grid.SetColumnSpan(view, 1);
            VideoWallGrid.Children.Add(view);
        }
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
}
