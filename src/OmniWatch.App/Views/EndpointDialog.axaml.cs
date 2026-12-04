using Avalonia.Controls;
using Avalonia.Interactivity;
using OmniWatch.Core.Models;

namespace OmniWatch.App.Views;

public partial class EndpointDialog : Window
{
    private readonly DvrEndpoint _target;

    public DvrEndpoint? Result { get; private set; }

    public EndpointDialog() : this(new DvrEndpoint()) { }

    public EndpointDialog(DvrEndpoint endpoint)
    {
        InitializeComponent();
        _target = endpoint;

        NameBox.Text = endpoint.Alias ?? endpoint.Name;
        ProtocolBox.SelectedIndex = endpoint.Protocol switch
        {
            DvrProtocolType.Rtsp => 1,
            DvrProtocolType.TutkP2p => 2,
            _ => endpoint.IsLikelyTutkP2pSerial ? 2 : 0
        };
        HostBox.Text = endpoint.Host;
        PortBox.Text = endpoint.Port > 0 ? endpoint.Port.ToString() : "80";
        UserBox.Text = string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username;
        PassBox.Text = endpoint.Password;
        ChannelCountBox.Value = Math.Clamp(endpoint.ChannelCount, 1, 36);
        UseTlsCheck.IsChecked = endpoint.UseTls;
        AllowDragCheck.IsChecked = endpoint.AllowDragReorder;
        RtspMainBox.Text = endpoint.RtspMainUrlTemplate;
        RtspSubBox.Text = endpoint.RtspSubUrlTemplate;
        UpdateHostWatermark();
    }

    private void OnProtocolSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateHostWatermark();
    }

    private void UpdateHostWatermark()
    {
        if (HostBox is null) return;
        HostBox.Watermark = ProtocolBox.SelectedIndex == 2
            ? "輸入 20 碼 TUTK UID（例如 ABCDEFGH123456789012）"
            : "192.168.1.100 或 DDNS";
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var host = HostBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(host))
        {
            ErrorText.Text = "請輸入主機位址或 IP。";
            ErrorText.IsVisible = true;
            return;
        }

        if (!int.TryParse(PortBox.Text?.Trim(), out var port) || port is < 1 or > 65535)
        {
            ErrorText.Text = "連接埠必須為 1 ～ 65535 的有效整數。";
            ErrorText.IsVisible = true;
            return;
        }

        var name = NameBox.Text?.Trim();
        _target.Name = string.IsNullOrWhiteSpace(name) ? host : name;
        _target.Alias = string.IsNullOrWhiteSpace(name) ? null : name;
        _target.Protocol = ProtocolBox.SelectedIndex switch
        {
            1 => DvrProtocolType.Rtsp,
            2 => DvrProtocolType.TutkP2p,
            _ => DvrProtocolType.ICatchHttp
        };
        _target.Host = host;
        _target.Port = port;
        _target.Username = UserBox.Text?.Trim() ?? "admin";
        _target.Password = PassBox.Text ?? string.Empty;
        _target.ChannelCount = (int)(ChannelCountBox.Value ?? 16);
        _target.UseTls = UseTlsCheck.IsChecked == true;
        _target.AllowDragReorder = AllowDragCheck.IsChecked == true;
        _target.RtspMainUrlTemplate = string.IsNullOrWhiteSpace(RtspMainBox.Text) ? null : RtspMainBox.Text.Trim();
        _target.RtspSubUrlTemplate = string.IsNullOrWhiteSpace(RtspSubBox.Text) ? null : RtspSubBox.Text.Trim();

        Result = _target;
        Close();
    }
}
