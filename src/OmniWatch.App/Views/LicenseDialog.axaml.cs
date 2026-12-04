using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using OmniWatch.App.ViewModels;
using OmniWatch.Protocols.Licensing;
using OmniWatch.Protocols.Tutk;

namespace OmniWatch.App.Views;

public partial class LicenseDialog : Window
{
    private readonly MainWindowViewModel _mainVm;

    public LicenseDialog(MainWindowViewModel mainVm)
    {
        InitializeComponent();
        _mainVm = mainVm;

        MachineIdBox.Text = MachineIdProvider.GetMachineId();
        ActivationCodeBox.Text = _mainVm.ConfiguredLicenseActivationCode ?? string.Empty;
        ApiUrlBox.Text = _mainVm.ConfiguredLicenseApiUrl ?? string.Empty;

        var resolvedUrl = _mainVm.CloudLicense.ResolveApiUrl();
        if (string.IsNullOrWhiteSpace(ApiUrlBox.Text) && !string.IsNullOrWhiteSpace(resolvedUrl))
        {
            ApiUrlBox.Watermark = $"已內嵌官方位址 ({resolvedUrl})，留空即使用預設";
        }

        RefreshStatusCard();
    }

    public LicenseDialog() : this(new MainWindowViewModel())
    {
    }

    private void RefreshStatusCard()
    {
        var lic = _mainVm.CloudLicense.CurrentLicense;
        if (lic is not null && !lic.IsExpired)
        {
            LicenseStatusHeadline.Text = $"✅ 雲端授權有效（編號：{lic.LicenseId}）";
            LicenseStatusHeadline.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
            PlanText.Text = string.IsNullOrWhiteSpace(lic.Customer) ? lic.Plan : $"{lic.Plan} · {lic.Customer}";
            ExpiresText.Text = $"{lic.ExpiresDisplayText}（離線寬限 {lic.OfflineGraceHours} 小時）";
            PermissionsText.Text = $"P2P：{(lic.AllowP2p ? "允許" : "停用")} · AI：{(lic.AllowAi ? "允許" : "停用")} · 通道上限：{lic.MaxChannels}";
        }
        else
        {
            LicenseStatusHeadline.Text = _mainVm.CloudLicense.LastStatusMessage;
            LicenseStatusHeadline.Foreground = new SolidColorBrush(Color.Parse("#38BDF8"));
            PlanText.Text = "非商業開源版（個人免費使用）";
            ExpiresText.Text = "-";
            PermissionsText.Text = "IP / DDNS / RTSP / AI 全功能就緒";
        }

        var keyPresent = !string.IsNullOrWhiteSpace(TutkNativeLibrary.ResolveLicenseKey());
        TutkKeyStateText.Text = keyPresent
            ? (lic is not null && lic.AllowP2p && !string.IsNullOrWhiteSpace(lic.TutkLicenseKey)
                ? "已透過雲端加密下發至記憶體（無明文 .lic 檔）"
                : "已就緒（編譯內嵌或環境變數）")
            : "尚未配置（需官方雲端授權下發或編譯內嵌）";
    }

    private async void OnVerifyClick(object? sender, RoutedEventArgs e)
    {
        VerifyBtn.IsEnabled = false;
        FeedbackText.IsVisible = true;
        FeedbackText.Foreground = new SolidColorBrush(Color.Parse("#38BDF8"));
        FeedbackText.Text = "正在以 HMAC-SHA256 簽章向官方伺服器驗證並解密授權封包...";

        try
        {
            var res = await _mainVm.SaveAndVerifyCloudLicenseAsync(ApiUrlBox.Text, ActivationCodeBox.Text);
            FeedbackText.Foreground = res.Success
                ? new SolidColorBrush(Color.Parse("#34D399"))
                : new SolidColorBrush(Color.Parse("#F87171"));
            FeedbackText.Text = $"[{res.StatusCode}] {res.Message}";
            RefreshStatusCard();
        }
        catch (Exception ex)
        {
            FeedbackText.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
            FeedbackText.Text = $"驗證過程發生錯誤：{ex.Message}";
        }
        finally
        {
            VerifyBtn.IsEnabled = true;
        }
    }

    private void OnClearCacheClick(object? sender, RoutedEventArgs e)
    {
        _mainVm.CloudLicense.RevokeLocalAuthorization();
        FeedbackText.IsVisible = true;
        FeedbackText.Foreground = new SolidColorBrush(Color.Parse("#FBBF24"));
        FeedbackText.Text = "已清除本機加密離線授權快取與記憶體中的雲端金鑰。";
        RefreshStatusCard();
    }

    private async void OnCopyMachineIdClick(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not null && !string.IsNullOrWhiteSpace(MachineIdBox.Text))
        {
            await Clipboard.SetTextAsync(MachineIdBox.Text);
            FeedbackText.IsVisible = true;
            FeedbackText.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
            FeedbackText.Text = $"📋 已複製本機機器碼：{MachineIdBox.Text}";
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
