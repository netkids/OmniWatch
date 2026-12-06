using System.Buffers.Binary;
using System.Net.WebSockets;

namespace OmniWatch.Tunnel;

/// <summary>
/// Automatic end-to-end encrypted fallback transport over Cloudflare Durable Object WebSocket binary frames.
/// Only engaged when strict Symmetric NAT blocks direct UDP hole-punching.
/// Wire format: [4-byte big-endian sessionNumericId][AES-256-GCM ciphertext of TunnelStreamFrame].
/// </summary>
public sealed class WebSocketRelayTransport : ITunnelMuxTransport
{
    private readonly ClientWebSocket _ws;
    private readonly bool _ownsWebSocket;
    private readonly uint _sessionNumericId;
    private readonly byte[] _sessionKey;
    private readonly byte _sendDir;
    private readonly byte _recvDir;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private long _txCounter = 10_000;
    private int _disposed;
    private readonly Task? _recvTask;

    public bool IsDirectP2p => false;
    public string TransportSummary => "雲端備援中繼 (E2EE DO Relay)";
    public int MaxPayloadBytes => 24 * 1024; // Coalesce up to 24KB per WS frame to minimize DO message count

    public event Action<TunnelStreamFrame>? FrameReceived;
    public event Action<string>? Disconnected;

    /// <summary>
    /// Creates a fallback relay transport. Set <paramref name="ownsWebSocket"/> to true on the client side
    /// (dedicated WS per session) and false on the agent side (shared agent WS multiplexed by sessionNumericId).
    /// </summary>
    public WebSocketRelayTransport(
        ClientWebSocket ws,
        bool ownsWebSocket,
        uint sessionNumericId,
        byte[] sessionKey,
        byte sendDirection,
        byte recvDirection,
        SemaphoreSlim? sharedSendLock = null)
    {
        _ws = ws;
        _ownsWebSocket = ownsWebSocket;
        _sessionNumericId = sessionNumericId;
        _sessionKey = sessionKey;
        _sendDir = sendDirection;
        _recvDir = recvDirection;
        if (sharedSendLock is not null)
            _sendLock = sharedSendLock;

        if (_ownsWebSocket)
            _recvTask = Task.Run(ReceiveLoopAsync);
    }

    public async Task SendFrameAsync(TunnelStreamFrame frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        ulong ctr = (ulong)Interlocked.Increment(ref _txCounter);
        var plain = frame.Serialize();
        var enc = TunnelCrypto.Encrypt(_sessionKey, _sendDir, ctr, plain);
        var wire = new byte[4 + enc.Length];
        BinaryPrimitives.WriteUInt32BigEndian(wire.AsSpan(0, 4), _sessionNumericId);
        Buffer.BlockCopy(enc, 0, wire, 4, enc.Length);

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(wire, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Called by shared Agent WebSocket receiver when a binary packet arrives for this sessionNumericId.
    /// </summary>
    public void HandleIncomingEncryptedPayload(ReadOnlySpan<byte> encryptedPayload)
    {
        if (TunnelCrypto.TryDecrypt(_sessionKey, _recvDir, encryptedPayload, out var plain) &&
            TunnelStreamFrame.TryDeserialize(plain, out var frame))
        {
            try { FrameReceived?.Invoke(frame); } catch { }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var token = _cts.Token;
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();

        try
        {
            while (!token.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(buf, token).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        Disconnected?.Invoke("雲端備援中繼連線已關閉");
                        return;
                    }
                    if (res.Count > 0)
                        ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Binary && ms.Length > 4)
                {
                    var arr = ms.ToArray();
                    uint sid = BinaryPrimitives.ReadUInt32BigEndian(arr.AsSpan(0, 4));
                    if (sid == _sessionNumericId)
                        HandleIncomingEncryptedPayload(arr.AsSpan(4));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Disconnected?.Invoke($"雲端備援中繼中斷：{ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        if (_ownsWebSocket)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(400));
            }
            catch { }
            try { _ws.Dispose(); } catch { }
            if (_recvTask is not null)
                try { await _recvTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            _sendLock.Dispose();
        }
        _cts.Dispose();
    }
}
