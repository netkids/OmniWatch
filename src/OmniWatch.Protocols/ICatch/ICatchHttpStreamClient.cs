using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;
using OmniWatch.Protocols.Tutk;

namespace OmniWatch.Protocols.ICatch;

/// <summary>
/// Pure C# implementation of the iCatch/iWatchDVR HTTP CGI streaming protocol (/cgi-bin/net_video.cgi).
/// Supports Basic + Digest authentication, Magic UUID session header, HTTPS redirect,
/// multi-channel video/audio bitmask multiplexing, and Main (hq=1) / Sub (hq=0) stream selection.
/// </summary>
public sealed class ICatchHttpStreamClient : IDvrStreamClient, IDvrDeviceProbe, IDvrMultiChannelHighSpeedBackupClient
{
    private const string EncryptedCmdMarker = "13GebbKshj4qesbTme2YrTc0AOpugbKy";
    private readonly HttpClient _httpClient;

    public ICatchHttpStreamClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static uint BuildChannelBitmask(IReadOnlyCollection<int> channelIndices)
    {
        uint mask = 0;
        foreach (var ch in channelIndices)
        {
            if (ch is >= 0 and < 32)
            {
                mask |= 1u << ch;
            }
        }
        return mask;
    }

    public static string BuildNetVideoPath(
        IReadOnlyCollection<int> channelIndices,
        IReadOnlyCollection<int> audioChannelIndices,
        StreamQualityProfile quality,
        long playbackStartUnix = -1,
        long playbackEndUnix = -1,
        bool completeMode = false)
    {
        var mask = BuildChannelBitmask(channelIndices);
        var audioMask = BuildChannelBitmask(audioChannelIndices);
        var hq = quality == StreamQualityProfile.MainStream ? 1 : 0;
        var beg = playbackStartUnix >= 0 ? playbackStartUnix : -1;
        var end = playbackEndUnix >= 0 ? playbackEndUnix : -1;
        var complete = completeMode ? 1 : 0;
        return $"/cgi-bin/net_video.cgi?hq={hq}&iframe={mask}&pframe={mask}&audio={audioMask}&complete={complete}&beg={beg}&end={end}&ivs=0";
    }

    public async Task StreamAsync(
        DvrEndpoint endpoint,
        IReadOnlyCollection<int> channelIndices,
        IReadOnlyCollection<int> audioChannelIndices,
        StreamQualityProfile quality,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        CancellationToken cancellationToken,
        long playbackStartUnix = -1,
        long playbackEndUnix = -1)
    {
        if (endpoint.IsLikelyTutkP2pSerial)
        {
            await using var p2pClient = new TutkP2pTunnelStreamClient();
            await p2pClient.StreamAsync(
                endpoint, channelIndices, audioChannelIndices, quality,
                onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
            return;
        }

        var pathAndQuery = BuildNetVideoPath(channelIndices, audioChannelIndices, quality, playbackStartUnix, playbackEndUnix);
        var magic = Convert.ToBase64String(Guid.NewGuid().ToByteArray());

        using var response = await SendAuthenticatedGetAsync(endpoint, pathAndQuery, magic, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnauthorizedAccessException(
                $"iCatch / DVR 帳號或密碼錯誤 (HTTP {(int)response.StatusCode})，已停止自動重試以避免主機鎖定帳號。");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"DVR 回應 HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        var boundary = ExtractBoundary(response.Content.Headers.ContentType) ?? "----DVRBoundary";
        var modeLabel = playbackStartUnix >= 0 ? "回放中" : "串流中";

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id,
            quality,
            StreamConnectionState.Streaming,
            $"{modeLabel} {endpoint.DisplayLabel} ({(quality == StreamQualityProfile.MainStream ? "主碼流" : "子碼流")})"));

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var reader = new MultipartStreamReader(stream, boundary);
        await reader.ReadPartsAsync(part =>
        {
            ICatchFrameParser.ParseMultipartPart(part.Span, endpoint.Id, quality, onVideoFrame, onAudioFrame);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> TryHighSpeedBackupAsync(
        DvrEndpoint endpoint,
        int channelIndex,
        StreamQualityProfile quality,
        long startUnix,
        long endUnix,
        bool includeAudio,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<double, long, string>? onNativeProgress,
        CancellationToken cancellationToken)
    {
        return TryHighSpeedBackupMultiChannelAsync(
            endpoint,
            [channelIndex],
            quality,
            startUnix,
            endUnix,
            includeAudio,
            onVideoFrame,
            onAudioFrame,
            onStatus: s => onNativeProgress?.Invoke(0, 0, s.Message),
            cancellationToken);
    }

    public async Task<bool> TryHighSpeedBackupMultiChannelAsync(
        DvrEndpoint endpoint,
        IReadOnlyCollection<int> channelIndices,
        StreamQualityProfile quality,
        long startUnix,
        long endUnix,
        bool includeAudio,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        CancellationToken cancellationToken)
    {
        if (endpoint.IsLikelyTutkP2pSerial)
        {
            await using var p2pClient = new TutkP2pTunnelStreamClient();
            return await p2pClient.TryHighSpeedBackupMultiChannelAsync(
                endpoint, channelIndices, quality, startUnix, endUnix,
                includeAudio, onVideoFrame, onAudioFrame, onStatus, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyCollection<int> audioChannels = includeAudio && onAudioFrame is not null
            ? channelIndices
            : Array.Empty<int>();
        var pathAndQuery = BuildNetVideoPath(
            channelIndices, audioChannels, quality, startUnix, endUnix, completeMode: true);
        var magic = Convert.ToBase64String(Guid.NewGuid().ToByteArray());

        HttpResponseMessage response;
        try
        {
            response = await SendAuthenticatedGetAsync(endpoint, pathAndQuery, magic, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException(
                    $"iCatch / DVR 帳號或密碼錯誤 (HTTP {(int)response.StatusCode})，已停止自動重試以避免主機鎖定帳號。");
            }

            if (!response.IsSuccessStatusCode)
                return false;

            var boundary = ExtractBoundary(response.Content.Headers.ContentType) ?? "----DVRBoundary";
            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id,
                quality,
                StreamConnectionState.Streaming,
                $"⚡ iCatch 高速通道 (complete=1 · {channelIndices.Count} 路並行) 下載中..."));

            bool emittedAnyFrame = false;
            void TrackedVideo(EncodedVideoFrame frame)
            {
                emittedAnyFrame = true;
                onVideoFrame(frame);
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var reader = new MultipartStreamReader(stream, boundary);
                await reader.ReadPartsAsync(part =>
                {
                    ICatchFrameParser.ParseMultipartPart(
                        part.Span, endpoint.Id, quality, TrackedVideo, includeAudio ? onAudioFrame : null);
                }, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return emittedAnyFrame;
            }
        }
    }

    public async Task<DvrDeviceInfo?> ProbeAsync(DvrEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (endpoint.IsLikelyTutkP2pSerial)
            return null;

        var magic = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(8));

        using var response = await SendAuthenticatedGetAsync(endpoint, "/dvr/brief.xml", magic, cts.Token)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return null;

        var xml = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        try
        {
            var doc = XDocument.Parse(xml);
            var platform = doc.Root?.Element("Platform");
            var auth = (string?)platform?.Attribute("Auth");
            var oem = (string?)platform?.Attribute("OEM");
            var model = (string?)platform?.Attribute("Name") ?? platform?.Value;
            return new DvrDeviceInfo(
                Platform: model,
                Oem: oem,
                UsesEncryptedCmdChannel: string.Equals(auth, EncryptedCmdMarker, StringComparison.Ordinal),
                DetectedChannelCount: null);
        }
        catch
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAuthenticatedGetAsync(
        DvrEndpoint endpoint,
        string pathAndQuery,
        string magic,
        CancellationToken ct)
    {
        var scheme = endpoint.UseTls ? "https" : "http";
        var currentUri = new Uri($"{scheme}://{endpoint.Host}:{endpoint.Port}{pathAndQuery}");
        var authValue = HttpDigestAuth.BuildBasicHeaderValue(endpoint.Username, endpoint.Password);
        bool triedDigest = false;
        bool sawUnauthorized = false;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Version = HttpVersion.Version11;
            req.Headers.TryAddWithoutValidation("Authorization", authValue);
            req.Headers.TryAddWithoutValidation("Magic", magic);

            var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if ((int)resp.StatusCode is 301 or 302 or 307 or 308 && resp.Headers.Location is not null)
            {
                var nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(currentUri, resp.Headers.Location);
                resp.Dispose();
                currentUri = nextUri;
                continue;
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                sawUnauthorized = true;
                var challenge = resp.Headers.WwwAuthenticate
                    .Select(h => h.ToString())
                    .FirstOrDefault(s => s.StartsWith("Digest", StringComparison.OrdinalIgnoreCase));

                bool isStaleNonce = !string.IsNullOrWhiteSpace(challenge) &&
                                    challenge.Contains("stale=true", StringComparison.OrdinalIgnoreCase);

                // Only retry Digest once (or on stale nonce refresh); never brute-force repeated wrong passwords
                if (!string.IsNullOrWhiteSpace(challenge) && (!triedDigest || isStaleNonce))
                {
                    var digest = HttpDigestAuth.TryBuildDigestHeaderValue(
                        challenge,
                        "GET",
                        currentUri.PathAndQuery,
                        endpoint.Username,
                        endpoint.Password,
                        nonceCount: attempt + 1);

                    if (!string.IsNullOrWhiteSpace(digest))
                    {
                        resp.Dispose();
                        authValue = digest;
                        triedDigest = true;
                        continue;
                    }
                }
            }

            return resp;
        }

        if (sawUnauthorized)
            throw new UnauthorizedAccessException("iCatch / DVR 認證失敗 (HTTP 401)，已停止自動重試以避免主機鎖定帳號。");

        throw new HttpRequestException("認證或重導向次數過多。");
    }

    private static string? ExtractBoundary(MediaTypeHeaderValue? contentType)
    {
        if (contentType is null)
            return null;

        foreach (var p in contentType.Parameters)
        {
            if (string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(p.Value))
            {
                return p.Value.Trim().Trim('"');
            }
        }

        return null;
    }

    public ValueTask DisposeAsync()
    {
        _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
