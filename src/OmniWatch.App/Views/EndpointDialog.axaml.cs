using Avalonia.Controls;
using Avalonia.Interactivity;
using OmniWatch.Core.Models;
using OmniWatch.Protocols.Discovery;

namespace OmniWatch.App.Views;

public partial class EndpointDialog : Window
{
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
        if (autoFillPort && (_isNewEndpoint || PortBox.Text is "80" or "554" or "8000" or "37777" or ""))
        {
            PortBox.Text = ProtocolPresets.GetDefaultPort(proto).ToString();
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
        if (proto != DvrProtocolType.HlsHttp || !string.IsNullOrWhiteSpace(PortBox.Text))
        {
            if (!int.TryParse(PortBox.Text?.Trim(), out port) || port is < 1 or > 65535)
            {
                ErrorText.Text = "連接埠必須為 1 ～ 65535 的有效整數。";
                ErrorText.IsVisible = true;
                return;
            }
        }

        int? rtspPort = null;
        if (!string.IsNullOrWhiteSpace(RtspPortBox.Text))
        {
            if (!int.TryParse(RtspPortBox.Text.Trim(), out var parsedRtsp) || parsedRtsp is < 1 or > 65535)
            {
                ErrorText.Text = "RTSP 媒體埠必須為 1 ～ 65535 的有效整數（或留空使用預設 554）。";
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
