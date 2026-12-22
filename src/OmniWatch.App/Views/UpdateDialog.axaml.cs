using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OmniWatch.App.ViewModels;
using OmniWatch.Core.Services;

namespace OmniWatch.App.Views;

public partial class UpdateDialog : Window
{
    private readonly MainWindowViewModel? _vm;
    private readonly AppUpdateInfo? _updateInfo;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public UpdateDialog()
    {
        InitializeComponent();
    }

    public UpdateDialog(MainWindowViewModel vm, AppUpdateInfo info) : this()
    {
        _vm = vm;
        _updateInfo = info;

        CurrentVersionText.Text = $"v{info.CurrentVersion}";
        LatestVersionText.Text = $"v{info.LatestVersion}";
        PublishedDateText.Text = info.PublishedAt.HasValue
            ? $"發佈日期：{info.PublishedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
            : string.Empty;

        var modeDesc = info.IsPortableAsset
            ? "🎒 單檔可攜版：下載後將自動關閉程式、原地替換新檔並重新啟動"
            : "📦 正式安裝版：下載後將靜默執行升級安裝並自動重新啟動";
        var sizeDesc = info.AssetSizeBytes > 0
            ? $"（{info.AssetName} · {info.AssetSizeBytes / (1024.0 * 1024.0):F1} MB）"
            : string.Empty;
        ModeAndSizeText.Text = $"{modeDesc} {sizeDesc}";

        ReleaseTitleText.Text = string.IsNullOrWhiteSpace(info.ReleaseTitle)
            ? $"版本 v{info.LatestVersion} 更新內容"
            : info.ReleaseTitle;

        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(info.ReleaseNotes)
            ? "此版本未附帶額外更新說明，請點擊「GitHub」檢視完整發行資訊。"
            : info.ReleaseNotes.Trim();

        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            InstallNowButton.IsEnabled = false;
            InstallNowButton.Content = "無 Windows 安裝檔";
        }

        Closing += (_, _) =>
        {
            try { _downloadCts?.Cancel(); } catch { }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_isDownloading)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    private async void OnInstallNowClick(object? sender, RoutedEventArgs e)
    {
        if (_updateInfo is null || _isDownloading)
            return;

        _isDownloading = true;
        InstallNowButton.IsEnabled = false;
        SkipVersionButton.IsEnabled = false;
        LaterOrCancelButton.Content = "取消下載";
        DownloadProgressPanel.IsVisible = true;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadProgressBar.Value = 0;
        DownloadPercentText.Text = "連線中...";
        DownloadStatusText.Text = $"正在下載 {_updateInfo.AssetName}...";
        DownloadDetailText.Text = "正在連線至 GitHub Releases 下載伺服器...";

        _downloadCts = new CancellationTokenSource();
        var service = new AppUpdateService();

        try
        {
            var downloadedPath = await Task.Run(() => service.DownloadUpdateAsync(
                _updateInfo,
                prog => Dispatcher.UIThread.Post(() =>
                {
                    DownloadProgressBar.IsIndeterminate = prog.TotalBytes <= 0;
                    DownloadProgressBar.Value = prog.Percent;
                    DownloadPercentText.Text = prog.TotalBytes > 0 ? $"{prog.Percent:F0}%" : "下載中...";
                    var dlMb = prog.BytesDownloaded / (1024.0 * 1024.0);
                    var totMb = prog.TotalBytes / (1024.0 * 1024.0);
                    var mbps = prog.BytesPerSecond / (1024.0 * 1024.0);
                    var etaStr = prog.EstimatedRemaining.HasValue
                        ? $" · 預估剩餘 {FormatShort(prog.EstimatedRemaining.Value)}"
                        : "";
                    DownloadDetailText.Text = prog.TotalBytes > 0
                        ? $"{dlMb:F1} / {totMb:F1} MB · {mbps:F1} MB/s{etaStr}"
                        : $"{dlMb:F1} MB · {mbps:F1} MB/s";
                }),
                _downloadCts.Token));

            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 100;
            DownloadPercentText.Text = "100%";
            DownloadStatusText.Text = "✅ 下載與檔案完整性驗證完成，正在啟動升級...";
            DownloadDetailText.Text = "OmniWatch 將自動關閉並在升級完成後重新啟動。";

            if (!AppUpdateService.LaunchUpdateAndPrepareShutdown(
                downloadedPath, _updateInfo.IsPortableAsset, out var launchErr))
            {
                DownloadStatusText.Text = $"❌ {launchErr}";
                DownloadDetailText.Text = "您可以點擊左下角「🌐 GitHub」手動下載安裝。";
                ResetButtonsAfterError();
                return;
            }

            // Persist current layout/config cleanly before shutting down for upgrade
            _vm?.SaveConfigNow();
            await Task.Delay(350);

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown(0);
            }
            else
            {
                Close();
            }
        }
        catch (OperationCanceledException)
        {
            DownloadProgressBar.IsIndeterminate = false;
            DownloadStatusText.Text = "⏹ 已取消下載更新。";
            DownloadDetailText.Text = "您隨時可從「設定 → 立即檢查更新」再次升級。";
            ResetButtonsAfterError();
        }
        catch (Exception ex)
        {
            DownloadProgressBar.IsIndeterminate = false;
            DownloadStatusText.Text = $"❌ 下載失敗：{ex.Message}";
            DownloadDetailText.Text = "請檢查網路連線，或點擊左下角「🌐 GitHub」手動下載。";
            ResetButtonsAfterError();
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private void ResetButtonsAfterError()
    {
        _isDownloading = false;
        InstallNowButton.IsEnabled = !string.IsNullOrWhiteSpace(_updateInfo?.DownloadUrl);
        SkipVersionButton.IsEnabled = true;
        LaterOrCancelButton.Content = "關閉";
    }

    private void OnSkipVersionClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && _updateInfo is not null)
        {
            _vm.SkipUpdateVersion(_updateInfo.LatestVersion);
        }
        Close();
    }

    private void OnOpenGitHubClick(object? sender, RoutedEventArgs e)
    {
        var url = _updateInfo?.HtmlUrl;
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OnLaterOrCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            try { _downloadCts?.Cancel(); } catch { }
            return;
        }
        Close();
    }

    private static string FormatShort(TimeSpan ts) =>
        ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
}
