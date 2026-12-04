using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using OmniWatch.AI.Models;
using OmniWatch.AI.Services;
using OmniWatch.AI.Storage;
using OmniWatch.App.ViewModels;
using OmniWatch.Core.Models;

namespace OmniWatch.App.Views;

public sealed class SmartSearchResultItem : IDisposable
{
    public AiDetectionEvent Event { get; }
    public long FirstTimestampUnix { get; }
    public long LastTimestampUnix { get; }
    public int MergedCount { get; }
    public bool HasMergedBadge => MergedCount > 1;
    public string MergedBadgeText => $"×{MergedCount} 相似已合併";
    public Bitmap? Thumbnail { get; }
    public bool HasThumbnailImage => Thumbnail is not null;
    public bool HasPlate => !string.IsNullOrWhiteSpace(Event.PlateNumber);
    public string PlateText => Event.PlateNumber ?? string.Empty;
    public bool HasLocalVideo => Event.HasLocalVideo;
    public string TimeText
    {
        get
        {
            if (MergedCount > 1 && LastTimestampUnix > FirstTimestampUnix)
            {
                var first = DateTimeOffset.FromUnixTimeSeconds(FirstTimestampUnix).LocalDateTime;
                var last = DateTimeOffset.FromUnixTimeSeconds(LastTimestampUnix).LocalDateTime;
                return $"{first:yyyy/MM/dd HH:mm:ss} ~ {last:HH:mm:ss}";
            }
            return Event.LocalTimeText;
        }
    }
    public string SourceText => $"{Event.EndpointName} · {Event.ChannelLabel}";
    public string ConfidenceText => $"信心度 {Event.Confidence:P0}";

    public string CategoryLabel => Event.Category switch
    {
        DetectionCategory.Person => $"👤 {Event.Label}",
        DetectionCategory.Vehicle => $"🚗 {Event.Label}",
        DetectionCategory.LicensePlate => "🔢 台灣車牌",
        _ => Event.Label
    };

    public IBrush CategoryBadgeBrush => Event.Category switch
    {
        DetectionCategory.Person => new SolidColorBrush(Color.Parse("#059669")),
        DetectionCategory.Vehicle => new SolidColorBrush(Color.Parse("#0284C7")),
        DetectionCategory.LicensePlate => new SolidColorBrush(Color.Parse("#B45309")),
        _ => new SolidColorBrush(Color.Parse("#334155"))
    };

    public IBrush CategoryForeground => Brushes.White;

    public string DetailPathText => Event.HasLocalVideo
        ? $"錄影檔：{Event.VideoPath}"
        : !string.IsNullOrWhiteSpace(Event.ThumbnailPath)
            ? $"縮圖檔：{Event.ThumbnailPath}"
            : "僅記錄時間軸（可點右側「遠端回放」從 DVR 調閱）";

    public SmartSearchResultItem(AiDetectionEvent ev, int mergedCount = 1, long? firstTs = null, long? lastTs = null)
    {
        Event = ev;
        MergedCount = Math.Max(1, mergedCount);
        FirstTimestampUnix = firstTs ?? ev.TimestampUnix;
        LastTimestampUnix = lastTs ?? ev.TimestampUnix;
        Thumbnail = LoadBitmapNonLocking(ev.ThumbnailPath);
    }

    private static Bitmap? LoadBitmapNonLocking(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => Thumbnail?.Dispose();
}

public partial class SmartSearchWindow : Window
{
    private sealed record EndpointOption(string? Id, DvrEndpoint? Endpoint, string Display)
    {
        public override string ToString() => Display;
    }

    private sealed record ChannelOption(int? ChannelIndex, string Display)
    {
        public override string ToString() => Display;
    }

    private readonly MainWindowViewModel _mainVm;
    private readonly ObservableCollection<SmartSearchResultItem> _items = [];
    private List<AiDetectionEvent> _rawEvents = [];
    private List<AiDetectionEvent> _displayedEvents = [];
    private CancellationTokenSource? _remoteScanCts;
    private bool _allowRealClose;

    public SmartSearchWindow(MainWindowViewModel mainVm)
    {
        InitializeComponent();
        _mainVm = mainVm;

        ResultsList.ItemsSource = _items;
        FromDatePicker.SelectedDate = DateTime.Today.AddDays(-7);
        ToDatePicker.SelectedDate = DateTime.Today;
        DbPathText.Text = $"事件庫：{_mainVm.EventDatabase.DatabasePath}";

        InitializeRemoteTimePickers();
        PopulateEndpoints();
        ExecuteSearch();

        _mainVm.AiEngine.EventRecorded += OnLiveEventRecorded;
        Closing += (_, args) =>
        {
            // Hide instead of destroying so reopening restores exact tab, filters, scan results & scroll position
            if (!_allowRealClose)
            {
                args.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _mainVm.AiEngine.EventRecorded -= OnLiveEventRecorded;
            CancelRemoteScan();
            DisposeItems();
        };
    }

    public void ShowAndRestore(Window owner)
    {
        RefreshEndpointsPreservingSelection();
        if (!IsVisible)
            Show(owner);
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    public void SearchByPlateKeyword(Window owner, string plateNumber)
    {
        LocalFilterPanel.IsVisible = true;
        RemoteScanPanel.IsVisible = false;
        TabLocalEventsBtn.Classes.Set("accent", true);
        TabLocalEventsBtn.Classes.Set("tool", false);
        TabRemoteScanBtn.Classes.Set("accent", false);
        TabRemoteScanBtn.Classes.Set("tool", true);

        RefreshEndpointsPreservingSelection();
        EndpointCombo.SelectedIndex = 0;
        CategoryCombo.SelectedIndex = 3; // License Plate
        PlateKeywordBox.Text = plateNumber;
        ExecuteSearch();

        if (!IsVisible)
            Show(owner);
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    // Parameterless constructor for Avalonia XAML previewer / designer safety
    public SmartSearchWindow() : this(new MainWindowViewModel())
    {
    }

    private void InitializeRemoteTimePickers()
    {
        var hours = _mainVm.HourOptions;
        var minSecs = _mainVm.MinuteSecondOptions;

        RemoteStartHourCombo.ItemsSource = hours;
        RemoteStartMinCombo.ItemsSource = minSecs;
        RemoteStartSecCombo.ItemsSource = minSecs;

        RemoteEndHourCombo.ItemsSource = hours;
        RemoteEndMinCombo.ItemsSource = minSecs;
        RemoteEndSecCombo.ItemsSource = minSecs;

        var now = DateTime.Now;
        var start = now.AddMinutes(-30);

        RemoteStartDatePicker.SelectedDate = start.Date;
        RemoteStartHourCombo.SelectedIndex = start.Hour;
        RemoteStartMinCombo.SelectedIndex = start.Minute;
        RemoteStartSecCombo.SelectedIndex = 0;

        RemoteEndDatePicker.SelectedDate = now.Date;
        RemoteEndHourCombo.SelectedIndex = now.Hour;
        RemoteEndMinCombo.SelectedIndex = now.Minute;
        RemoteEndSecCombo.SelectedIndex = now.Second;
    }

    private void PopulateEndpoints()
    {
        var localOpts = new List<EndpointOption> { new(null, null, "全部站點") };
        var remoteOpts = new List<EndpointOption>();

        foreach (var ep in _mainVm.GetAllEndpoints())
        {
            localOpts.Add(new EndpointOption(ep.Id, ep, ep.DisplayLabel));
            remoteOpts.Add(new EndpointOption(ep.Id, ep, ep.DisplayLabel));
        }

        EndpointCombo.ItemsSource = localOpts;
        EndpointCombo.SelectedIndex = 0;

        RemoteEndpointCombo.ItemsSource = remoteOpts;
        if (remoteOpts.Count > 0)
            RemoteEndpointCombo.SelectedIndex = 0;
    }

    private void RefreshEndpointsPreservingSelection()
    {
        var prevLocalId = (EndpointCombo.SelectedItem as EndpointOption)?.Id;
        var prevRemoteId = (RemoteEndpointCombo.SelectedItem as EndpointOption)?.Id;
        var prevChannelIdx = (RemoteChannelCombo.SelectedItem as ChannelOption)?.ChannelIndex;

        var localOpts = new List<EndpointOption> { new(null, null, "全部站點") };
        var remoteOpts = new List<EndpointOption>();
        foreach (var ep in _mainVm.GetAllEndpoints())
        {
            localOpts.Add(new EndpointOption(ep.Id, ep, ep.DisplayLabel));
            remoteOpts.Add(new EndpointOption(ep.Id, ep, ep.DisplayLabel));
        }

        EndpointCombo.ItemsSource = localOpts;
        var localMatch = localOpts.FindIndex(x => x.Id == prevLocalId);
        EndpointCombo.SelectedIndex = localMatch >= 0 ? localMatch : 0;

        RemoteEndpointCombo.ItemsSource = remoteOpts;
        if (remoteOpts.Count > 0)
        {
            var remoteMatch = remoteOpts.FindIndex(x => x.Id == prevRemoteId);
            RemoteEndpointCombo.SelectedIndex = remoteMatch >= 0 ? remoteMatch : 0;
            if (RemoteChannelCombo.ItemsSource is List<ChannelOption> chList)
            {
                var chMatch = chList.FindIndex(c => c.ChannelIndex == prevChannelIdx);
                if (chMatch >= 0)
                    RemoteChannelCombo.SelectedIndex = chMatch;
            }
        }
    }

    private void OnRemoteEndpointChanged(object? sender, SelectionChangedEventArgs e)
    {
        var chOpts = new List<ChannelOption>();
        if (RemoteEndpointCombo.SelectedItem is EndpointOption { Endpoint: not null } opt)
        {
            var count = Math.Clamp(opt.Endpoint.ChannelCount, 1, 36);
            for (var i = 0; i < count; i++)
                chOpts.Add(new ChannelOption(i, $"CH{i + 1:D2}"));
            if (count > 1)
                chOpts.Add(new ChannelOption(null, $"全部通道 (CH01~CH{count:D2})"));
        }

        RemoteChannelCombo.ItemsSource = chOpts;
        if (chOpts.Count > 0)
            RemoteChannelCombo.SelectedIndex = 0;
    }

    private void OnSelectLocalTabClick(object? sender, RoutedEventArgs e)
    {
        LocalFilterPanel.IsVisible = true;
        RemoteScanPanel.IsVisible = false;
        TabLocalEventsBtn.Classes.Set("accent", true);
        TabLocalEventsBtn.Classes.Set("tool", false);
        TabRemoteScanBtn.Classes.Set("accent", false);
        TabRemoteScanBtn.Classes.Set("tool", true);
        ExecuteSearch();
    }

    private void OnSelectRemoteTabClick(object? sender, RoutedEventArgs e)
    {
        LocalFilterPanel.IsVisible = false;
        RemoteScanPanel.IsVisible = true;
        TabLocalEventsBtn.Classes.Set("accent", false);
        TabLocalEventsBtn.Classes.Set("tool", true);
        TabRemoteScanBtn.Classes.Set("accent", true);
        TabRemoteScanBtn.Classes.Set("tool", false);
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

    private void OnRemoteTimePopupClosed(object? sender, EventArgs e)
    {
        Control[] pickers =
        [
            RemoteStartDatePicker, RemoteStartHourCombo, RemoteStartMinCombo, RemoteStartSecCombo,
            RemoteEndDatePicker, RemoteEndHourCombo, RemoteEndMinCombo, RemoteEndSecCombo
        ];

        foreach (var target in pickers)
        {
            if (ReferenceEquals(sender, target) || !IsCursorOverControl(target))
                continue;

            Dispatcher.UIThread.Post(() =>
            {
                if (target is ComboBox cb)
                    cb.IsDropDownOpen = true;
                else if (target is CalendarDatePicker dp)
                    dp.IsDropDownOpen = true;
            }, DispatcherPriority.Input);
            return;
        }
    }

    private void OnTimeComboWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ComboBox combo || combo.IsDropDownOpen || combo.ItemCount <= 0)
            return;

        int step = e.Delta.Y > 0 ? 1 : -1;
        combo.SelectedIndex = (combo.SelectedIndex + step + combo.ItemCount) % combo.ItemCount;
        e.Handled = true;
    }

    private async void OnStartRemoteScanClick(object? sender, RoutedEventArgs e)
    {
        if (RemoteEndpointCombo.SelectedItem is not EndpointOption { Endpoint: not null } epOpt)
        {
            StatusText.Text = "請先選擇要掃描的 DVR 站點";
            return;
        }

        if (RemoteChannelCombo.SelectedItem is not ChannelOption chOpt)
        {
            StatusText.Text = "請先選擇要掃描的通道";
            return;
        }

        var startDate = (RemoteStartDatePicker.SelectedDate ?? DateTime.Today).Date;
        var startLocal = startDate.Add(new TimeSpan(
            Math.Clamp(RemoteStartHourCombo.SelectedIndex, 0, 23),
            Math.Clamp(RemoteStartMinCombo.SelectedIndex, 0, 59),
            Math.Clamp(RemoteStartSecCombo.SelectedIndex, 0, 59)));

        var endDate = (RemoteEndDatePicker.SelectedDate ?? DateTime.Today).Date;
        var endLocal = endDate.Add(new TimeSpan(
            Math.Clamp(RemoteEndHourCombo.SelectedIndex, 0, 23),
            Math.Clamp(RemoteEndMinCombo.SelectedIndex, 0, 59),
            Math.Clamp(RemoteEndSecCombo.SelectedIndex, 0, 59)));

        if (endLocal <= startLocal)
        {
            StatusText.Text = "結束時間必須晚於開始時間，請重新選擇時間區間";
            return;
        }

        var channels = chOpt.ChannelIndex.HasValue
            ? new List<int> { chOpt.ChannelIndex.Value }
            : Enumerable.Range(0, Math.Clamp(epOpt.Endpoint.ChannelCount, 1, 36)).ToList();

        int stepSec = RemoteStepCombo.SelectedIndex switch
        {
            0 => 5,
            1 => 10,
            2 => 30,
            3 => 60,
            _ => 10
        };

        var quality = RemoteQualityCombo.SelectedIndex == 1
            ? StreamQualityProfile.SubStream
            : StreamQualityProfile.MainStream;

        DetectionCategory? category = RemoteCategoryCombo.SelectedIndex switch
        {
            1 => DetectionCategory.Person,
            2 => DetectionCategory.Vehicle,
            3 => DetectionCategory.LicensePlate,
            _ => null
        };

        var plateKeyword = string.IsNullOrWhiteSpace(RemotePlateBox.Text) ? null : RemotePlateBox.Text.Trim();

        CancelRemoteScan();
        _remoteScanCts = new CancellationTokenSource();
        var ct = _remoteScanCts.Token;

        // Clear current displayed list so remote scan hits appear cleanly in real-time
        DisposeItems();
        _rawEvents = [];
        _displayedEvents = [];
        EmptyStateText.IsVisible = false;

        StartRemoteScanBtn.IsEnabled = false;
        StopRemoteScanBtn.IsVisible = true;
        RemoteProgressRow.IsVisible = true;
        RemoteScanProgressBar.Value = 0;
        RemoteProgressLabel.Text = "0%";
        StatusText.Text = $"準備連線 {epOpt.Display} 掃描遠端錄影 ({startLocal:MM/dd HH:mm:ss} ~ {endLocal:MM/dd HH:mm:ss})...";

        var scanner = _mainVm.CreateRemoteAiScanner();
        var req = new RemoteScanRequest(
            epOpt.Endpoint,
            channels,
            startLocal,
            endLocal,
            stepSec,
            quality,
            category,
            plateKeyword,
            _mainVm.PreferHardwareDecode,
            _mainVm.ConfiguredAiModelsDirectory);

        try
        {
            int hits = await Task.Run(() => scanner.ScanAsync(
                req,
                progress => Dispatcher.UIThread.Post(() =>
                {
                    RemoteScanProgressBar.Value = progress.ProgressPercent;
                    RemoteProgressLabel.Text = $"{progress.ProgressPercent:F0}% ({progress.CompletedSteps}/{progress.TotalSteps})";
                    StatusText.Text = progress.StatusMessage;
                }),
                ev => Dispatcher.UIThread.Post(() =>
                {
                    _rawEvents.Insert(0, ev);
                    RebuildDisplayedItems(isRemoteLiveUpdate: true);
                }),
                ct), ct);

            EmptyStateText.IsVisible = _items.Count == 0;
            if (hits == 0)
            {
                StatusText.Text = $"遠端錄影掃描完成：此區間未偵測到符合條件的人／車／車牌（可調小步進或切回「全部類型」再試）";
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"已手動停止遠端錄影 AI 掃描（目前已找到 {_items.Count} 筆事件）";
            EmptyStateText.IsVisible = _items.Count == 0;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"遠端掃描錯誤：{ex.Message}";
        }
        finally
        {
            StartRemoteScanBtn.IsEnabled = true;
            StopRemoteScanBtn.IsVisible = false;
        }
    }

    private void OnStopRemoteScanClick(object? sender, RoutedEventArgs e)
    {
        CancelRemoteScan();
    }

    private void CancelRemoteScan()
    {
        var cts = Interlocked.Exchange(ref _remoteScanCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void OnLiveEventRecorded(AiDetectionEvent ev)
    {
        if (!LocalFilterPanel.IsVisible)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            StatusText.Text = $"⚡ 剛偵測到新事件：{ev.LocalTimeText} {ev.EndpointName} {ev.ChannelLabel} {ev.SummaryText}（按「🔄 重新整理」查看）";
        });
    }

    private void OnSearchClick(object? sender, RoutedEventArgs e) => ExecuteSearch();

    private void OnDeduplicateChanged(object? sender, RoutedEventArgs e)
    {
        if (_rawEvents.Count > 0 || _items.Count > 0)
            RebuildDisplayedItems(isRemoteLiveUpdate: false);
    }

    private void OnPlateBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ExecuteSearch();
            e.Handled = true;
        }
    }

    private void ExecuteSearch()
    {
        DateTime? fromLocal = FromDatePicker.SelectedDate?.Date;
        DateTime? toLocal = ToDatePicker.SelectedDate?.Date.AddDays(1).AddSeconds(-1);
        string? endpointId = (EndpointCombo.SelectedItem as EndpointOption)?.Id;
        DetectionCategory? category = CategoryCombo.SelectedIndex switch
        {
            1 => DetectionCategory.Person,
            2 => DetectionCategory.Vehicle,
            3 => DetectionCategory.LicensePlate,
            _ => null
        };
        string? plateKeyword = string.IsNullOrWhiteSpace(PlateKeywordBox.Text) ? null : PlateKeywordBox.Text.Trim();

        var query = new EventSearchQuery(fromLocal, toLocal, endpointId, category, plateKeyword, Limit: 600);
        _rawEvents = _mainVm.EventDatabase.Search(query);
        RebuildDisplayedItems(isRemoteLiveUpdate: false);
    }

    private void RebuildDisplayedItems(bool isRemoteLiveUpdate)
    {
        bool dedup = DeduplicateCheck?.IsChecked == true;

        DisposeItems();
        _displayedEvents = [];

        if (dedup)
        {
            var groups = EventDeduplicator.CollapseDuplicates(_rawEvents);
            foreach (var g in groups)
            {
                _displayedEvents.Add(g.Representative);
                _items.Add(new SmartSearchResultItem(g.Representative, g.MergedCount, g.FirstTimestampUnix, g.LastTimestampUnix));
            }
        }
        else
        {
            foreach (var ev in _rawEvents)
            {
                _displayedEvents.Add(ev);
                _items.Add(new SmartSearchResultItem(ev));
            }
        }

        EmptyStateText.IsVisible = _items.Count == 0;
        if (!isRemoteLiveUpdate)
        {
            var plateCount = _displayedEvents.Count(e => !string.IsNullOrWhiteSpace(e.PlateNumber));
            var videoCount = _displayedEvents.Count(e => e.HasLocalVideo);
            var collapsed = _rawEvents.Count - _displayedEvents.Count;
            var dedupInfo = dedup && collapsed > 0 ? $"（已合併排除 {collapsed} 筆重複）" : "";
            StatusText.Text = $"共顯示 {_items.Count} 筆事件{dedupInfo}（含 {plateCount} 筆車牌、{videoCount} 筆本機預錄 MP4）";
        }
    }

    private async void OnJumpRemotePlaybackClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SmartSearchResultItem item })
            await JumpToItemRemotePlaybackAsync(item);
    }

    private async void OnResultItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border { Tag: SmartSearchResultItem item })
        {
            e.Handled = true;
            await JumpToItemRemotePlaybackAsync(item);
        }
    }

    private async Task JumpToItemRemotePlaybackAsync(SmartSearchResultItem item)
    {
        StatusText.Text = $"已跳轉主畫面遠端回放：{item.SourceText} ({item.TimeText} 前 5 秒)";
        Hide();
        Owner?.Activate();
        // Jump to the earliest moment of this merged event group so the full arrival is visible
        var targetEvent = item.FirstTimestampUnix < item.Event.TimestampUnix
            ? new AiDetectionEvent
            {
                Id = item.Event.Id,
                EndpointId = item.Event.EndpointId,
                EndpointName = item.Event.EndpointName,
                ChannelIndex = item.Event.ChannelIndex,
                Category = item.Event.Category,
                Label = item.Event.Label,
                PlateNumber = item.Event.PlateNumber,
                Confidence = item.Event.Confidence,
                TimestampUnix = item.FirstTimestampUnix,
                ThumbnailPath = item.Event.ThumbnailPath,
                VideoPath = item.Event.VideoPath
            }
            : item.Event;
        await _mainVm.JumpToEventPlaybackAsync(targetEvent);
    }

    private void OnPlayLocalVideoClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SmartSearchResultItem item })
            return;

        if (!item.Event.HasLocalVideo || string.IsNullOrWhiteSpace(item.Event.VideoPath))
        {
            StatusText.Text = "找不到本機 MP4 檔案（可能已被移動或刪除）";
            return;
        }

        try
        {
            Hide();
            Process.Start(new ProcessStartInfo
            {
                FileName = item.Event.VideoPath,
                UseShellExecute = true
            });
            StatusText.Text = $"已開啟事件錄影：{Path.GetFileName(item.Event.VideoPath)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"無法播放影片：{ex.Message}";
        }
    }

    private void OnRevealFileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SmartSearchResultItem item })
            return;

        var target = item.Event.HasLocalVideo
            ? item.Event.VideoPath
            : item.Event.HasThumbnail
                ? item.Event.ThumbnailPath
                : null;

        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            StatusText.Text = "此事件無對應本機檔案";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{target}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"無法開啟資料夾：{ex.Message}";
        }
    }

    private void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (_displayedEvents.Count == 0)
        {
            StatusText.Text = "目前沒有可匯出的事件紀錄";
            return;
        }

        try
        {
            var reportsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "OmniWatch",
                "Reports");
            var path = Path.Combine(reportsDir, $"AI_Events_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            EventDatabase.ExportToCsv(_displayedEvents, path);
            StatusText.Text = $"已匯出 {_displayedEvents.Count} 筆事件報表至：{path}";

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"匯出 CSV 失敗：{ex.Message}";
        }
    }

    private void OnClearAllClick(object? sender, RoutedEventArgs e)
    {
        var deleted = _mainVm.EventDatabase.DeleteAll();
        ExecuteSearch();
        StatusText.Text = $"已清空 {deleted} 筆事件索引紀錄";
    }

    private void DisposeItems()
    {
        foreach (var item in _items)
            item.Dispose();
        _items.Clear();
    }
}
