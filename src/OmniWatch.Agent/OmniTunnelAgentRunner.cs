using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OmniWatch.Tunnel;

namespace OmniWatch.Agent;

public sealed class AgentConfig
{
    public string SignalUrl { get; set; } = string.Empty;
    public string SiteCode { get; set; } = string.Empty;
    public string SiteSecret { get; set; } = string.Empty;
    public bool AllowPrivateLan { get; set; } = true;
    public bool AllowRelayFallback { get; set; } = false;
    public List<string> AllowedTargets { get; set; } = [];
    public List<string> StunServers { get; set; } = [];
}

/// <summary>
/// Headless cross-platform OmniWatch field agent (Windows / Linux / Raspberry Pi / ARM64 / Docker).
/// Maintains a zero-cost hibernated WebSocket to Cloudflare DO, performs direct UDP hole-punching
/// with remote OmniWatch clients, and bridges encrypted multiplexed TCP streams to local DVRs/NVRs.
/// </summary>
public sealed class OmniTunnelAgentRunner : IAsyncDisposable
{
    private readonly AgentConfig _config;
    private readonly Action<string> _log;
    private readonly List<(string Host, int Port)>? _customStun;
    private readonly ConcurrentDictionary<string, AgentPeerSession> _sessionsById = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, AgentPeerSession> _sessionsBySid = new();
    private readonly SemaphoreSlim _wsSendLock = new(1, 1);

    private sealed class AgentPeerSession : IAsyncDisposable
    {
        public required string SessionId { get; init; }
        public required uint SessionNumericId { get; init; }
        public required byte[] SessionKey { get; init; }
        public UdpClient? PendingUdp;
        public CancellationTokenSource PunchCts { get; } = new();
        public WebSocketRelayTransport? RelayTransport;
        public ITunnelMuxTransport? ActiveTransport;
        public TunnelAgentMux? ActiveMux;
        public int Activated;

        public async ValueTask DisposeAsync()
        {
            try { await PunchCts.CancelAsync().ConfigureAwait(false); } catch { }
            if (ActiveMux is not null)
                await ActiveMux.DisposeAsync().ConfigureAwait(false);
            if (ActiveTransport is not null)
                await ActiveTransport.DisposeAsync().ConfigureAwait(false);
            else
                PendingUdp?.Dispose();
            PunchCts.Dispose();
        }
    }

    public OmniTunnelAgentRunner(AgentConfig config, Action<string>? log = null)
    {
        _config = config;
        _log = log ?? (msg => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}"));

        if (config.StunServers.Count > 0)
        {
            var list = new List<(string, int)>();
            foreach (var s in config.StunServers)
            {
                var idx = s.LastIndexOf(':');
                if (idx > 0 && int.TryParse(s[(idx + 1)..], out int p))
                    list.Add((s[..idx].Trim(), p));
            }
            if (list.Count > 0) _customStun = list;
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var baseUrl = OmniTunnelClientSession.NormalizeWebSocketUrl(_config.SignalUrl);
        var siteCode = _config.SiteCode.Trim().ToUpperInvariant();
        var authHash = TunnelCrypto.ComputeAuthHash(siteCode, _config.SiteSecret);
        var wsUri = new Uri($"{baseUrl}/ws?site={Uri.EscapeDataString(siteCode)}&role=agent&token={authHash}");

        int backoffMs = 1000;
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
            try
            {
                _log($"連線至信令伺服器 {baseUrl}（案場碼：{siteCode}）...");
                using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connCts.CancelAfter(TimeSpan.FromSeconds(12));
                    await ws.ConnectAsync(wsUri, connCts.Token).ConfigureAwait(false);
                }

                backoffMs = 1000;
                _log($"✅ 案場代理已上線：{siteCode}（待機休眠模式，等待 OmniWatch 連線）");

                await RunConnectedLoopAsync(ws, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"⚠ 信令連線中斷：{ex.Message}，{backoffMs / 1000.0:F0} 秒後重連...");
            }

            await CleanupRelayOnlySessionsAsync().ConfigureAwait(false);

            try
            {
                await Task.Delay(backoffMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            backoffMs = Math.Min(backoffMs * 2, 15_000);
        }
    }

    private async Task RunConnectedLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pingTask = Task.Run(async () =>
        {
            // Plain text "ping" is handled by Cloudflare DO setWebSocketAutoResponse without waking DO!
            var pingBytes = Encoding.UTF8.GetBytes("ping");
            while (!loopCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(25), loopCts.Token).ConfigureAwait(false);
                    await _wsSendLock.WaitAsync(loopCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (ws.State == WebSocketState.Open)
                            await ws.SendAsync(pingBytes, WebSocketMessageType.Text, true, loopCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _wsSendLock.Release();
                    }
                }
                catch
                {
                    break;
                }
            }
        }, CancellationToken.None);

        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                        return;
                    if (res.Count > 0)
                        ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Binary && ms.Length > 4)
                {
                    var arr = ms.ToArray();
                    uint sid = BinaryPrimitives.ReadUInt32BigEndian(arr.AsSpan(0, 4));
                    if (_sessionsBySid.TryGetValue(sid, out var peer) && peer.RelayTransport is not null)
                    {
                        peer.RelayTransport.HandleIncomingEncryptedPayload(arr.AsSpan(4));
                    }
                }
                else if (res.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                {
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    if (text == "pong") continue;
                    _ = Task.Run(() => HandleSignalTextAsync(ws, text, ct), CancellationToken.None);
                }
            }
        }
        finally
        {
            loopCts.Cancel();
            try { await pingTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleSignalTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var msgType = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(msgType) || msgType is "welcome" or "pong")
                return;

            var sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() ?? "" : "";

            if (msgType == "offer" && !string.IsNullOrWhiteSpace(sessionId))
            {
                uint sid = root.TryGetProperty("sessionNumericId", out var numProp) ? numProp.GetUInt32() : 0u;
                string clientNonce = root.TryGetProperty("clientNonce", out var cn) ? cn.GetString() ?? "" : "";
                bool forceRelay = root.TryGetProperty("forceRelay", out var fr) && fr.GetBoolean();
                var remoteCandidates = new List<string>();
                if (root.TryGetProperty("candidates", out var candEl) && candEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in candEl.EnumerateArray())
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) remoteCandidates.Add(s);
                    }
                }

                await HandleOfferAsync(ws, sessionId, sid, clientNonce, remoteCandidates, forceRelay, ct).ConfigureAwait(false);
            }
            else if (msgType == "use_relay" && _sessionsById.TryGetValue(sessionId, out var relayPeer))
            {
                if (!_config.AllowRelayFallback)
                {
                    _log($"🚫 [拒絕備援中繼 {sessionId}] 本代理已設為僅允許 P2P 直連 (AllowRelayFallback=false)");
                    await SendTextAsync(ws, JsonSerializer.Serialize(new
                    {
                        type = "error",
                        sessionId,
                        code = "RELAY_DISABLED",
                        message = "案場代理已禁止 DO 備援中繼（僅允許 P2P 直連）"
                    }), ct).ConfigureAwait(false);
                    await RemoveSessionAsync(sessionId).ConfigureAwait(false);
                }
                else
                {
                    ActivateFallbackRelay(ws, relayPeer);
                }
            }
            else if (msgType == "client_disconnected" && _sessionsById.TryGetValue(sessionId, out var discPeer))
            {
                // If peer was running over DO relay (not direct UDP), close it immediately
                if (discPeer.RelayTransport is not null)
                    await RemoveSessionAsync(sessionId).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log($"[信令解析錯誤] {ex.Message}");
        }
    }

    private async Task HandleOfferAsync(
        ClientWebSocket ws,
        string sessionId,
        uint sessionNumericId,
        string clientNonce,
        List<string> remoteCandidates,
        bool forceRelay,
        CancellationToken ct)
    {
        var agentNonce = TunnelCrypto.GenerateNonceHex(16);
        var sessionKey = TunnelCrypto.DeriveSessionKey(_config.SiteSecret, clientNonce, agentNonce);

        UdpClient? udp = null;
        var localCandidates = new List<string>();
        if (!forceRelay)
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            OmniTunnelClientSession.TryDisableWindowsUdpConnReset(udp);
            localCandidates = await StunClient.GatherCandidatesAsync(udp, ct, _customStun, timeoutMs: 1600).ConfigureAwait(false);
        }

        var peer = new AgentPeerSession
        {
            SessionId = sessionId,
            SessionNumericId = sessionNumericId,
            SessionKey = sessionKey,
            PendingUdp = udp
        };

        _sessionsById[sessionId] = peer;
        if (sessionNumericId > 0)
            _sessionsBySid[sessionNumericId] = peer;

        var answerJson = JsonSerializer.Serialize(new
        {
            type = "answer",
            sessionId,
            agentNonce,
            candidates = localCandidates
        });
        await SendTextAsync(ws, answerJson, ct).ConfigureAwait(false);
        _log($"[收到連線請求 {sessionId}] 已回傳 {localCandidates.Count} 組候選位址，開始 P2P 打洞...");

        if (!forceRelay && udp is not null && remoteCandidates.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.PunchCts.Token);
                var directEp = await UdpHolePuncher.PunchAsync(
                    udp,
                    remoteCandidates,
                    sessionKey,
                    TunnelCrypto.DirectionAgentToClient,
                    TunnelCrypto.DirectionClientToAgent,
                    timeoutMs: 2800,
                    linked.Token).ConfigureAwait(false);

                if (directEp is not null && Interlocked.Exchange(ref peer.Activated, 1) == 0)
                {
                    peer.PendingUdp = null;
                    var p2p = new ReliableUdpP2pTransport(
                        udp,
                        directEp,
                        sessionKey,
                        TunnelCrypto.DirectionAgentToClient,
                        TunnelCrypto.DirectionClientToAgent);
                    p2p.Disconnected += reason =>
                    {
                        _log($"[P2P 結束 {sessionId}] {reason}");
                        _ = RemoveSessionAsync(sessionId);
                    };
                    peer.ActiveTransport = p2p;
                    peer.ActiveMux = new TunnelAgentMux(p2p, IsTargetAllowed, _log);
                    _log($"🟢 [P2P 打洞成功 {sessionId}] 已建立點對點直連 ({directEp}) — 0 DO 流量！");
                }
            }, CancellationToken.None);
        }
    }

    private void ActivateFallbackRelay(ClientWebSocket ws, AgentPeerSession peer)
    {
        if (Interlocked.Exchange(ref peer.Activated, 1) != 0)
            return;

        try { peer.PunchCts.Cancel(); } catch { }
        peer.PendingUdp?.Dispose();
        peer.PendingUdp = null;

        var relay = new WebSocketRelayTransport(
            ws,
            ownsWebSocket: false,
            peer.SessionNumericId,
            peer.SessionKey,
            TunnelCrypto.DirectionAgentToClient,
            TunnelCrypto.DirectionClientToAgent,
            _wsSendLock);
        peer.RelayTransport = relay;
        peer.ActiveTransport = relay;
        peer.ActiveMux = new TunnelAgentMux(relay, IsTargetAllowed, _log);
        _log($"🟡 [啟用備援中繼 {peer.SessionId}] NAT 限制阻擋 UDP 打洞，已切換為 E2EE DO 中繼模式");
    }

    private async Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await _wsSendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _wsSendLock.Release();
        }
    }

    private bool IsTargetAllowed(string host, int port)
    {
        if (_config.AllowedTargets.Count > 0)
        {
            foreach (var entry in _config.AllowedTargets)
            {
                var trimmed = entry.Trim();
                if (string.Equals(trimmed, $"{host}:{port}", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, host, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        if (!_config.AllowPrivateLan)
            return false;

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            var b = ip.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 10) return true;
                if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
            }
        }
        return false;
    }

    private async Task RemoveSessionAsync(string sessionId)
    {
        if (_sessionsById.TryRemove(sessionId, out var peer))
        {
            if (peer.SessionNumericId > 0)
                _sessionsBySid.TryRemove(peer.SessionNumericId, out _);
            await peer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task CleanupRelayOnlySessionsAsync()
    {
        foreach (var kv in _sessionsById.ToArray())
        {
            if (kv.Value.RelayTransport is not null || kv.Value.ActiveTransport is null)
                await RemoveSessionAsync(kv.Key).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _sessionsById.Keys.ToArray())
            await RemoveSessionAsync(id).ConfigureAwait(false);
        _wsSendLock.Dispose();
    }
}
