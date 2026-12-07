using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OmniWatch.Tunnel;

/// <summary>
/// Client-side OmniTunnel session:
/// 1. Connects to Cloudflare Workers DO Signaling Room with SHA-256(siteCode:secret) auth hash.
/// 2. Gathers LAN + RFC 5389 STUN public UDP candidates on a fresh local socket.
/// 3. Exchanges offer/answer + nonces with the remote OmniWatch.Agent and derives an ephemeral E2EE AES-256-GCM key.
/// 4. Punches UDP directly (zero DO media traffic when successful!), or seamlessly falls back to E2EE DO WebSocket relay
///    within 2.5 seconds on strict Symmetric NAT / 4G networks.
/// 5. Exposes local loopback ports (127.0.0.1:&lt;port&gt;) so ANY OmniWatch protocol works transparently over P2P.
/// </summary>
public sealed class OmniTunnelClientSession : IAsyncDisposable
{
    private readonly ITunnelMuxTransport _transport;
    private readonly TunnelClientMux _mux;
    private volatile bool _isDead;

    public bool IsDirectP2p => _transport.IsDirectP2p;
    public string TransportSummary => _transport.TransportSummary;
    public bool IsAlive => !_isDead;

    private OmniTunnelClientSession(ITunnelMuxTransport transport)
    {
        _transport = transport;
        _transport.Disconnected += _ => _isDead = true;
        _mux = new TunnelClientMux(transport);
    }

    public int GetOrCreateLocalForwardPort(string targetHost, int targetPort)
    {
        if (_isDead)
            throw new IOException("OmniTunnel P2P 連線已中斷");
        return _mux.GetOrCreateForwardPort(targetHost, targetPort);
    }

    public static async Task<OmniTunnelClientSession> ConnectAsync(
        string signalBaseUrl,
        string siteCode,
        string siteSecret,
        CancellationToken ct,
        IReadOnlyList<(string Host, int Port)>? stunServers = null,
        int punchTimeoutMs = 2600,
        bool forceRelay = false,
        bool directOnly = false)
    {
        var normalizedBase = NormalizeWebSocketUrl(signalBaseUrl);
        var cleanSite = siteCode.Trim().ToUpperInvariant();
        var authHash = TunnelCrypto.ComputeAuthHash(cleanSite, siteSecret);
        var sessionId = TunnelCrypto.GenerateNonceHex(8);
        uint sessionNumericId = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)) | 1u;
        var clientNonce = TunnelCrypto.GenerateNonceHex(16);

        var wsUri = new Uri($"{normalizedBase}/ws?site={Uri.EscapeDataString(cleanSite)}&role=client&token={authHash}&session={sessionId}&sid={sessionNumericId}");

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        UdpClient? udp = null;

        try
        {
            using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connCts.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await ws.ConnectAsync(wsUri, connCts.Token).ConfigureAwait(false);
                }
                catch (WebSocketException ex) when (
                    ex.Message.Contains("401", StringComparison.Ordinal) ||
                    ex.Message.Contains("403", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(
                        "OmniTunnel 案場金鑰 (SiteSecret) 驗證失敗（HTTP 401/403），已停止自動重試。", ex);
                }
            }

            // Read welcome message
            _ = await ReadJsonAsync(ws, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

            // Gather LAN + STUN candidates on a bound IPv4 UDP socket
            var localCandidates = new List<string>();
            if (!forceRelay)
            {
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                TryDisableWindowsUdpConnReset(udp);
                localCandidates = await StunClient.GatherCandidatesAsync(udp, ct, stunServers, timeoutMs: 1600).ConfigureAwait(false);
            }

            // Send offer to Agent via Cloudflare DO
            var offerJson = JsonSerializer.Serialize(new
            {
                type = "offer",
                sessionId,
                sessionNumericId,
                clientNonce,
                candidates = localCandidates,
                forceRelay
            });
            await SendTextAsync(ws, offerJson, ct).ConfigureAwait(false);

            // Wait for Agent answer
            string agentNonce = string.Empty;
            var remoteCandidates = new List<string>();
            using (var ansCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                ansCts.CancelAfter(TimeSpan.FromSeconds(10));
                while (true)
                {
                    using var doc = await ReadJsonAsync(ws, TimeSpan.FromSeconds(10), ansCts.Token).ConfigureAwait(false);
                    var msgType = doc.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() : null;
                    if (msgType == "error")
                    {
                        var errMsg = doc.RootElement.TryGetProperty("message", out var mp) ? mp.GetString() : "案場代理無法回應";
                        if (!string.IsNullOrWhiteSpace(errMsg) && (
                            errMsg.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("金鑰", StringComparison.Ordinal)))
                        {
                            throw new UnauthorizedAccessException($"OmniTunnel 認證失敗：{errMsg}（已停止自動重試）");
                        }
                        throw new IOException($"OmniTunnel 握手失敗：{errMsg}");
                    }
                    if (msgType == "answer")
                    {
                        agentNonce = doc.RootElement.GetProperty("agentNonce").GetString() ?? "";
                        if (doc.RootElement.TryGetProperty("candidates", out var candEl) && candEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in candEl.EnumerateArray())
                            {
                                var s = c.GetString();
                                if (!string.IsNullOrWhiteSpace(s)) remoteCandidates.Add(s);
                            }
                        }
                        break;
                    }
                }
            }

            var sessionKey = TunnelCrypto.DeriveSessionKey(siteSecret, clientNonce, agentNonce);

            // Attempt direct UDP hole-punching first (zero Cloudflare DO traffic!)
            IPEndPoint? directRemote = null;
            if (!forceRelay && udp is not null && remoteCandidates.Count > 0)
            {
                directRemote = await UdpHolePuncher.PunchAsync(
                    udp,
                    remoteCandidates,
                    sessionKey,
                    TunnelCrypto.DirectionClientToAgent,
                    TunnelCrypto.DirectionAgentToClient,
                    punchTimeoutMs,
                    ct).ConfigureAwait(false);
            }

            if (directRemote is not null && udp is not null)
            {
                // P2P direct succeeded! Notify agent and close DO WebSocket so zero DO compute/traffic is used.
                try
                {
                    await SendTextAsync(ws, JsonSerializer.Serialize(new { type = "p2p_ok", sessionId }), ct).ConfigureAwait(false);
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "p2p-direct", CancellationToken.None)
                        .WaitAsync(TimeSpan.FromMilliseconds(400));
                }
                catch { }
                ws.Dispose();

                var p2pTransport = new ReliableUdpP2pTransport(
                    udp,
                    directRemote,
                    sessionKey,
                    TunnelCrypto.DirectionClientToAgent,
                    TunnelCrypto.DirectionAgentToClient);
                return new OmniTunnelClientSession(p2pTransport);
            }

            // UDP hole-punching blocked by strict Symmetric NAT
            udp?.Dispose();
            udp = null;

            if (directOnly)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "direct-only-failed", CancellationToken.None)
                        .WaitAsync(TimeSpan.FromMilliseconds(400));
                }
                catch { }
                ws.Dispose();
                throw new NotSupportedException(
                    $"OmniTunnel P2P 打洞失敗（案場 {cleanSite}）：已啟用「僅 P2P 直連」禁止走 DO 備援中繼，請確認雙方 NAT 環境或取消勾選僅直連。");
            }

            await SendTextAsync(ws, JsonSerializer.Serialize(new
            {
                type = "use_relay",
                sessionId,
                sessionNumericId
            }), ct).ConfigureAwait(false);

            var relayTransport = new WebSocketRelayTransport(
                ws,
                ownsWebSocket: true,
                sessionNumericId,
                sessionKey,
                TunnelCrypto.DirectionClientToAgent,
                TunnelCrypto.DirectionAgentToClient);
            return new OmniTunnelClientSession(relayTransport);
        }
        catch
        {
            udp?.Dispose();
            ws.Dispose();
            throw;
        }
    }

    public static string NormalizeWebSocketUrl(string raw)
    {
        var trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            trimmed = "wss://" + trimmed["https://".Length..];
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = "ws://" + trimmed["http://".Length..];
        else if (!trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) &&
                 !trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            trimmed = "wss://" + trimmed;

        if (trimmed.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^3];

        return trimmed;
    }

    public static void TryDisableWindowsUdpConnReset(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // SIO_UDP_CONNRESET = -1744830452: prevents ICMP Port Unreachable from throwing on ReceiveAsync
            const int SioUdpConnReset = -1744830452;
            udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch
        {
        }
    }

    private static Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private static async Task<JsonDocument> ReadJsonAsync(ClientWebSocket ws, TimeSpan timeout, CancellationToken ct)
    {
        using var tcs = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tcs.CancelAfter(timeout);

        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, tcs.Token).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close)
                    throw new IOException($"信令伺服器已關閉連線 ({res.CloseStatusDescription})");
                if (res.Count > 0)
                    ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            if (res.MessageType == WebSocketMessageType.Text)
            {
                var str = Encoding.UTF8.GetString(ms.ToArray());
                if (str == "pong") continue;
                return JsonDocument.Parse(str);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _isDead = true;
        await _mux.DisposeAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
    }
}
