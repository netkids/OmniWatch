using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using OmniWatch.Core.Models;
using OmniWatch.Protocols.Dahua;
using OmniWatch.Protocols.Discovery;
using OmniWatch.Protocols.Hikvision;
using OmniWatch.Protocols.Tutk;

namespace OmniWatch.App.Views;

public partial class EndpointDialog : Window
{
    private static readonly IBrush SdkWarnBg = new SolidColorBrush(Color.Parse("#261A0A"));
    private static readonly IBrush SdkWarnBorder = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush SdkWarnTitle = new SolidColorBrush(Color.Parse("#FBBF24"));
    private static readonly IBrush SdkWarnDetail = new SolidColorBrush(Color.Parse("#FDE68A"));
    private static readonly IBrush SdkOkBg = new SolidColorBrush(Color.Parse("#0D241C"));
    private static readonly IBrush SdkOkBorder = new SolidColorBrush(Color.Parse("#10B981"));
    private static readonly IBrush SdkOkTitle = new SolidColorBrush(Color.Parse("#34D399"));

    private readonly DvrEndpoint _target;
    private readonly bool _isNewEndpoint;
    private bool _suppressProtocolPortAutoFill = true;
    private string? _discoveredOnvifServiceUrl;
    private List<DiscoveredLanDevice> _discoveredDevices = [];

    public DvrEndpoint? Result { get; private set; }

    public EndpointDialog() : this(new DvrEndpoint()) { }

    public EndpointDialog(DvrEndpoint endpoint)
    {
        InitializeComponent();
        _target = endpoint;
        _isNewEndpoint = string.IsNullOrWhiteSpace(endpoint.Host);
        _discoveredOnvifServiceUrl = endpoint.OnvifServiceUrl;

        foreach (var tpl in ProtocolPresets.BrandTemplates)
        {
            BrandTemplateBox.Items.Add(new ComboBoxItem
            {
                Tag = tpl,
                Content = $"{tpl.BrandName} — {tpl.Notes}"
            });
        }

        NameBox.Text = endpoint.Alias ?? endpoint.Name;
        var initialProto = endpoint.Protocol == DvrProtocolType.ICatchHttp && endpoint.IsLikelyTutkP2pSerial
            ? DvrProtocolType.TutkP2p
            : endpoint.Protocol;
        SelectProtocol(initialProto);

        HostBox.Text = endpoint.Host;
        PortBox.Text = endpoint.Port > 0
            ? endpoint.Port.ToString()
            : ProtocolPresets.GetDefaultPort(initialProto).ToString();
        RtspPortBox.Text = endpoint.RtspPort?.ToString() ?? string.Empty;
        UserBox.Text = string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username;
        PassBox.Text = endpoint.Password;
        ChannelCountBox.Value = Math.Clamp(endpoint.ChannelCount, 1, 36);
        UseTlsCheck.IsChecked = endpoint.UseTls;
        AllowDragCheck.IsChecked = endpoint.AllowDragReorder;
        RtspMainBox.Text = endpoint.RtspMainUrlTemplate;
        RtspSubBox.Text = endpoint.RtspSubUrlTemplate;
        EzvizTokenBox.Text = endpoint.EzvizAccessToken;
        EzvizServerBox.Text = endpoint.EzvizServerAddress;
        EzvizAppIdBox.Text = endpoint.EzvizAppId;
        UseOmniTunnelCheck.IsChecked = endpoint.UsesOmniTunnel;
        OmniRelayUrlBox.Text = endpoint.OmniRelayUrl;
        OmniRelaySiteBox.Text = endpoint.OmniRelaySiteCode;
        OmniRelaySecretBox.Text = endpoint.OmniRelaySecret;
        OmniRelayDirectOnlyCheck.IsChecked = endpoint.UsesOmniTunnel ? endpoint.OmniRelayDirectOnly : true;
        OmniTunnelPanel.IsVisible = endpoint.UsesOmniTunnel;

        UpdateProtocolHints(autoFillPort: false);
        _suppressProtocolPortAutoFill = false;
    }

    private void SelectProtocol(DvrProtocolType protocol)
    {
        var tag = protocol.ToString();
        for (var i = 0; i < ProtocolBox.Items.Count; i++)
        {
            if (ProtocolBox.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                ProtocolBox.SelectedIndex = i;
                return;
            }
        }
        ProtocolBox.SelectedIndex = 0;
    }

    private DvrProtocolType GetSelectedProtocol()
    {
        var tag = (ProtocolBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return Enum.TryParse<DvrProtocolType>(tag, out var parsed)
            ? parsed
            : DvrProtocolType.ICatchHttp;
    }

    private void OnProtocolSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateProtocolHints(autoFillPort: !_suppressProtocolPortAutoFill);
    }

    private void OnUseOmniTunnelChanged(object? sender, RoutedEventArgs e)
    {
        if (OmniTunnelPanel is not null)
            OmniTunnelPanel.IsVisible = UseOmniTunnelCheck.IsChecked == true;
    }

    private void UpdateProtocolHints(bool autoFillPort)
    {
        if (HostBox is null || ProtocolHintText is null) return;

        var proto = GetSelectedProtocol();
        if (autoFillPort && (_isNewEndpoint || PortBox.Text is "80" or "554" or "8000" or "37777" or "34567" or ""))
        {
            PortBox.Text = ProtocolPresets.GetDefaultPort(proto).ToString();
        }

        // Tailor port boxes, labels, tooltips, TLS checkbox, and RTSP template visibility per protocol
        bool showMainPort = proto != DvrProtocolType.HlsHttp;
        bool showSecondRtspPort = proto is DvrProtocolType.Onvif or DvrProtocolType.Hikvision or DvrProtocolType.Dahua or DvrProtocolType.XMeye;
        bool showTls = proto is DvrProtocolType.ICatchHttp or DvrProtocolType.Onvif or DvrProtocolType.Hikvision or DvrProtocolType.Dahua;
        bool showRtspTemplates = proto is DvrProtocolType.Rtsp or DvrProtocolType.Onvif or DvrProtocolType.Hikvision or DvrProtocolType.Dahua or DvrProtocolType.XMeye or DvrProtocolType.Uniview;

        if (PortFieldPanel is not null) PortFieldPanel.IsVisible = showMainPort;
        if (RtspPortFieldPanel is not null) RtspPortFieldPanel.IsVisible = showSecondRtspPort;
        if (UseTlsCheck is not null) UseTlsCheck.IsVisible = showTls;
        if (BrandTemplateLabel is not null) BrandTemplateLabel.IsVisible = showRtspTemplates;
        if (BrandTemplateBox is not null) BrandTemplateBox.IsVisible = showRtspTemplates;
        if (RtspTemplateLabel is not null) RtspTemplateLabel.IsVisible = showRtspTemplates;
        if (RtspTemplatePanel is not null) RtspTemplatePanel.IsVisible = showRtspTemplates;

        if (HostRowLabel is not null)
        {
            HostRowLabel.Text = proto switch
            {
                DvrProtocolType.TutkP2p => "裝置 UID",
                DvrProtocolType.HlsHttp => "串流網址",
                _ => "主機 / IP"
            };
        }

        if (HostFieldHeader is not null)
        {
            HostFieldHeader.Text = proto switch
            {
                DvrProtocolType.TutkP2p => "20 碼 TUTK UID",
                DvrProtocolType.HlsHttp => "完整 HLS (.m3u8) / HTTP-FLV 網址",
                DvrProtocolType.Hikvision => "IP / DDNS 或 9 碼設備序列號",
                _ => "主機位址 / IP / DDNS"
            };
        }

        if (PortFieldHeader is not null && PortBox is not null)
        {
            var (portTitle, portHint, portTip) = proto switch
            {
                DvrProtocolType.ICatchHttp => ("HTTP 埠", "80", "iCatch / 小可取 HTTP 連線埠（預設 80 或自訂 85~89）"),
                DvrProtocolType.Onvif => ("ONVIF 埠", "80", "ONVIF SOAP 管理埠（預設 80 或 8000 / 8899）"),
                DvrProtocolType.Hikvision => ("海康 SDK 埠", "8000", "海康原生服務埠（預設 8000，已裝 HCNetSDK 優先直連）"),
                DvrProtocolType.Dahua => ("大華 SDK 埠", "37777", "大華原生 TCP 服務埠（預設 37777，已裝 NetSDK 優先直連）"),
                DvrProtocolType.XMeye => ("DVRIP 埠", "34567", "雄邁純 C# 免 DLL 媒體埠（預設 34567）"),
                DvrProtocolType.Uniview => ("RTSP 埠", "554", "宇視 UNV RTSP 串流埠（預設 554）"),
                DvrProtocolType.Rtsp => ("RTSP 埠", "554", "標準 RTSP 串流埠（預設 554）"),
                DvrProtocolType.TutkP2p => ("DVR 內部埠", "80", "DVR 設備內部 HTTP 埠（通常固定為 80）"),
                _ => ("連接埠", "80", "主要連線埠")
            };
            PortFieldHeader.Text = portTitle;
            PortBox.Watermark = portHint;
            ToolTip.SetTip(PortBox, portTip);
        }

        if (RtspPortFieldHeader is not null && RtspPortBox is not null)
        {
            RtspPortFieldHeader.Text = proto == DvrProtocolType.Onvif ? "RTSP 埠 (選填)" : "RTSP 備援埠 (選)";
            RtspPortBox.Watermark = proto == DvrProtocolType.Onvif ? "自動探索" : "留空或 554";
            ToolTip.SetTip(RtspPortBox, proto switch
            {
                DvrProtocolType.Onvif => "選填：留空由 ONVIF 自動探索；若現場轉發非標準 RTSP 埠再填寫",
                DvrProtocolType.Hikvision => "選填：走 8000 埠 SDK 時可留空；若未裝 SDK 改走 RTSP 請填 554 或自訂埠",
                DvrProtocolType.Dahua => "選填：走 37777 埠 SDK 時可留空；若未裝 SDK 改走 RTSP 請填 554 或自訂埠",
                DvrProtocolType.XMeye => "選填：走純 C# 34567 埠時可留空；若優先走 RTSP 554 再填寫",
                _ => "選填：獨立 RTSP 媒體埠"
            });
        }

        HostBox.Watermark = proto switch
        {
            DvrProtocolType.TutkP2p => "輸入 20 碼 TUTK UID（例如 ABCDEFGH123456789012）",
            DvrProtocolType.Hikvision => "192.168.1.100、DDNS，或 9 碼海康設備序列號（需填下方 AccessToken）",
            DvrProtocolType.HlsHttp => "輸入完整串流網址（例如 https://.../live.m3u8 或 http://.../live.flv）",
            _ => "192.168.1.100 或 DDNS 網域"
        };

        if (EzvizPanel is not null)
            EzvizPanel.IsVisible = proto == DvrProtocolType.Hikvision;

        UpdateSdkStatusBanner(proto);

        ProtocolHintText.Text = proto switch
        {
            DvrProtocolType.ICatchHttp => "iCatch / iWatchDVR 原生 HTTP 協定（預設埠 80，完整支援即時與遠端錄影回放）。",
            DvrProtocolType.Onvif => "ONVIF Profile S/G 自動透過 SOAP 探索主／子碼流並支援遠端回放（晶睿/昇銳/馥鴻/廣佑/環名等，預設埠 80，可點右上掃描區網）。",
            DvrProtocolType.Hikvision => "海康威視：填 8000 埠直連 HCNetSDK（免費官方 x64 DLL 放 hikvision\\）；亦可填 9 碼設備序列號＋下方螢石/Hik-Connect AccessToken 走雲端 P2P，或走標準 RTSP，皆支援回放。",
            DvrProtocolType.Dahua => "大華／IMOU：填 37777 埠（或 RTSP 不通時）自動走免費官方 NetSDK（x64 DLL 放 dahua\\）；有開 RTSP 埠則走標準 RTSP，兩者皆支援回放。",
            DvrProtocolType.XMeye => "雄邁／iCSee：100% 純 C# 免任何 SDK DLL！僅填 34567 埠（或 RTSP 不通時）直接走 TCP 34567 DVRIP 即時串流＋遠端回放。",
            DvrProtocolType.Uniview => "宇視 UNV：即時對應 /unicast/c{ch}/s0|s1/live，遠端回放自動使用官方 /c{ch}/b{start}/e{end}/replay/。",
            DvrProtocolType.Rtsp => "通用 RTSP (TCP) 串流；可由上方「品牌範本」一鍵帶入，或自訂 {user}/{pass}/{host}/{port}/{ch} 模板。",
            DvrProtocolType.HlsHttp => "直接播放 HLS (.m3u8) 或 HTTP-FLV 網路公開串流（支援交通路況監視器、雲端轉發串流，留空帳密即可）。",
            DvrProtocolType.TutkP2p => "透過官方 TUTK Kalay P2P Tunnel 穿透 20 碼 UID（需搭配官方 SDK DLL 與雲端授權）。",
            _ => string.Empty
        };
    }

    private void UpdateSdkStatusBanner(DvrProtocolType proto)
    {
        if (SdkStatusBanner is null || SdkStatusTitleText is null || SdkStatusDetailText is null || SdkActionButtonsPanel is null)
            return;

        void ApplyState(bool installed, string title, string? detail, string? tooltip)
        {
            SdkStatusBanner.IsVisible = true;
            SdkStatusBanner.Background = installed ? SdkOkBg : SdkWarnBg;
            SdkStatusBanner.BorderBrush = installed ? SdkOkBorder : SdkWarnBorder;
            SdkStatusTitleText.Foreground = installed ? SdkOkTitle : SdkWarnTitle;
            SdkStatusTitleText.Text = title;
            SdkStatusDetailText.Foreground = SdkWarnDetail;
            SdkStatusDetailText.Text = detail ?? string.Empty;
            SdkStatusDetailText.IsVisible = !string.IsNullOrWhiteSpace(detail);
            SdkActionButtonsPanel.IsVisible = !installed;
            ToolTip.SetTip(SdkStatusBanner, tooltip);
        }

        switch (proto)
        {
            case DvrProtocolType.Hikvision:
                if (HikvisionSdkNative.DetectInstalledSdk(out var hikDir))
                {
                    ApplyState(
                        installed: true,
                        title: "✓ 已偵測到海康官方 HCNetSDK（支援 8000 埠直連與 9 碼序列號雲端 P2P）",
                        detail: null,
                        tooltip: $"SDK 路徑：{hikDir}");
                }
                else
                {
                    var recDir = HikvisionSdkNative.GetRecommendedInstallDirectory();
                    ApplyState(
                        installed: false,
                        title: "⚠️ 尚未安裝海康官方免費 HCNetSDK (HCNetSDK.dll)",
                        detail: $"若要單埠直連 8000 埠或使用 9 碼序列號，請下載海康 Windows x64 設備網路 SDK 放入「{recDir}」（未安裝時亦可填寫 RTSP 埠改走 554 串流）。",
                        tooltip: null);
                }
                break;

            case DvrProtocolType.Dahua:
                if (DahuaSdkNative.DetectInstalledSdk(out var dhDir))
                {
                    ApplyState(
                        installed: true,
                        title: "✓ 已偵測到大華官方 NetSDK（支援 37777 埠原生直連與回放）",
                        detail: null,
                        tooltip: $"SDK 路徑：{dhDir}");
                }
                else
                {
                    var recDir = DahuaSdkNative.GetRecommendedInstallDirectory();
                    ApplyState(
                        installed: false,
                        title: "⚠️ 尚未安裝大華官方免費 NetSDK (dhnetsdk.dll)",
                        detail: $"若要單埠直連 37777 埠，請下載大華 Windows x64 NetSDK 放入「{recDir}」（未安裝時亦可填寫 RTSP 埠改走 554 串流）。",
                        tooltip: null);
                }
                break;

            case DvrProtocolType.TutkP2p:
                if (TutkNativeLibrary.DetectInstalledSdk(out var tutkDir))
                {
                    if (string.IsNullOrWhiteSpace(TutkNativeLibrary.ResolveLicenseKey()))
                    {
                        ApplyState(
                            installed: false,
                            title: "⚠️ 已找到 TUTK SDK 動態庫，但尚未偵測到授權金鑰",
                            detail: "請確認已登入雲端授權，或將官方 tutk.lic 放入 SDK 目錄後點「重新偵測」。",
                            tooltip: $"SDK 路徑：{tutkDir}");
                    }
                    else
                    {
                        ApplyState(
                            installed: true,
                            title: "✓ 已偵測到官方 TUTK Kalay P2P SDK 與授權金鑰",
                            detail: null,
                            tooltip: $"SDK 路徑：{tutkDir}");
                    }
                }
                else
                {
                    var recDir = TutkNativeLibrary.GetRecommendedInstallDirectory();
                    ApplyState(
                        installed: false,
                        title: "⚠️ 尚未安裝官方 TUTK Kalay P2P SDK (P2PTunnelAPIs.dll)",
                        detail: $"TUTK 20 碼 UID 必須放置官方授權 x64 SDK 至「{recDir}」；若無 TUTK 授權建議改用下方「OmniTunnel 自建雲端信令 P2P」。",
                        tooltip: null);
                }
                break;

            default:
                SdkStatusBanner.IsVisible = false;
                break;
        }
    }

    private void OnOpenSdkFolderClick(object? sender, RoutedEventArgs e)
    {
        var proto = GetSelectedProtocol();
        var dir = proto switch
        {
            DvrProtocolType.Hikvision => HikvisionSdkNative.GetRecommendedInstallDirectory(),
            DvrProtocolType.Dahua => DahuaSdkNative.GetRecommendedInstallDirectory(),
            DvrProtocolType.TutkP2p => TutkNativeLibrary.GetRecommendedInstallDirectory(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(dir))
            return;

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch
        {
            ErrorText.Text = $"無法開啟資料夾：{dir}";
            ErrorText.IsVisible = true;
        }
    }

    private void OnRecheckSdkClick(object? sender, RoutedEventArgs e)
    {
        UpdateSdkStatusBanner(GetSelectedProtocol());
    }

    private void OnBrandTemplateSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (BrandTemplateBox.SelectedItem is not ComboBoxItem { Tag: RtspBrandTemplate tpl })
            return;

        RtspMainBox.Text = tpl.MainTemplate;
        RtspSubBox.Text = tpl.SubTemplate;

        var currentProto = GetSelectedProtocol();
        if (currentProto is DvrProtocolType.ICatchHttp or DvrProtocolType.TutkP2p or DvrProtocolType.HlsHttp)
        {
            SelectProtocol(DvrProtocolType.Rtsp);
        }

        if (string.IsNullOrWhiteSpace(PortBox.Text) || PortBox.Text == "80")
            PortBox.Text = tpl.DefaultPort.ToString();
    }

    private async void OnScanOnvifClick(object? sender, RoutedEventArgs e)
    {
        ScanOnvifButton.IsEnabled = false;
        DiscoveryPanel.IsVisible = true;
        DiscoveredDevicesBox.IsVisible = false;
        DiscoveredDevicesBox.Items.Clear();
        DiscoveryStatusText.Text = "正在同步掃描區網設備（ONVIF / 海康 SADP / 大華 DHIP / 雄邁 34569 / UPnP，約 2 秒）...";

        try
        {
            _discoveredDevices = await LanDeviceScannerService.ScanAllAsync(timeoutMs: 2400);
            if (_discoveredDevices.Count == 0)
            {
                DiscoveryStatusText.Text = "未在區網偵測到支援探索協定的監控設備（請確認與本機位於同網段，或手動輸入 IP）。";
                return;
            }

            DiscoveryStatusText.Text = $"✅ 已偵測到 {_discoveredDevices.Count} 台區網監控設備，點選下方即可自動辨識協定與帶入設定：";
            foreach (var dev in _discoveredDevices)
            {
                DiscoveredDevicesBox.Items.Add(new ComboBoxItem
                {
                    Tag = dev,
                    Content = dev.DisplaySummary
                });
            }
            DiscoveredDevicesBox.IsVisible = true;
            DiscoveredDevicesBox.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            DiscoveryStatusText.Text = $"區網掃描發生錯誤：{ex.Message}";
        }
        finally
        {
            ScanOnvifButton.IsEnabled = true;
        }
    }

    private void OnDiscoveredDeviceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (DiscoveredDevicesBox.SelectedItem is not ComboBoxItem { Tag: DiscoveredLanDevice dev })
            return;

        _suppressProtocolPortAutoFill = true;
        SelectProtocol(dev.Protocol);
        _suppressProtocolPortAutoFill = false;

        if (string.IsNullOrWhiteSpace(NameBox.Text) || _isNewEndpoint)
            NameBox.Text = dev.Name;
        HostBox.Text = dev.Host;
        PortBox.Text = dev.Port.ToString();
        RtspPortBox.Text = dev.RtspPort?.ToString() ?? string.Empty;
        _discoveredOnvifServiceUrl = dev.OnvifServiceUrl;
        if (dev.SuggestedChannels is >= 1 and <= 36)
            ChannelCountBox.Value = dev.SuggestedChannels.Value;
        else if (dev.Protocol == DvrProtocolType.Onvif)
            ChannelCountBox.Value = 1;

        UpdateProtocolHints(autoFillPort: false);
    }

    private void OnHideDiscoveryClick(object? sender, RoutedEventArgs e)
    {
        DiscoveryPanel.IsVisible = false;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var proto = GetSelectedProtocol();
        var host = HostBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(host))
        {
            ErrorText.Text = proto == DvrProtocolType.HlsHttp
                ? "請輸入有效的串流網址（http:// 或 https://）。"
                : "請輸入主機位址或 IP。";
            ErrorText.IsVisible = true;
            return;
        }

        int port = ProtocolPresets.GetDefaultPort(proto);
        if (proto == DvrProtocolType.HlsHttp)
        {
            if (Uri.TryCreate(host, UriKind.Absolute, out var hlsUri) && hlsUri.Port > 0)
                port = hlsUri.Port;
        }
        else
        {
            if (!int.TryParse(PortBox.Text?.Trim(), out port) || port is < 1 or > 65535)
            {
                ErrorText.Text = "連接埠必須為 1 ～ 65535 的有效整數。";
                ErrorText.IsVisible = true;
                return;
            }
        }

        bool usesSecondRtspPort = proto is DvrProtocolType.Onvif or DvrProtocolType.Hikvision or DvrProtocolType.Dahua or DvrProtocolType.XMeye;
        int? rtspPort = null;
        if (usesSecondRtspPort && !string.IsNullOrWhiteSpace(RtspPortBox.Text))
        {
            if (!int.TryParse(RtspPortBox.Text.Trim(), out var parsedRtsp) || parsedRtsp is < 1 or > 65535)
            {
                ErrorText.Text = "RTSP 媒體埠必須為 1 ～ 65535 的有效整數（或留空）。";
                ErrorText.IsVisible = true;
                return;
            }
            rtspPort = parsedRtsp;
        }

        var name = NameBox.Text?.Trim();
        _target.Name = string.IsNullOrWhiteSpace(name) ? host : name;
        _target.Alias = string.IsNullOrWhiteSpace(name) ? null : name;
        _target.Protocol = proto;
        _target.Host = host;
        _target.Port = port;
        _target.RtspPort = rtspPort;
        _target.OnvifServiceUrl = proto == DvrProtocolType.Onvif ? _discoveredOnvifServiceUrl : null;
        _target.Username = UserBox.Text?.Trim() ?? string.Empty;
        _target.Password = PassBox.Text ?? string.Empty;
        _target.ChannelCount = (int)(ChannelCountBox.Value ?? 16);
        _target.UseTls = UseTlsCheck.IsChecked == true;
        _target.AllowDragReorder = AllowDragCheck.IsChecked == true;
        _target.RtspMainUrlTemplate = string.IsNullOrWhiteSpace(RtspMainBox.Text) ? null : RtspMainBox.Text.Trim();
        _target.RtspSubUrlTemplate = string.IsNullOrWhiteSpace(RtspSubBox.Text) ? null : RtspSubBox.Text.Trim();
        _target.EzvizAccessToken = proto == DvrProtocolType.Hikvision && !string.IsNullOrWhiteSpace(EzvizTokenBox.Text)
            ? EzvizTokenBox.Text.Trim()
            : null;
        _target.EzvizServerAddress = proto == DvrProtocolType.Hikvision && !string.IsNullOrWhiteSpace(EzvizServerBox.Text)
            ? EzvizServerBox.Text.Trim()
            : null;
        _target.EzvizAppId = proto == DvrProtocolType.Hikvision && !string.IsNullOrWhiteSpace(EzvizAppIdBox.Text)
            ? EzvizAppIdBox.Text.Trim()
            : null;

        if (UseOmniTunnelCheck.IsChecked == true)
        {
            var rUrl = OmniRelayUrlBox.Text?.Trim();
            var rSite = OmniRelaySiteBox.Text?.Trim().ToUpperInvariant();
            var rSec = OmniRelaySecretBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(rUrl) || string.IsNullOrWhiteSpace(rSite) || string.IsNullOrWhiteSpace(rSec))
            {
                ErrorText.Text = "啟用 OmniTunnel P2P 時，請完整填寫信令網址、案場碼與案場金鑰。";
                ErrorText.IsVisible = true;
                return;
            }
            _target.OmniRelayUrl = rUrl;
            _target.OmniRelaySiteCode = rSite;
            _target.OmniRelaySecret = rSec;
            _target.OmniRelayDirectOnly = OmniRelayDirectOnlyCheck.IsChecked == true;
        }
        else
        {
            _target.OmniRelayUrl = null;
            _target.OmniRelaySiteCode = null;
            _target.OmniRelaySecret = null;
            _target.OmniRelayDirectOnly = true;
        }

        Result = _target;
        Close();
    }
}
