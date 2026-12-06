using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OmniWatch.App.ViewModels;

namespace OmniWatch.App.Views;

public partial class SettingsDialog : Window
{
    private readonly MainWindowViewModel? _vm;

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
            Title = "選擇站點匯入檔案 (OmniWatch .json / iWatchDVR.xml)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("支援的站點檔案 (*.json;*.xml)") { Patterns = ["*.json", "*.xml"] },
                new FilePickerFileType("OmniWatch 備份與設定檔 (*.json)") { Patterns = ["*.json"] },
                new FilePickerFileType("舊版 iWatchDVR 設定檔 (*.xml)") { Patterns = ["*.xml"] }
            ]
        });

        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            _vm.ImportSitesFromFile(path);
    }

    private async void OnOpenLicenseClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var dlg = new LicenseDialog(_vm);
        await dlg.ShowDialog(this);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
