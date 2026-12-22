using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using OmniWatch.App.ViewModels;
using OmniWatch.Core.Services;

namespace OmniWatch.App.Views;

public partial class SettingsDialog : Window
{
    private readonly MainWindowViewModel? _vm;
    private readonly List<(CheckBox Box, DetectedExternalConfig Config)> _detectedCheckBoxes = [];

    public SettingsDialog()
    {
        InitializeComponent();
    }

    public SettingsDialog(MainWindowViewModel vm) : this()
    {
        _vm = vm;
        DataContext = vm;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    private async void OnExportSitesClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "匯出 OmniWatch 站點與多點整合視牆備份",
            SuggestedFileName = $"OmniWatch-Sites-{DateTime.Now:yyyyMMdd}.json",
            DefaultExtension = "json",
            FileTypeChoices =
            [
                new FilePickerFileType("OmniWatch 站點備份檔 (*.json)") { Patterns = ["*.json"] }
            ]
        });

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _vm.ExportSitesToFile(path);
    }

    private async void OnImportFileClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "選擇多品牌站點匯入檔案 (.json / .xml / .ini / .csv)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("支援的多品牌站點檔案 (*.json;*.xml;*.ini;*.csv)") { Patterns = ["*.json", "*.xml", "*.ini", "*.csv"] },
                new FilePickerFileType("OmniWatch 備份與設定檔 (*.json)") { Patterns = ["*.json"] },
                new FilePickerFileType("環名 DVRRemoteAP / hCMS 設定檔 (*.ini;*.csv)") { Patterns = ["*.ini", "*.csv"] },
                new FilePickerFileType("iWatchDVR / SmartPSS / iVMS XML (*.xml)") { Patterns = ["*.xml"] },
                new FilePickerFileType("多品牌匯出站點清單 (*.csv)") { Patterns = ["*.csv"] }
            ]
        });

        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            _vm.ImportSitesFromFile(path);
    }

    private void OnDetectExternalConfigsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        var detected = _vm.DetectExternalDvrConfigs();
        DetectedBrandsListPanel.Children.Clear();
        _detectedCheckBoxes.Clear();

        if (detected.Count == 0)
        {
            DetectedBrandsPanel.IsVisible = false;
            return;
        }

        DetectedBrandsHeaderText.Text = $"🔍 偵測到 {detected.Count} 個監控軟體設定來源（勾選後按下方匯入）";

        foreach (var item in detected)
        {
            var cb = new CheckBox
            {
                IsChecked = true,
                Foreground = new SolidColorBrush(Color.Parse("#F1F5F9")),
                Content = $"{item.BrandDisplayName}（{item.Endpoints.Count} 台站點）"
            };
            _detectedCheckBoxes.Add((cb, item));

            var detailPanel = new StackPanel { Spacing = 2 };
            detailPanel.Children.Add(cb);
            detailPanel.Children.Add(new TextBlock
            {
                Text = $"來源：{item.SourceDescription} · {item.PreviewSummary}",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
                Margin = new Thickness(26, 0, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });

            if (item.HasEncryptedPasswords)
            {
                detailPanel.Children.Add(new TextBlock
                {
                    Text = "⚠️ 原廠密碼採加密保護，匯入後請於該站點設定補填密碼",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.Parse("#FBBF24")),
                    Margin = new Thickness(26, 0, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            var card = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#131C2E")),
                BorderBrush = new SolidColorBrush(Color.Parse("#24344D")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 6),
                Child = detailPanel
            };
            ToolTip.SetTip(card, item.SourcePathOrKey);
            DetectedBrandsListPanel.Children.Add(card);
        }

        DetectedBrandsPanel.IsVisible = true;
    }

    private void OnImportSelectedBrandsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        var selected = _detectedCheckBoxes
            .Where(x => x.Box.IsChecked == true)
            .Select(x => x.Config)
            .ToList();

        _vm.ImportDetectedExternalConfigs(selected);
        if (selected.Count > 0)
            DetectedBrandsPanel.IsVisible = false;
    }

    private void OnHideDetectedBrandsClick(object? sender, RoutedEventArgs e)
    {
        DetectedBrandsPanel.IsVisible = false;
    }

    private async void OnCheckForUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "⏳ 檢查中...";
        UpdateCheckStatusText.IsVisible = true;
        UpdateCheckStatusText.Foreground = new SolidColorBrush(Color.Parse("#38BDF8"));
        UpdateCheckStatusText.Text = "正在連線至 GitHub Releases 查詢最新版本...";

        try
        {
            var info = await _vm.CheckForUpdateAsync(silent: false);
            if (info.IsUpdateAvailable)
            {
                UpdateCheckStatusText.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
                UpdateCheckStatusText.Text = $"✨ 發現新版本 v{info.LatestVersion}！正在開啟更新視窗...";
                var dlg = new UpdateDialog(_vm, info);
                await dlg.ShowDialog(this);
            }
            else
            {
                UpdateCheckStatusText.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
                UpdateCheckStatusText.Text = $"✅ 目前已是最新版本 v{info.CurrentVersion}（最新發佈：v{info.LatestVersion}）。";
            }
        }
        catch (Exception ex)
        {
            UpdateCheckStatusText.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
            UpdateCheckStatusText.Text = $"❌ 檢查更新失敗：{ex.Message}";
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
            CheckUpdateButton.Content = "🔄 立即檢查更新";
        }
    }

    private async void OnOpenLicenseClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var dlg = new LicenseDialog(_vm);
        await dlg.ShowDialog(this);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
