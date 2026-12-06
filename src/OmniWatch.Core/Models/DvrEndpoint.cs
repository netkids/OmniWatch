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

    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(Alias) ? Alias :
        !string.IsNullOrWhiteSpace(Name) ? Name :
        $"{Host}:{Port}";

    public bool IsLikelyTutkP2pSerial =>
        !string.IsNullOrWhiteSpace(Host) &&
        (Host.StartsWith("tutk://", StringComparison.OrdinalIgnoreCase) ||
         (!Host.Contains('.') && !Host.Contains(':') && TutkUidRegex().IsMatch(Host.Trim())));

    [GeneratedRegex("^[A-Za-z0-9]{20}$", RegexOptions.Compiled)]
    private static partial Regex TutkUidRegex();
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
