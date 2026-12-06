using System.Text.RegularExpressions;

namespace OmniWatch.Core.Models;

public enum DvrProtocolType
{
    ICatchHttp = 0,
    Rtsp = 1,
    TutkP2p = 2,
    Onvif = 3,
    Hikvision = 4,
    Dahua = 5,
    XMeye = 6,
    Uniview = 7,
    HlsHttp = 8
}

public enum StreamQualityProfile
{
    SubStream = 0,
    MainStream = 1
}

public sealed partial class DvrEndpoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 80;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = string.Empty;
    public DvrProtocolType Protocol { get; set; } = DvrProtocolType.ICatchHttp;
    public int ChannelCount { get; set; } = 16;
    public bool UseTls { get; set; }
    public bool AllowDragReorder { get; set; } = true;

    /// <summary>
    /// Remembers the last grid split mode chosen by the user while viewing this endpoint.
    /// </summary>
    public GridLayoutMode? LastSelectedGridMode { get; set; }

    /// <summary>
    /// Optional custom channel-to-slot order explicitly saved by the user for this endpoint.
    /// When null or empty, slots default to sequential CH1..CHn.
    /// </summary>
    public List<LayoutSlotAssignment>? SavedSlots { get; set; }

    public string? Alias { get; set; }
    public string? Mac { get; set; }

    public string? RtspMainUrlTemplate { get; set; }
    public string? RtspSubUrlTemplate { get; set; }

    /// <summary>
    /// Optional separate RTSP media port (defaults to 554 when Port is used for HTTP/ONVIF management such as 80/8000).
    /// </summary>
    public int? RtspPort { get; set; }

    /// <summary>
    /// Optional discovered ONVIF device service XAddr URL (e.g. http://192.168.1.50:80/onvif/device_service).
    /// </summary>
    public string? OnvifServiceUrl { get; set; }

    /// <summary>
    /// Optional Hikvision EZVIZ / Hik-Connect OpenAPI cloud server (default: open.ys7.com).
    /// </summary>
    public string? EzvizServerAddress { get; set; }

    /// <summary>
    /// Optional Hikvision EZVIZ / Hik-Connect developer AppID / AppKey.
    /// </summary>
    public string? EzvizAppId { get; set; }

    /// <summary>
    /// Optional Hikvision EZVIZ / Hik-Connect OAuth AccessToken for 9-char device serial number cloud P2P login.
    /// </summary>
    public string? EzvizAccessToken { get; set; }

    /// <summary>
    /// Optional OmniTunnel Cloudflare Workers DO signaling URL (e.g. wss://omniwatch-relay.xxx.workers.dev).
    /// </summary>
    public string? OmniRelayUrl { get; set; }

    /// <summary>
    /// Optional OmniTunnel site code matching the remote OmniWatch.Agent (e.g. FARM-01).
    /// </summary>
    public string? OmniRelaySiteCode { get; set; }

    /// <summary>
    /// Optional shared secret for E2EE AES-256-GCM key derivation and DO authentication.
    /// </summary>
    public string? OmniRelaySecret { get; set; }

    /// <summary>
    /// When true (default), strictly requires direct UDP hole-punched P2P and refuses falling back to Cloudflare DO WebSocket relay ($0 DO media traffic guarantee).
    /// </summary>
    public bool OmniRelayDirectOnly { get; set; } = true;

    public bool UsesOmniTunnel =>
        !string.IsNullOrWhiteSpace(OmniRelayUrl) &&
        !string.IsNullOrWhiteSpace(OmniRelaySiteCode) &&
        !string.IsNullOrWhiteSpace(OmniRelaySecret);

    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(Alias) ? Alias :
        !string.IsNullOrWhiteSpace(Name) ? Name :
        $"{Host}:{Port}";

    public bool IsLikelyTutkP2pSerial =>
        !string.IsNullOrWhiteSpace(Host) &&
        (Host.StartsWith("tutk://", StringComparison.OrdinalIgnoreCase) ||
         (!Host.Contains('.') && !Host.Contains(':') && TutkUidRegex().IsMatch(Host.Trim())));

    public bool IsHikvisionEzvizSerial =>
        Protocol == DvrProtocolType.Hikvision &&
        !string.IsNullOrWhiteSpace(Host) &&
        (!string.IsNullOrWhiteSpace(EzvizAccessToken) ||
         (!Host.Contains('.') && !Host.Contains(':') && HikvisionSerialRegex().IsMatch(Host.Trim())));

    [GeneratedRegex("^[A-Za-z0-9]{20}$", RegexOptions.Compiled)]
    private static partial Regex TutkUidRegex();

    [GeneratedRegex("^[A-Za-z0-9]{9}$", RegexOptions.Compiled)]
    private static partial Regex HikvisionSerialRegex();
}

public readonly record struct ChannelKey(string EndpointId, int ChannelIndex)
{
    public string DisplayChannel => $"CH{ChannelIndex + 1:D2}";
}

public readonly record struct ChannelStreamRequest(
    string EndpointId,
    int ChannelIndex,
    StreamQualityProfile Quality,
    bool IncludeAudio = false,
    long PlaybackStartUnix = -1,
    long PlaybackEndUnix = -1);
