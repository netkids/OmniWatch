using OmniWatch.Core.Models;
using OmniWatch.Protocols.Onvif;

namespace OmniWatch.Protocols.Vendors;

/// <summary>
/// Resolves live and remote playback stream URLs across all supported open/public vendor protocols:
/// ONVIF Profile S, Hikvision ISAPI/RTSP, Dahua CGI/RTSP, XMeye Sofia/RTSP, Uniview UNV, Standard RTSP, and HLS/HTTP-FLV.
/// Works identically for both Mainland China and international firmware devices over LAN/DDNS.
/// </summary>
public static class VendorStreamUrlResolver
{
    public static async Task<string> ResolveUrlAsync(
        DvrEndpoint ep,
        int channelIndex,
        StreamQualityProfile quality,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken ct)
    {
        // 1. User-supplied custom template always takes highest priority (except ONVIF auto-discovery when blank)
        var customTemplate = quality == StreamQualityProfile.MainStream
            ? ep.RtspMainUrlTemplate
            : ep.RtspSubUrlTemplate;
        if (string.IsNullOrWhiteSpace(customTemplate) && quality == StreamQualityProfile.SubStream)
            customTemplate = ep.RtspMainUrlTemplate;

        if (!string.IsNullOrWhiteSpace(customTemplate) && playbackStartUnix <= 0)
            return ExpandTemplate(customTemplate, ep, channelIndex);

        int ch1 = channelIndex + 1;
        int rtspPort = ResolveRtspPort(ep);
        var user = Uri.EscapeDataString(ep.Username ?? string.Empty);
        var pass = Uri.EscapeDataString(ep.Password ?? string.Empty);
        var auth = !string.IsNullOrWhiteSpace(ep.Username) ? $"{user}:{pass}@" : string.Empty;

        switch (ep.Protocol)
        {
            case DvrProtocolType.Onvif:
                return playbackStartUnix > 0
                    ? await OnvifMediaClient.ResolveReplayUriAsync(ep, channelIndex, playbackStartUnix, playbackEndUnix, ct).ConfigureAwait(false)
                    : await OnvifMediaClient.ResolveStreamUriAsync(ep, channelIndex, quality, ct).ConfigureAwait(false);

            case DvrProtocolType.Hikvision:
                if (playbackStartUnix > 0)
                {
                    // Standard Hikvision ISAPI / RTSP playback track URI:
                    // rtsp://user:pass@host:554/Streaming/tracks/{ch}01?starttime=20261206t103000z&endtime=...
                    var startUtc = DateTimeOffset.FromUnixTimeSeconds(playbackStartUnix).UtcDateTime;
                    var endUtc = playbackEndUnix > playbackStartUnix
                        ? DateTimeOffset.FromUnixTimeSeconds(playbackEndUnix).UtcDateTime
                        : startUtc.AddHours(2);
                    var trackId = quality == StreamQualityProfile.MainStream ? $"{ch1}01" : $"{ch1}02";
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/Streaming/tracks/{trackId}" +
                           $"?starttime={startUtc:yyyyMMdd}t{startUtc:HHmmss}z&endtime={endUtc:yyyyMMdd}t{endUtc:HHmmss}z";
                }
                else
                {
                    var streamId = quality == StreamQualityProfile.MainStream ? $"{ch1}01" : $"{ch1}02";
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/Streaming/Channels/{streamId}";
                }

            case DvrProtocolType.Dahua:
                if (playbackStartUnix > 0)
                {
                    // Standard Dahua RTSP remote playback URI:
                    // rtsp://user:pass@host:554/cam/playback?channel={ch}&subtype={0|1}&starttime=YYYY_MM_DD_HH_MM_SS
                    var startLocal = DateTimeOffset.FromUnixTimeSeconds(playbackStartUnix).LocalDateTime;
                    var endLocal = playbackEndUnix > playbackStartUnix
                        ? DateTimeOffset.FromUnixTimeSeconds(playbackEndUnix).LocalDateTime
                        : startLocal.AddHours(2);
                    var sub = quality == StreamQualityProfile.MainStream ? 0 : 1;
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/cam/playback?channel={ch1}&subtype={sub}" +
                           $"&starttime={startLocal:yyyy_MM_dd_HH_mm_ss}&endtime={endLocal:yyyy_MM_dd_HH_mm_ss}";
                }
                else
                {
                    var sub = quality == StreamQualityProfile.MainStream ? 0 : 1;
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/cam/realmonitor?channel={ch1}&subtype={sub}";
                }

            case DvrProtocolType.XMeye:
                {
                    // Standard XMeye / Sofia / iCSee RTSP URL (stream=0 main, stream=1 sub)
                    var streamIdx = quality == StreamQualityProfile.MainStream ? 0 : 1;
                    return $"rtsp://{ep.Host}:{rtspPort}/user={user}&password={pass}&channel={ch1}&stream={streamIdx}.sdp?real_stream";
                }

            case DvrProtocolType.Uniview:
                if (playbackStartUnix > 0)
                {
                    // Official Uniview (UNV) RTSP replay format using Unix epoch seconds:
                    // rtsp://user:pass@host:554/c{ch}/b{startUnix}/e{endUnix}/replay/
                    long endUnix = playbackEndUnix > playbackStartUnix
                        ? playbackEndUnix
                        : playbackStartUnix + 7200;
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/c{ch1}/b{playbackStartUnix}/e{endUnix}/replay/";
                }
                else
                {
                    // Standard Uniview (UNV) live RTSP URL (s0 main, s1 sub)
                    var streamIdx = quality == StreamQualityProfile.MainStream ? 0 : 1;
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/unicast/c{ch1}/s{streamIdx}/live";
                }

            case DvrProtocolType.HlsHttp:
                {
                    var raw = ep.Host.Trim();
                    if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        return ExpandTemplate(raw, ep, channelIndex);
                    }
                    var scheme = ep.UseTls ? "https" : "http";
                    var portPart = (ep.Port > 0 && ep.Port != 80 && ep.Port != 443) ? $":{ep.Port}" : string.Empty;
                    return $"{scheme}://{raw}{portPart}";
                }

            default:
                {
                    var streamPath = quality == StreamQualityProfile.MainStream ? "main" : "sub";
                    return $"rtsp://{auth}{ep.Host}:{rtspPort}/ch{ch1}/{streamPath}";
                }
        }
    }

    public static int ResolveRtspPort(DvrEndpoint ep)
    {
        if (ep.RtspPort is >= 1 and <= 65535)
            return ep.RtspPort.Value;

        // If user entered HTTP/management port (80/443/8000/37777/34567) in Port for Hikvision/Dahua/XMeye/Uniview,
        // automatically default RTSP media port to 554 so it works out-of-the-box!
        if (ep.Protocol is DvrProtocolType.Hikvision or DvrProtocolType.Dahua or DvrProtocolType.XMeye or DvrProtocolType.Uniview)
        {
            if (ep.Port is 80 or 443 or 8000 or 37777 or 34567 or <= 0)
                return 554;
        }

        return ep.Port > 0 ? ep.Port : 554;
    }

    private static string ExpandTemplate(string template, DvrEndpoint ep, int channelIndex)
    {
        var ch1 = channelIndex + 1;
        return template
            .Replace("{user}", Uri.EscapeDataString(ep.Username ?? string.Empty))
            .Replace("{pass}", Uri.EscapeDataString(ep.Password ?? string.Empty))
            .Replace("{host}", ep.Host)
            .Replace("{port}", ResolveRtspPort(ep).ToString())
            .Replace("{ch:D2}", ch1.ToString("D2"))
            .Replace("{ch}", ch1.ToString())
            .Replace("{ch0}", channelIndex.ToString());
    }
}
