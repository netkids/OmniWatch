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

    private sealed record ChannelRowWidgets(TextBlock StatusText, TextBlock PercentText, ProgressBar Bar);

    private readonly MainWindowViewModel? _vm;
    private readonly List<(int ChannelIndex, CheckBox Box)> _channelChecks = [];
    private readonly Dictionary<int, ChannelRowWidgets> _channelStatusRows = [];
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
            ShowSetupValidation("尚無已設定的 DVR 站點，請先從主視窗左側新增站點。");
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

        // Show native high-speed backup capability badge for supported brands
        if (HighSpeedInfoBanner is not null && HighSpeedInfoText is not null)
        {
            var hsHint = ep.Protocol switch
            {
                DvrProtocolType.Hikvision =>
                    OmniWatch.Protocols.Hikvision.HikvisionSdkNative.DetectInstalledSdk(out _)
                        ? "⚡ 高速備份就緒：將優先使用海康原生高速下載通道 (NET_DVR_GetFileByTime_V40)，5x–30x 滿速下載並零轉碼封裝 MP4。"
                        : "⚡ 將優先嘗試海康 RTSP 不限速通道 (Rate-Control: no)；安裝海康官方 HCNetSDK 後可解鎖 8000 埠 5x–30x 原生高速檔案下載。",
                DvrProtocolType.Dahua =>
                    OmniWatch.Protocols.Dahua.DahuaSdkNative.DetectInstalledSdk(out _)
                        ? "⚡ 高速備份就緒：將優先使用大華原生高速下載通道 (CLIENT_DownloadByTimeEx)，5x–30x 滿速下載並即時轉封裝 MP4。"
                        : "⚡ 將優先嘗試大華 RTSP 不限速通道 (Rate-Control: no)；安裝大華官方 NetSDK 後可解鎖 37777 埠 5x–30x 原生高速下載。",
                DvrProtocolType.ICatchHttp or DvrProtocolType.TutkP2p =>
                    "⚡ 高速備份就緒：將自動啟用 iCatch 高速模式 (complete=1) 並支援多通道單一連線並行下載。",
                DvrProtocolType.XMeye =>
                    "⚡ 高速備份就緒：將自動啟用雄邁 DVRIP 原生高速下載命令 (OPPlayBack DownloadStart，免安裝 SDK)。",
                DvrProtocolType.Onvif or DvrProtocolType.Uniview =>
                    "⚡ 高速備份就緒：將自動送出 ONVIF / RTSP 不限速標頭 (Rate-Control: no)，若設備不支援將無縫切換標準回放。",
                _ => null
            };
            HighSpeedInfoBanner.IsVisible = !string.IsNullOrWhiteSpace(hsHint);
            HighSpeedInfoText.Text = hsHint ?? string.Empty;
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

    private void ShowSetupValidation(string message)
    {
        if (SetupValidationBanner is null || SetupValidationText is null) return;
        SetupValidationText.Text = message;
        SetupValidationBanner.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void SwitchToProgressView(bool showProgress)
    {
        SetupScrollViewer.IsVisible = !showProgress;
        ProgressDashboardPanel.IsVisible = showProgress;
    }

    private void OnBackToSetupClick(object? sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        SwitchToProgressView(false);
        StartBackupButton.Content = "💾 開始備份";
    }

    private async void OnStartBackupClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || _isRunning) return;

        // If user is currently viewing a finished result screen and clicks '再次備份', go back to setup view first
        if (ProgressDashboardPanel.IsVisible && !_isRunning)
        {
            SwitchToProgressView(false);
            StartBackupButton.Content = "💾 開始備份";
            return;
        }

        ShowSetupValidation(string.Empty);

        var ep = GetSelectedEndpoint();
        if (ep is null)
        {
            ShowSetupValidation("請先選擇 DVR 站點。");
            return;
        }

        var selectedChannels = _channelChecks
            .Where(x => x.Box.IsChecked == true)
            .Select(x => x.ChannelIndex)
            .ToList();

        if (selectedChannels.Count == 0)
        {
            ShowSetupValidation("請至少勾選一個要備份的通道。");
            return;
        }

        var start = GetStartDateTime();
        var end = GetEndDateTime();
        if (end <= start)
        {
            ShowSetupValidation("結束時間必須晚於開始時間。");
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

        // Initialize per-channel visual progress cards
        ChannelStatusListPanel.Children.Clear();
        _channelStatusRows.Clear();
        foreach (var ch in selectedChannels)
        {
            var statusTb = new TextBlock
            {
                Text = $"CH{ch + 1:D2}  ⏳ 等待排程...",
                FontSize = 12,
                Foreground = BrushPending,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var pctTb = new TextBlock
            {
                Text = "0%",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushPending,
                Margin = new Thickness(8, 0, 0, 0)
            };
            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 5,
                CornerRadius = new CornerRadius(3),
                Foreground = BrushActive,
                Background = new SolidColorBrush(Color.Parse("#1E293B"))
            };

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto")
            };
            Grid.SetColumn(statusTb, 0);
            Grid.SetColumn(pctTb, 1);
            headerGrid.Children.Add(statusTb);
            headerGrid.Children.Add(pctTb);

            var card = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#111A2C")),
                BorderBrush = new SolidColorBrush(Color.Parse("#1E293B")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 5),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children = { headerGrid, bar }
                }
            };

            _channelStatusRows[ch] = new ChannelRowWidgets(statusTb, pctTb, bar);
            ChannelStatusListPanel.Children.Add(card);
        }

        // Switch immediately to the pinned full-view Progress Dashboard so the user sees progress without scrolling
        var chSummary = selectedChannels.Count <= 6
            ? string.Join(", ", selectedChannels.Select(c => $"CH{c + 1:D2}"))
            : $"CH{selectedChannels[0] + 1:D2} 等共 {selectedChannels.Count} 路";
        var qLabel = quality == StreamQualityProfile.MainStream ? "主碼流" : "子碼流";
        var rangeLabel = start.Date == end.Date
            ? $"{start:MM/dd HH:mm:ss} ~ {end:HH:mm:ss}"
            : $"{start:MM/dd HH:mm:ss} ~ {end:MM/dd HH:mm:ss}";
        RunTargetSummaryText.Text = $"📌 {ep.DisplayLabel} · {chSummary} · {rangeLabel} ({DurationSummaryText.Text}) · {qLabel}";
        BackToSetupButton.IsVisible = false;
        SwitchToProgressView(true);

        SetRunningState(true);
        MetricChannelsText.Text = $"0 / {selectedChannels.Count}";
        MetricElapsedText.Text = "00:00";
        MetricEtaText.Text = "連線中...";
        MetricSpeedText.Text = "--";
        MetricSizeText.Text = "0.0 MB";
        OverallProgressBar.IsIndeterminate = true;
        OverallProgressBar.Value = 0;
        OverallPercentText.Text = "連線中...";
        StatusTitleText.Text = $"正在啟動遠端高速備份：{ep.DisplayLabel}（共 {selectedChannels.Count} 路）...";
        Title = $"[連線中] 備份 {ep.DisplayLabel} — OmniWatch";
        _vm.UpdateRemoteBackupProgress(true, 0, true, $"💾 備份連線中 ({ep.DisplayLabel})");

        _backupCts = new CancellationTokenSource();
        var service = _vm.CreateRemoteBackupService();

        try
        {
            var summary = await Task.Run(() => service.BackupAsync(
                request,
                prog => Dispatcher.UIThread.Post(() => ApplyProgressUpdate(prog)),
                _backupCts.Token));

            OverallProgressBar.IsIndeterminate = false;
            var totalMb = summary.TotalBytes / (1024.0 * 1024.0);
            MetricSizeText.Text = $"{totalMb:F1} MB";
            MetricEtaText.Text = "00:00";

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
                MetricChannelsText.Text = $"{selectedChannels.Count} / {selectedChannels.Count}";
                StatusTitleText.Text =
                    $"✅ 備份完成：成功 {summary.SucceededCount} 路（{totalMb:F2} MB）" +
                    (summary.NoDataCount > 0 ? $" · 無錄影 {summary.NoDataCount} 路" : "") +
                    (summary.FailedCount > 0 ? $" · 失敗 {summary.FailedCount} 路" : "");
            }

            Title = "OmniWatch — 遠端錄影備份 (MP4)";
            _vm.UpdateRemoteBackupProgress(false, 100, false, string.Empty);
            _vm.ActivityStatusText = StatusTitleText.Text;
        }
        catch (Exception ex)
        {
            OverallProgressBar.IsIndeterminate = false;
            StatusTitleText.Text = $"❌ 備份失敗：{ex.Message}";
            Title = "OmniWatch — 遠端錄影備份 (MP4)";
            _vm.UpdateRemoteBackupProgress(false, 0, false, string.Empty);
        }
        finally
        {
            _backupCts?.Dispose();
            _backupCts = null;
            SetRunningState(false);
            BackToSetupButton.IsVisible = true;
            StartBackupButton.Content = "⚙ 重新備份";
        }
    }

    private void ApplyProgressUpdate(RemoteBackupOverallProgress prog)
    {
        OverallProgressBar.IsIndeterminate = prog.IsIndeterminate && prog.OverallPercent < 1.0;
        OverallProgressBar.Value = prog.OverallPercent;
        OverallPercentText.Text = prog.IsIndeterminate && prog.OverallPercent < 1.0
            ? "連線中..."
            : $"{prog.OverallPercent:F0}%";
        StatusTitleText.Text = prog.StatusMessage;

        MetricChannelsText.Text = $"{prog.CompletedChannels} / {prog.TotalChannels}";
        MetricElapsedText.Text = FormatDurationShort(prog.Elapsed);
        MetricEtaText.Text = prog.EstimatedRemaining.HasValue
            ? FormatDurationShort(prog.EstimatedRemaining.Value)
            : (prog.IsIndeterminate ? "連線中..." : "計算中...");
        MetricSpeedText.Text = prog.CurrentSpeedMultiplier >= 0.1
            ? $"{prog.CurrentSpeedMultiplier:F1}x"
            : "--";
        MetricSizeText.Text = $"{prog.TotalBytesSoFar / (1024.0 * 1024.0):F1} MB";

        var chLabel = $"CH{prog.CurrentChannelIndex + 1:D2}";
        Title = prog.IsIndeterminate && prog.OverallPercent < 1.0
            ? $"[連線中] {chLabel} — OmniWatch 遠端錄影備份"
            : $"[{prog.OverallPercent:F0}%] {chLabel} — OmniWatch 遠端錄影備份";

        var mainBarText = prog.IsIndeterminate && prog.OverallPercent < 1.0
            ? $"💾 備份連線中 ({chLabel})"
            : $"💾 備份中 {prog.OverallPercent:F0}% ({chLabel} · {prog.TotalBytesSoFar / (1024.0 * 1024.0):F1} MB)";
        _vm?.UpdateRemoteBackupProgress(true, prog.OverallPercent, prog.IsIndeterminate && prog.OverallPercent < 1.0, mainBarText);

        var ch = prog.ChannelProgress;
        if (_channelStatusRows.TryGetValue(ch.ChannelIndex, out var row))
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
            row.StatusText.Foreground = brush;
            row.StatusText.Text = $"CH{ch.ChannelIndex + 1:D2}  {icon} {ch.Message}";
            row.PercentText.Foreground = brush;
            row.Bar.Foreground = brush;

            bool chIndeterminate = ch.State == RemoteBackupChannelState.Downloading
                && ch.VideoFrames == 0
                && ch.BytesWritten == 0
                && ch.ProgressPercent < 0.5;
            row.Bar.IsIndeterminate = chIndeterminate;
            row.Bar.Value = ch.State == RemoteBackupChannelState.Failed ? 0 : ch.ProgressPercent;
            row.PercentText.Text = chIndeterminate
                ? "連線中"
                : ch.State switch
                {
                    RemoteBackupChannelState.Completed => "100%",
                    RemoteBackupChannelState.NoRecording => "無錄影",
                    RemoteBackupChannelState.Cancelled => "已停止",
                    RemoteBackupChannelState.Failed => "失敗",
                    _ => $"{ch.ProgressPercent:F0}%"
                };
        }
    }

    private static string FormatDurationShort(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        return $"{ts.Minutes:D2}:{ts.Seconds:D2}";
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
