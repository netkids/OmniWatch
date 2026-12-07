using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.Onvif;

/// <summary>
/// Pure-C# ONVIF Profile S SOAP client with WS-Security UsernameToken PasswordDigest authentication,
/// automatic camera clock-skew synchronization (GetSystemDateAndTime), Media service discovery,
/// smart Main/Sub stream profile pairing by resolution, and RTSP URI caching.
/// </summary>
public static class OnvifMediaClient
{
    private sealed record CachedChannelUris(
        DateTime ExpiresUtc,
        List<(string MainUri, string SubUri)> Channels);

    private sealed record CachedReplayTokens(
        DateTime ExpiresUtc,
        string ReplayServiceUrl,
        List<string> RecordingTokens);

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static readonly ConcurrentDictionary<string, CachedChannelUris> UriCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, CachedReplayTokens> ReplayCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DiscoveryLocks = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<string> ResolveStreamUriAsync(
        DvrEndpoint endpoint,
        int channelIndex,
        StreamQualityProfile quality,
        CancellationToken ct)
    {
        var cacheKey = $"{endpoint.Id}|{endpoint.Host}:{endpoint.Port}|{endpoint.UseTls}|{endpoint.OnvifServiceUrl}|{endpoint.Username}";
        if (!UriCache.TryGetValue(cacheKey, out var cached) || DateTime.UtcNow >= cached.ExpiresUtc)
        {
            var gate = DiscoveryLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!UriCache.TryGetValue(cacheKey, out cached) || DateTime.UtcNow >= cached.ExpiresUtc)
                {
                    var channels = await FetchChannelStreamUrisAsync(endpoint, ct).ConfigureAwait(false);
                    cached = new CachedChannelUris(DateTime.UtcNow.AddMinutes(5), channels);
                    UriCache[cacheKey] = cached;
                }
            }
            finally
            {
                gate.Release();
            }
        }

        if (cached.Channels.Count == 0)
            throw new IOException($"ONVIF 設備 {endpoint.Host}:{endpoint.Port} 未回傳任何媒體串流 Profile");

        var idx = Math.Clamp(channelIndex, 0, cached.Channels.Count - 1);
        var pair = cached.Channels[idx];
        var rawUri = quality == StreamQualityProfile.MainStream ? pair.MainUri : pair.SubUri;
        return RewriteRtspUriForEndpoint(rawUri, endpoint);
    }

    public static void InvalidateCache(string endpointId)
    {
        foreach (var key in UriCache.Keys)
        {
            if (key.StartsWith(endpointId + "|", StringComparison.OrdinalIgnoreCase))
                UriCache.TryRemove(key, out _);
        }
        foreach (var key in ReplayCache.Keys)
        {
            if (key.StartsWith(endpointId + "|", StringComparison.OrdinalIgnoreCase))
                ReplayCache.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// ONVIF Profile G remote recording playback: discovers Recording / Replay services,
    /// enumerates RecordingTokens via GetRecordings, and calls GetReplayUri to obtain the RTSP playback URI
    /// (compatible with VIVOTEK, HI SHARP, VACRON, KIM, HME and standard Profile G NVRs / edge SD cameras).
    /// </summary>
    public static async Task<string> ResolveReplayUriAsync(
        DvrEndpoint endpoint,
        int channelIndex,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken ct)
    {
        var scheme = endpoint.UseTls ? "https" : "http";
        var deviceUrl = !string.IsNullOrWhiteSpace(endpoint.OnvifServiceUrl)
            ? endpoint.OnvifServiceUrl.Trim()
            : $"{scheme}://{endpoint.Host}:{endpoint.Port}/onvif/device_service";

        var clockOffset = await TryGetClockOffsetAsync(deviceUrl, ct).ConfigureAwait(false);
        var cacheKey = $"{endpoint.Id}|{endpoint.Host}:{endpoint.Port}|{endpoint.UseTls}|{endpoint.OnvifServiceUrl}|{endpoint.Username}";

        if (!ReplayCache.TryGetValue(cacheKey, out var cached) || DateTime.UtcNow >= cached.ExpiresUtc)
        {
            var gate = DiscoveryLocks.GetOrAdd("replay|" + cacheKey, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!ReplayCache.TryGetValue(cacheKey, out cached) || DateTime.UtcNow >= cached.ExpiresUtc)
                {
                    var (recUrl, replayUrl) = await DiscoverProfileGServicesAsync(
                        deviceUrl, scheme, endpoint.Host, endpoint.Port, endpoint.Username, endpoint.Password, clockOffset, ct).ConfigureAwait(false);

                    var tokens = await GetRecordingTokensAsync(
                        recUrl, endpoint.Username, endpoint.Password, clockOffset, ct).ConfigureAwait(false);

                    cached = new CachedReplayTokens(DateTime.UtcNow.AddMinutes(3), replayUrl, tokens);
                    ReplayCache[cacheKey] = cached;
                }
            }
            finally
            {
                gate.Release();
            }
        }

        if (cached.RecordingTokens.Count == 0)
            throw new IOException($"設備 {endpoint.DisplayLabel} 未回傳 ONVIF Profile G 錄影軌（請確認設備支援並已啟用 ONVIF Profile G 錄影服務）");

        var idx = Math.Clamp(channelIndex, 0, cached.RecordingTokens.Count - 1);
        var recordingToken = cached.RecordingTokens[idx];
        var rawReplayUri = await GetReplayUriAsync(
            cached.ReplayServiceUrl, recordingToken, endpoint.Username, endpoint.Password, clockOffset, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(rawReplayUri))
            throw new IOException($"ONVIF Profile G GetReplayUri 未回傳有效回放串流網址（Token={recordingToken}）");

        return RewriteRtspUriForEndpoint(rawReplayUri, endpoint);
    }

    private static async Task<(string RecordingUrl, string ReplayUrl)> DiscoverProfileGServicesAsync(
        string deviceUrl, string scheme, string host, int port,
        string username, string password, TimeSpan clockOffset, CancellationToken ct)
    {
        string? recUrl = null;
        string? replayUrl = null;

        try
        {
            const string body =
                """
                <tds:GetServices xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
                  <tds:IncludeCapability>false</tds:IncludeCapability>
                </tds:GetServices>
                """;
            var xml = await SendSoapAsync(deviceUrl, body, username, password, clockOffset, ct).ConfigureAwait(false);
            var doc = XDocument.Parse(xml);
            foreach (var svc in doc.Descendants().Where(e => e.Name.LocalName == "Service"))
            {
                var ns = svc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Namespace")?.Value?.Trim() ?? string.Empty;
                var xaddr = svc.Descendants().FirstOrDefault(e => e.Name.LocalName == "XAddr")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(xaddr) || !Uri.TryCreate(xaddr, UriKind.Absolute, out _))
                    continue;

                if (ns.Contains("/recording/", StringComparison.OrdinalIgnoreCase))
                    recUrl = RewriteServiceXAddr(xaddr, deviceUrl);
                else if (ns.Contains("/replay/", StringComparison.OrdinalIgnoreCase))
                    replayUrl = RewriteServiceXAddr(xaddr, deviceUrl);
            }
        }
        catch
        {
            // Fall back to standard ONVIF default endpoints
        }

        recUrl ??= $"{scheme}://{host}:{port}/onvif/recording_service";
        replayUrl ??= $"{scheme}://{host}:{port}/onvif/replay_service";
        return (recUrl, replayUrl);
    }

    private static async Task<List<string>> GetRecordingTokensAsync(
        string recordingUrl, string username, string password, TimeSpan clockOffset, CancellationToken ct)
    {
        const string body = """<trc:GetRecordings xmlns:trc="http://www.onvif.org/ver10/recording/wsdl" />""";
        var xml = await SendSoapAsync(recordingUrl, body, username, password, clockOffset, ct).ConfigureAwait(false);
        var doc = XDocument.Parse(xml);

        var tokens = new List<string>();
        foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "RecordingItem"))
        {
            var token = item.Descendants().FirstOrDefault(e => e.Name.LocalName == "RecordingToken")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(token) && !tokens.Contains(token, StringComparer.Ordinal))
                tokens.Add(token);
        }

        if (tokens.Count == 0)
        {
            foreach (var tokNode in doc.Descendants().Where(e => e.Name.LocalName == "RecordingToken"))
            {
                var t = tokNode.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(t) && !tokens.Contains(t, StringComparer.Ordinal))
                    tokens.Add(t);
            }
        }

        return tokens;
    }

    private static async Task<string> GetReplayUriAsync(
        string replayUrl, string recordingToken, string username, string password, TimeSpan clockOffset, CancellationToken ct)
    {
        var escaped = System.Security.SecurityElement.Escape(recordingToken) ?? recordingToken;
        var body =
            $"""
            <trp:GetReplayUri xmlns:trp="http://www.onvif.org/ver10/replay/wsdl"
                              xmlns:tt="http://www.onvif.org/ver10/schema">
              <trp:StreamSetup>
                <tt:Stream>RTP-Unicast</tt:Stream>
                <tt:Transport>
                  <tt:Protocol>RTSP</tt:Protocol>
                </tt:Transport>
              </trp:StreamSetup>
              <trp:RecordingToken>{escaped}</trp:RecordingToken>
            </trp:GetReplayUri>
            """;

        var xml = await SendSoapAsync(replayUrl, body, username, password, clockOffset, ct).ConfigureAwait(false);
        var doc = XDocument.Parse(xml);
        return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Uri")?.Value?.Trim() ?? string.Empty;
    }

    private static async Task<List<(string MainUri, string SubUri)>> FetchChannelStreamUrisAsync(
        DvrEndpoint ep,
        CancellationToken ct)
    {
        var scheme = ep.UseTls ? "https" : "http";
        var deviceUrl = !string.IsNullOrWhiteSpace(ep.OnvifServiceUrl)
            ? ep.OnvifServiceUrl.Trim()
            : $"{scheme}://{ep.Host}:{ep.Port}/onvif/device_service";

        // 1. Query camera UTC clock (unauthenticated per ONVIF spec) to prevent WS-Security timestamp drift rejections
        var clockOffset = await TryGetClockOffsetAsync(deviceUrl, ct).ConfigureAwait(false);

        // 2. Discover Media service URL via GetCapabilities (fallback to /onvif/media_service)
        var mediaUrl = await TryGetMediaServiceUrlAsync(deviceUrl, ep.Username, ep.Password, clockOffset, ct).ConfigureAwait(false)
            ?? $"{scheme}://{ep.Host}:{ep.Port}/onvif/media_service";

        // 3. Fetch all media profiles and group by VideoSourceConfiguration token (each source = 1 channel)
        var profiles = await GetProfilesAsync(mediaUrl, ep.Username, ep.Password, clockOffset, ct).ConfigureAwait(false);
        if (profiles.Count == 0)
            return [];

        // Group profiles by VideoSourceToken (preserving order of first appearance)
        var grouped = new List<(string SourceKey, List<OnvifProfileInfo> Items)>();
        foreach (var p in profiles)
        {
            var key = string.IsNullOrWhiteSpace(p.VideoSourceToken) ? p.Token : p.VideoSourceToken;
            var group = grouped.FirstOrDefault(g => string.Equals(g.SourceKey, key, StringComparison.OrdinalIgnoreCase));
            if (group.Items is null)
            {
                grouped.Add((key, [p]));
            }
            else
            {
                group.Items.Add(p);
            }
        }

        // If every profile had a unique source token on a single-channel camera (some OEMs omit SourceToken),
        // pair highest resolution as MainStream and lowest resolution as SubStream when endpoint.ChannelCount == 1
        if (ep.ChannelCount == 1 && grouped.Count > 1 && profiles.All(p => string.IsNullOrWhiteSpace(p.VideoSourceToken)))
        {
            var ordered = profiles.OrderByDescending(p => p.PixelArea).ToList();
            var mainUri = await GetStreamUriAsync(mediaUrl, ordered[0].Token, ep.Username, ep.Password, clockOffset, ct).ConfigureAwait(false);
            var subUri = ordered.Count > 1
                ? await GetStreamUriAsync(mediaUrl, ordered[^1].Token, ep.Username, ep.Password, clockOffset, ct).ConfigureAwait(false)
                : mainUri;
            return [(mainUri, subUri)];
        }

        var result = new List<(string MainUri, string SubUri)>(grouped.Count);
        foreach (var (_, items) in grouped)
        {
            var ordered = items.OrderByDescending(p => p.PixelArea).ToList();
            var mainToken = ordered[0].Token;
            var subToken = ordered.Count > 1 ? ordered[^1].Token : mainToken;

            var mainUri = await GetStreamUriAsync(mediaUrl, mainToken, ep.Username, ep.Password, clockOffset, ct).ConfigureAwait(false);
            var subUri = string.Equals(subToken, mainToken, StringComparison.Ordinal)
                ? mainUri
                : await GetStreamUriAsync(mediaUrl, subToken, ep.Username, ep.Password, clockOffset, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(mainUri))
                result.Add((mainUri, string.IsNullOrWhiteSpace(subUri) ? mainUri : subUri));
        }

        return result;
    }

    private static async Task<TimeSpan> TryGetClockOffsetAsync(string deviceUrl, CancellationToken ct)
    {
        try
        {
            const string body =
                """<tds:GetSystemDateAndTime xmlns:tds="http://www.onvif.org/ver10/device/wsdl" />""";
            var xml = await SendSoapAsync(deviceUrl, body, null, null, TimeSpan.Zero, ct).ConfigureAwait(false);
            var doc = XDocument.Parse(xml);
            var utcNode = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "UTCDateTime");
            if (utcNode is null) return TimeSpan.Zero;

            int ReadInt(string name, int fallback) =>
                int.TryParse(utcNode.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value, out var v) ? v : fallback;

            var year = ReadInt("Year", 0);
            var month = ReadInt("Month", 0);
            var day = ReadInt("Day", 0);
            var hour = ReadInt("Hour", 0);
            var minute = ReadInt("Minute", 0);
            var second = ReadInt("Second", 0);

            if (year >= 2000 && month is >= 1 and <= 12 && day is >= 1 and <= 31)
            {
                var deviceUtc = new DateTime(year, month, day, Math.Clamp(hour, 0, 23), Math.Clamp(minute, 0, 59), Math.Clamp(second, 0, 59), DateTimeKind.Utc);
                return deviceUtc - DateTime.UtcNow;
            }
        }
        catch
        {
            // Fall back to local UTC clock
        }
        return TimeSpan.Zero;
    }

    private static async Task<string?> TryGetMediaServiceUrlAsync(
        string deviceUrl, string username, string password, TimeSpan clockOffset, CancellationToken ct)
    {
        try
        {
            const string body =
                """
                <tds:GetCapabilities xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
                  <tds:Category>Media</tds:Category>
                </tds:GetCapabilities>
                """;
            var xml = await SendSoapAsync(deviceUrl, body, username, password, clockOffset, ct).ConfigureAwait(false);
            var doc = XDocument.Parse(xml);
            var mediaNode = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Media");
            var xaddr = mediaNode?.Descendants().FirstOrDefault(e => e.Name.LocalName == "XAddr")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(xaddr) && Uri.TryCreate(xaddr, UriKind.Absolute, out _))
                return RewriteServiceXAddr(xaddr, deviceUrl);
        }
        catch
        {
            // Fall back to default /onvif/media_service
        }
        return null;
    }

    private sealed record OnvifProfileInfo(string Token, string VideoSourceToken, int Width, int Height)
    {
        public int PixelArea => Math.Max(1, Width) * Math.Max(1, Height);
    }

    private static async Task<List<OnvifProfileInfo>> GetProfilesAsync(
        string mediaUrl, string username, string password, TimeSpan clockOffset, CancellationToken ct)
    {
        const string body = """<trt:GetProfiles xmlns:trt="http://www.onvif.org/ver10/media/wsdl" />""";
        var xml = await SendSoapAsync(mediaUrl, body, username, password, clockOffset, ct).ConfigureAwait(false);
        var doc = XDocument.Parse(xml);

        var list = new List<OnvifProfileInfo>();
        foreach (var profile in doc.Descendants().Where(e => e.Name.LocalName == "Profiles"))
        {
            var token = profile.Attribute("token")?.Value;
            if (string.IsNullOrWhiteSpace(token))
                continue;

            var sourceCfg = profile.Descendants().FirstOrDefault(e => e.Name.LocalName == "VideoSourceConfiguration");
            var sourceToken = sourceCfg?.Descendants().FirstOrDefault(e => e.Name.LocalName == "SourceToken")?.Value
                ?? sourceCfg?.Attribute("token")?.Value
                ?? string.Empty;

            var encCfg = profile.Descendants().FirstOrDefault(e => e.Name.LocalName == "VideoEncoderConfiguration");
            var res = encCfg?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Resolution");
            int w = int.TryParse(res?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Width")?.Value, out var pw) ? pw : 0;
            int h = int.TryParse(res?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Height")?.Value, out var ph) ? ph : 0;

            list.Add(new OnvifProfileInfo(token, sourceToken, w, h));
        }

        return list;
    }

    private static async Task<string> GetStreamUriAsync(
        string mediaUrl, string profileToken, string username, string password, TimeSpan clockOffset, CancellationToken ct)
    {
        var escapedToken = System.Security.SecurityElement.Escape(profileToken) ?? profileToken;
        var body =
            $"""
            <trt:GetStreamUri xmlns:trt="http://www.onvif.org/ver10/media/wsdl"
                              xmlns:tt="http://www.onvif.org/ver10/schema">
              <trt:StreamSetup>
                <tt:Stream>RTP-Unicast</tt:Stream>
                <tt:Transport>
                  <tt:Protocol>RTSP</tt:Protocol>
                </tt:Transport>
              </trt:StreamSetup>
              <trt:ProfileToken>{escapedToken}</trt:ProfileToken>
            </trt:GetStreamUri>
            """;

        var xml = await SendSoapAsync(mediaUrl, body, username, password, clockOffset, ct).ConfigureAwait(false);
        var doc = XDocument.Parse(xml);
        var uri = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Uri")?.Value?.Trim();
        return uri ?? string.Empty;
    }

    private static async Task<string> SendSoapAsync(
        string url, string bodyInnerXml, string? username, string? password, TimeSpan clockOffset, CancellationToken ct)
    {
        var headerXml = !string.IsNullOrWhiteSpace(username)
            ? BuildWsSecurityHeader(username, password ?? string.Empty, clockOffset)
            : string.Empty;

        var envelope =
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope">
              <s:Header>{headerXml}</s:Header>
              <s:Body>{bodyInnerXml}</s:Body>
            </s:Envelope>
            """;

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/soap+xml")
        };
        if (!string.IsNullOrWhiteSpace(username))
        {
            // Also supply HTTP Basic header for cameras requiring HTTP-level auth in addition to WS-Security
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password ?? string.Empty}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }

        using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
        var respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        bool isSoapAuthFault =
            respText.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase) ||
            respText.Contains("FailedAuthentication", StringComparison.OrdinalIgnoreCase) ||
            respText.Contains("InvalidSecurityToken", StringComparison.OrdinalIgnoreCase) ||
            respText.Contains("AccountLocked", StringComparison.OrdinalIgnoreCase);

        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || isSoapAuthFault)
        {
            throw new UnauthorizedAccessException(
                $"ONVIF 帳號或密碼錯誤／認證遭拒 (HTTP {(int)resp.StatusCode})，已停止自動重試以避免主機鎖定帳號。");
        }

        if (!resp.IsSuccessStatusCode)
            throw new IOException($"ONVIF SOAP 回應錯誤 HTTP {(int)resp.StatusCode} ({url})");

        return respText;
    }

    private static string BuildWsSecurityHeader(string username, string password, TimeSpan clockOffset)
    {
        var nonceBytes = RandomNumberGenerator.GetBytes(16);
        var created = (DateTime.UtcNow + clockOffset).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var createdBytes = Encoding.UTF8.GetBytes(created);
        var passBytes = Encoding.UTF8.GetBytes(password);

        var combined = new byte[nonceBytes.Length + createdBytes.Length + passBytes.Length];
        Buffer.BlockCopy(nonceBytes, 0, combined, 0, nonceBytes.Length);
        Buffer.BlockCopy(createdBytes, 0, combined, nonceBytes.Length, createdBytes.Length);
        Buffer.BlockCopy(passBytes, 0, combined, nonceBytes.Length + createdBytes.Length, passBytes.Length);

        var digest = Convert.ToBase64String(SHA1.HashData(combined));
        var nonceB64 = Convert.ToBase64String(nonceBytes);
        var escapedUser = System.Security.SecurityElement.Escape(username) ?? username;

        return
            $"""
            <wsse:Security s:mustUnderstand="1" xmlns:wsse="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd" xmlns:wsu="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">
              <wsse:UsernameToken>
                <wsse:Username>{escapedUser}</wsse:Username>
                <wsse:Password Type="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest">{digest}</wsse:Password>
                <wsse:Nonce EncodingType="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary">{nonceB64}</wsse:Nonce>
                <wsu:Created>{created}</wsu:Created>
              </wsse:UsernameToken>
            </wsse:Security>
            """;
    }

    /// <summary>
    /// Rewrites an ONVIF service XAddr (e.g. Media / Recording / Replay) returned by a device behind NAT
    /// or OmniTunnel so its scheme/host/port match the reachable <paramref name="deviceUrl"/> while keeping
    /// the device-reported service path and query.
    /// </summary>
    private static string RewriteServiceXAddr(string xaddr, string deviceUrl)
    {
        if (!Uri.TryCreate(xaddr, UriKind.Absolute, out var xaddrUri) ||
            !Uri.TryCreate(deviceUrl, UriKind.Absolute, out var deviceUri))
        {
            return xaddr;
        }

        // Same non-loopback LAN host: preserve device-reported port in case Media runs on an alternate local port
        bool sameLanHost = !deviceUri.IsLoopback &&
            string.Equals(xaddrUri.Host, deviceUri.Host, StringComparison.OrdinalIgnoreCase);

        var ub = new UriBuilder(xaddrUri)
        {
            Scheme = deviceUri.Scheme,
            Host = deviceUri.Host,
            Port = sameLanHost && xaddrUri.Port > 0 ? xaddrUri.Port : deviceUri.Port
        };
        return ub.Uri.ToString();
    }

    /// <summary>
    /// Rewrites an ONVIF-discovered RTSP URI for NAT / DDNS / OmniTunnel reachability:
    /// 1) Replaces the device's internal LAN host with <see cref="DvrEndpoint.Host"/>.
    /// 2) Preserves the ONVIF-discovered RTSP port when <see cref="DvrEndpoint.RtspPort"/> is blank,
    ///    or overrides it when the user configured a custom NAT / forwarded RTSP port.
    /// 3) Injects credentials when absent, while keeping the raw path and query string intact.
    /// </summary>
    private static string RewriteRtspUriForEndpoint(string rawUri, DvrEndpoint endpoint)
    {
        if (string.IsNullOrWhiteSpace(rawUri) || !Uri.TryCreate(rawUri, UriKind.Absolute, out var parsed))
            return rawUri;

        int schemeEnd = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return rawUri;

        int authorityStart = schemeEnd + 3;
        int suffixStart = rawUri.IndexOfAny(['/', '?'], authorityStart);
        string pathAndQuery = suffixStart >= 0 ? rawUri[suffixStart..] : string.Empty;

        // Credentials: preserve existing userinfo if present, otherwise inject endpoint credentials
        string userInfo;
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            userInfo = parsed.UserInfo;
        }
        else if (!string.IsNullOrWhiteSpace(endpoint.Username))
        {
            var u = Uri.EscapeDataString(endpoint.Username);
            var p = Uri.EscapeDataString(endpoint.Password ?? string.Empty);
            userInfo = $"{u}:{p}";
        }
        else
        {
            userInfo = string.Empty;
        }

        // Host: rewrite internal LAN IP reported by NVR to the reachable endpoint.Host (WAN/DDNS/127.0.0.1)
        string host = !string.IsNullOrWhiteSpace(endpoint.Host)
            ? endpoint.Host.Trim()
            : parsed.Host;
        if (host.Contains(':') && !host.StartsWith('['))
            host = $"[{host}]";

        // Port: override only when user explicitly set RtspPort; otherwise preserve ONVIF-discovered port
        int defaultSchemePort = string.Equals(parsed.Scheme, "rtsps", StringComparison.OrdinalIgnoreCase) ? 322 : 554;
        int effectivePort = endpoint.RtspPort is >= 1 and <= 65535
            ? endpoint.RtspPort.Value
            : (parsed.Port > 0 ? parsed.Port : defaultSchemePort);

        string authPrefix = string.IsNullOrEmpty(userInfo) ? string.Empty : $"{userInfo}@";
        return $"{parsed.Scheme}://{authPrefix}{host}:{effectivePort}{pathAndQuery}";
    }
}
