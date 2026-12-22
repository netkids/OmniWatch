using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OmniWatch.App.ViewModels;
using OmniWatch.Core.Models;
using OmniWatch.Media;

namespace OmniWatch.App.Views;

public partial class RemoteBackupDialog : Window
{
    private static readonly IBrush BrushPending = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush BrushActive = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush BrushDone = new SolidColorBrush(Color.Parse("#34D399"));
    private static readonly IBrush BrushWarn = new SolidColorBrush(Color.Parse("#FBBF24"));
    private static readonly IBrush BrushError = new SolidColorBrush(Color.Parse("#F87171"));

    private readonly MainWindowViewModel? _vm;
    private readonly List<(int ChannelIndex, CheckBox Box)> _channelChecks = [];
    private readonly Dictionary<int, TextBlock> _channelStatusLabels = [];
    private CancellationTokenSource? _backupCts;
    private bool _isRunning;
    private bool _suppressTimeEvents = true;

    public RemoteBackupDialog()
    {
        InitializeComponent();
    }

    public RemoteBackupDialog(MainWindowViewModel vm) : this()
    {
        _vm = vm;
        PopulateTimeCombos();
        PopulateEndpoints();
        InitializeDefaultTimes();
        OutputDirBox.Text = RemoteRecordingBackupService.GetDefaultBackupDirectory();
        _suppressTimeEvents = false;
        UpdateDurationSummary();

        Closing += (_, _) =>
        {
            try { _backupCts?.Cancel(); } catch { }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_isRunning)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    private void PopulateTimeCombos()
    {
        var hours = Enumerable.Range(0, 24).Select(i => $"{i:D2}").ToArray();
        var minSecs = Enumerable.Range(0, 60).Select(i => $"{i:D2}").ToArray();

        StartHourCombo.ItemsSource = hours;
        EndHourCombo.ItemsSource = hours;
        StartMinCombo.ItemsSource = minSecs;
        EndMinCombo.ItemsSource = minSecs;
        StartSecCombo.ItemsSource = minSecs;
        EndSecCombo.ItemsSource = minSecs;
    }

    private void PopulateEndpoints()
    {
        if (_vm is null) return;

        EndpointCombo.Items.Clear();
        var preferred = _vm.GetPreferredBackupEndpoint();
        int preferredIndex = 0;

        for (int i = 0; i < _vm.Endpoints.Count; i++)
        {
            var ep = _vm.Endpoints[i].Endpoint;
            var tag = ProtocolPresets.GetProtocolDisplayTag(ep.Protocol);
            EndpointCombo.Items.Add(new ComboBoxItem
            {
                Tag = ep,
                Content = $"{ep.DisplayLabel}  [{tag} · {ep.Host}:{ep.Port}]"
            });

            if (preferred is not null && string.Equals(ep.Id, preferred.Id, StringComparison.OrdinalIgnoreCase))
                preferredIndex = i;
        }

        if (EndpointCombo.Items.Count > 0)
        {
            EndpointCombo.SelectedIndex = preferredIndex;
            RebuildChannelCheckBoxes();
        }
        else
        {
            StartBackupButton.IsEnabled = false;
            StatusTitleText.Text = "尚無已設定的 DVR 站點，請先從主視窗左側新增站點。";
        }
    }

    private void InitializeDefaultTimes()
    {
        var start = _vm?.GetPreferredBackupStartLocal() ?? DateTime.Now.AddMinutes(-10);
        var end = start.AddMinutes(10);
        if (end > DateTime.Now)
        {
            end = DateTime.Now;
            start = end.AddMinutes(-10);
        }

        ApplyStartDateTime(start);
        ApplyEndDateTime(end);
    }

    private void ApplyStartDateTime(DateTime dt)
    {
        _suppressTimeEvents = true;
        StartDatePicker.SelectedDate = dt.Date;
        StartHourCombo.SelectedIndex = Math.Clamp(dt.Hour, 0, 23);
        StartMinCombo.SelectedIndex = Math.Clamp(dt.Minute, 0, 59);
        StartSecCombo.SelectedIndex = Math.Clamp(dt.Second, 0, 59);
        _suppressTimeEvents = false;
    }

    private void ApplyEndDateTime(DateTime dt)
    {
        _suppressTimeEvents = true;
        EndDatePicker.SelectedDate = dt.Date;
        EndHourCombo.SelectedIndex = Math.Clamp(dt.Hour, 0, 23);
        EndMinCombo.SelectedIndex = Math.Clamp(dt.Minute, 0, 59);
        EndSecCombo.SelectedIndex = Math.Clamp(dt.Second, 0, 59);
        _suppressTimeEvents = false;
    }

    private DateTime GetStartDateTime()
    {
        var d = (StartDatePicker.SelectedDate ?? DateTime.Today).Date;
        return d.AddHours(Math.Max(0, StartHourCombo.SelectedIndex))
                .AddMinutes(Math.Max(0, StartMinCombo.SelectedIndex))
                .AddSeconds(Math.Max(0, StartSecCombo.SelectedIndex));
    }

    private DateTime GetEndDateTime()
    {
        var d = (EndDatePicker.SelectedDate ?? DateTime.Today).Date;
        return d.AddHours(Math.Max(0, EndHourCombo.SelectedIndex))
                .AddMinutes(Math.Max(0, EndMinCombo.SelectedIndex))
                .AddSeconds(Math.Max(0, EndSecCombo.SelectedIndex));
    }

    private DvrEndpoint? GetSelectedEndpoint() =>
        (EndpointCombo.SelectedItem as ComboBoxItem)?.Tag as DvrEndpoint;

    private void OnEndpointChanged(object? sender, SelectionChangedEventArgs e)
    {
        RebuildChannelCheckBoxes();
    }

    private void RebuildChannelCheckBoxes()
    {
        if (ChannelsWrapPanel is null) return;

        ChannelsWrapPanel.Children.Clear();
        _channelChecks.Clear();

        var ep = GetSelectedEndpoint();
        if (ep is null)
            return;

        // Show warning if protocol doesn't normally support remote archive playback
        bool unsupportedPlayback = ep.Protocol is DvrProtocolType.HlsHttp or DvrProtocolType.Rtsp;
        if (ProtocolWarningBanner is not null && ProtocolWarningText is not null)
        {
            ProtocolWarningBanner.IsVisible = unsupportedPlayback;
            if (unsupportedPlayback)
            {
                ProtocolWarningText.Text = ep.Protocol == DvrProtocolType.HlsHttp
                    ? "⚠️ HLS / HTTP 公開直播串流不含遠端錄影檔，無法下載歷史錄影。"
                    : "⚠️ 通用 RTSP 協定未定義標準回放語法；若為海康、大華、雄邁、宇視、iCatch 或 ONVIF Profile G 設備，建議先將站點改為對應協定再備份。";
            }
        }

        var activeChannels = _vm?.GetActiveChannelsForEndpoint(ep.Id) ?? [];
        var activeSet = new HashSet<int>(activeChannels);
        int count = Math.Clamp(ep.ChannelCount, 1, 36);

        for (int ch = 0; ch < count; ch++)
        {
            bool preCheck = activeSet.Count > 0 ? activeSet.Contains(ch) : ch == 0;
            var cb = new CheckBox
            {
                Content = $"CH{ch + 1:D2}",
                IsChecked = preCheck,
                Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")),
                Margin = new Thickness(0, 2, 12, 2),
                MinWidth = 68
            };
            _channelChecks.Add((ch, cb));
            ChannelsWrapPanel.Children.Add(cb);
        }
    }

    private void OnSelectActiveChannelsClick(object? sender, RoutedEventArgs e)
    {
        var ep = GetSelectedEndpoint();
        if (ep is null || _vm is null) return;
        var active = new HashSet<int>(_vm.GetActiveChannelsForEndpoint(ep.Id));
        foreach (var (ch, box) in _channelChecks)
            box.IsChecked = active.Count > 0 ? active.Contains(ch) : ch == 0;
    }

    private void OnSelectAllChannelsClick(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _channelChecks)
            box.IsChecked = true;
    }

    private void OnClearChannelsClick(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _channelChecks)
            box.IsChecked = false;
    }

    private void OnQuickDurationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var minutes) && minutes > 0)
        {
            var start = GetStartDateTime();
            ApplyEndDateTime(start.AddMinutes(minutes));
            UpdateDurationSummary();
        }
    }

    private void OnTimeRangeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_suppressTimeEvents)
            UpdateDurationSummary();
    }

    private void OnTimeComboSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_suppressTimeEvents)
            UpdateDurationSummary();
    }

    private void OnTimeComboWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ComboBox combo || combo.ItemCount <= 0)
            return;

        int delta = e.Delta.Y > 0 ? -1 : 1;
        int next = (combo.SelectedIndex + delta + combo.ItemCount) % combo.ItemCount;
        combo.SelectedIndex = next;
        e.Handled = true;
    }

    private void UpdateDurationSummary()
    {
        if (DurationSummaryText is null) return;
        var span = GetEndDateTime() - GetStartDateTime();
        if (span.TotalSeconds <= 0)
        {
            DurationSummaryText.Text = "⚠️ 結束時間需晚於開始時間";
            DurationSummaryText.Foreground = BrushError;
            return;
        }

        DurationSummaryText.Foreground = BrushDone;
        if (span.TotalHours >= 1)
            DurationSummaryText.Text = $"時長：{(int)span.TotalHours} 小時 {span.Minutes:D2} 分 {span.Seconds:D2} 秒";
        else
            DurationSummaryText.Text = $"時長：{span.Minutes} 分 {span.Seconds:D2} 秒";
    }

    private async void OnBrowseFolderClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "選擇遠端錄影 MP4 備份儲存資料夾",
            AllowMultiple = false
        });

        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            OutputDirBox.Text = path;
    }

    private void OnOpenOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        var dir = string.IsNullOrWhiteSpace(OutputDirBox.Text)
            ? RemoteRecordingBackupService.GetDefaultBackupDirectory()
            : OutputDirBox.Text.Trim();
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusTitleText.Text = $"無法開啟資料夾：{ex.Message}";
        }
    }

    private async void OnStartBackupClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || _isRunning) return;

        var ep = GetSelectedEndpoint();
        if (ep is null)
        {
            StatusTitleText.Text = "請先選擇 DVR 站點。";
            return;
        }

        var selectedChannels = _channelChecks
            .Where(x => x.Box.IsChecked == true)
            .Select(x => x.ChannelIndex)
            .ToList();

        if (selectedChannels.Count == 0)
        {
            StatusTitleText.Text = "請至少勾選一個要備份的通道。";
            return;
        }

        var start = GetStartDateTime();
        var end = GetEndDateTime();
        if (end <= start)
        {
            StatusTitleText.Text = "結束時間必須晚於開始時間。";
            return;
        }

        var qualityTag = (QualityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var quality = string.Equals(qualityTag, "SubStream", StringComparison.OrdinalIgnoreCase)
            ? StreamQualityProfile.SubStream
            : StreamQualityProfile.MainStream;

        var outputDir = string.IsNullOrWhiteSpace(OutputDirBox.Text)
            ? RemoteRecordingBackupService.GetDefaultBackupDirectory()
            : OutputDirBox.Text.Trim();

        var request = new RemoteBackupRequest(
            Endpoint: ep,
            ChannelIndices: selectedChannels,
            StartLocal: start,
            EndLocal: end,
            Quality: quality,
            IncludeAudio: IncludeAudioCheck.IsChecked == true,
            EnableAudioNoiseReduction: _vm.EnableAudioNoiseReduction,
            OutputDirectory: outputDir);

        // Initialize per-channel status UI rows
        ChannelStatusListPanel.Children.Clear();
        _channelStatusLabels.Clear();
        foreach (var ch in selectedChannels)
        {
            var tb = new TextBlock
            {
                Text = $"CH{ch + 1:D2}  ⏳ 等待排程...",
                FontSize = 12,
                Foreground = BrushPending,
                TextWrapping = TextWrapping.Wrap
            };
            _channelStatusLabels[ch] = tb;
            ChannelStatusListPanel.Children.Add(tb);
        }

        SetRunningState(true);
        OverallProgressBar.Value = 0;
        OverallPercentText.Text = "0%";
        StatusTitleText.Text = $"正在啟動遠端備份：{ep.DisplayLabel}（共 {selectedChannels.Count} 路）...";

        _backupCts = new CancellationTokenSource();
        var service = _vm.CreateRemoteBackupService();

        try
        {
            var summary = await Task.Run(() => service.BackupAsync(
                request,
                prog => Dispatcher.UIThread.Post(() => ApplyProgressUpdate(prog)),
                _backupCts.Token));

            var totalMb = summary.TotalBytes / (1024.0 * 1024.0);
            if (summary.WasCancelled)
            {
                StatusTitleText.Text = summary.SavedFiles.Count > 0
                    ? $"⏹ 已停止備份（已保留 {summary.SavedFiles.Count} 個可播放 MP4 片段，共 {totalMb:F2} MB）"
                    : "⏹ 已取消備份。";
            }
            else
            {
                OverallProgressBar.Value = 100;
                OverallPercentText.Text = "100%";
                StatusTitleText.Text =
                    $"✅ 備份完成：成功 {summary.SucceededCount} 路（{totalMb:F2} MB）" +
                    (summary.NoDataCount > 0 ? $" · 無錄影 {summary.NoDataCount} 路" : "") +
                    (summary.FailedCount > 0 ? $" · 失敗 {summary.FailedCount} 路" : "");
            }

            _vm.ActivityStatusText = StatusTitleText.Text;
        }
        catch (Exception ex)
        {
            StatusTitleText.Text = $"❌ 備份失敗：{ex.Message}";
        }
        finally
        {
            _backupCts?.Dispose();
            _backupCts = null;
            SetRunningState(false);
        }
    }

    private void ApplyProgressUpdate(RemoteBackupOverallProgress prog)
    {
        OverallProgressBar.Value = prog.OverallPercent;
        OverallPercentText.Text = $"{prog.OverallPercent:F0}%";
        StatusTitleText.Text = prog.StatusMessage;

        var ch = prog.ChannelProgress;
        if (_channelStatusLabels.TryGetValue(ch.ChannelIndex, out var tb))
        {
            var (icon, brush) = ch.State switch
            {
                RemoteBackupChannelState.Downloading => ("⏬", BrushActive),
                RemoteBackupChannelState.Completed => ("✅", BrushDone),
                RemoteBackupChannelState.NoRecording => ("⚠️", BrushWarn),
                RemoteBackupChannelState.Cancelled => ("⏹", BrushWarn),
                RemoteBackupChannelState.Failed => ("❌", BrushError),
                _ => ("⏳", BrushPending)
            };
            tb.Foreground = brush;
            tb.Text = $"CH{ch.ChannelIndex + 1:D2}  {icon} {ch.Message}";
        }
    }

    private void OnStopBackupClick(object? sender, RoutedEventArgs e)
    {
        StopBackupButton.IsEnabled = false;
        StatusTitleText.Text = "正在安全停止並寫入 MP4 檔尾（已下載段落可正常播放）...";
        try { _backupCts?.Cancel(); } catch { }
    }

    private void SetRunningState(bool running)
    {
        _isRunning = running;
        StartBackupButton.IsEnabled = !running;
        StopBackupButton.IsEnabled = running;
        EndpointCombo.IsEnabled = !running;
        SelectActiveChannelsBtn.IsEnabled = !running;
        SelectAllChannelsBtn.IsEnabled = !running;
        ClearChannelsBtn.IsEnabled = !running;
        foreach (var (_, box) in _channelChecks)
            box.IsEnabled = !running;
        StartDatePicker.IsEnabled = !running;
        EndDatePicker.IsEnabled = !running;
        StartHourCombo.IsEnabled = !running;
        StartMinCombo.IsEnabled = !running;
        StartSecCombo.IsEnabled = !running;
        EndHourCombo.IsEnabled = !running;
        EndMinCombo.IsEnabled = !running;
        EndSecCombo.IsEnabled = !running;
        QualityCombo.IsEnabled = !running;
        IncludeAudioCheck.IsEnabled = !running;
        OutputDirBox.IsEnabled = !running;
        BrowseFolderBtn.IsEnabled = !running;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
