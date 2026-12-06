using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace OmniWatch.Tunnel;

/// <summary>
/// End-to-end encrypted, reliable, ordered multiplexed transport over a direct hole-punched UDP socket.
/// Features: 1150-byte MTU (no IP fragmentation), sliding window ARQ (256 packets in flight ~300KB),
/// fast retransmission (45ms RTO), cumulative ACKs, and 10s NAT pinhole keep-alive.
/// </summary>
public sealed class ReliableUdpP2pTransport : ITunnelMuxTransport
{
    private const byte PktData = 0x10;
    private const byte PktAck = 0x11;
    private const byte PktKeepAlive = 0x12;
    private const int WindowSize = 256;
    private const int InitialRtoMs = 45;
    private const int MaxRtoMs = 450;
    private const int DeadPeerTimeoutMs = 30_000;

    private readonly UdpClient _udp;
    private IPEndPoint _remoteEp;
    private readonly byte[] _sessionKey;
    private readonly byte _sendDir;
    private readonly byte _recvDir;

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _windowSem = new(WindowSize, WindowSize);
    private readonly ConcurrentDictionary<uint, PendingPacket> _unacked = new();
    private readonly SortedDictionary<uint, byte[]> _reorderBuf = new();
    private readonly Lock _rxLock = new();

    private long _txCryptoCounter = 1000; // Start above hole-punching counters
    private uint _nextSendSeq;
    private uint _highestAckedByPeer;
    private uint _expectedRecvSeq = 1;
    private bool _ackDirty;
    private long _lastRxTicks = Environment.TickCount64;
    private int _disposed;

    private readonly Task _recvTask;
    private readonly Task _timerTask;

    public bool IsDirectP2p => true;
    public string TransportSummary => $"P2P 直連 (UDP {_remoteEp})";
    public int MaxPayloadBytes => 1150;

    public event Action<TunnelStreamFrame>? FrameReceived;
    public event Action<string>? Disconnected;

    private sealed class PendingPacket
    {
        public required uint Seq { get; init; }
        public required byte[] PlainBody { get; init; }
        public long LastSentTick;
        public int Retries;
    }

    public ReliableUdpP2pTransport(
        UdpClient udp,
        IPEndPoint remoteEndPoint,
        byte[] sessionKey,
        byte sendDirection,
        byte recvDirection)
    {
        _udp = udp;
        _remoteEp = remoteEndPoint;
        _sessionKey = sessionKey;
        _sendDir = sendDirection;
        _recvDir = recvDirection;

        _recvTask = Task.Run(ReceiveLoopAsync);
        _timerTask = Task.Run(TimerLoopAsync);
    }

    public async Task SendFrameAsync(TunnelStreamFrame frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        await _windowSem.WaitAsync(linked.Token).ConfigureAwait(false);

        uint seq = Interlocked.Increment(ref _nextSendSeq);
        var frameBytes = frame.Serialize();
        var plain = new byte[9 + frameBytes.Length];
        plain[0] = PktData;
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(1, 4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(5, 4), Volatile.Read(ref _expectedRecvSeq) - 1);
        Buffer.BlockCopy(frameBytes, 0, plain, 9, frameBytes.Length);

        var pending = new PendingPacket
        {
            Seq = seq,
            PlainBody = plain,
            LastSentTick = Environment.TickCount64,
            Retries = 0
        };
        _unacked[seq] = pending;

        await SendEncryptedAsync(plain, linked.Token).ConfigureAwait(false);
    }

    private async Task SendEncryptedAsync(byte[] plain, CancellationToken ct)
    {
        ulong ctr = (ulong)Interlocked.Increment(ref _txCryptoCounter);
        var wire = TunnelCrypto.Encrypt(_sessionKey, _sendDir, ctr, plain);
        try
        {
            await _udp.SendAsync(wire, _remoteEp, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try
                {
                    res = await _udp.ReceiveAsync(token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    continue;
                }

                if (!TunnelCrypto.TryDecrypt(_sessionKey, _recvDir, res.Buffer, out var plain) || plain.Length < 1)
                    continue;

                Volatile.Write(ref _lastRxTicks, Environment.TickCount64);
                _remoteEp = res.RemoteEndPoint; // Follow NAT port roaming seamlessly

                byte kind = plain[0];
                if (kind == PktData && plain.Length >= 9)
                {
                    uint seq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(1, 4));
                    uint peerAck = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(5, 4));
                    ProcessPeerAck(peerAck);

                    var frameSlice = new byte[plain.Length - 9];
                    Buffer.BlockCopy(plain, 9, frameSlice, 0, frameSlice.Length);
                    DeliverInOrder(seq, frameSlice);
                }
                else if (kind == PktAck && plain.Length >= 5)
                {
                    uint peerAck = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(1, 4));
                    ProcessPeerAck(peerAck);
                }
                else if (kind == PktKeepAlive)
                {
                    // Respond with ACK so peer resets dead-peer timer too
                    _ackDirty = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Disconnected?.Invoke($"UDP 通道中斷：{ex.Message}");
        }
    }

    private void DeliverInOrder(uint seq, byte[] rawFrame)
    {
        List<byte[]>? ready = null;
        lock (_rxLock)
        {
            _ackDirty = true;
            if (seq < _expectedRecvSeq)
                return; // Duplicate

            if (seq == _expectedRecvSeq)
            {
                ready = [rawFrame];
                _expectedRecvSeq++;
                while (_reorderBuf.Remove(_expectedRecvSeq, out var buffered))
                {
                    ready.Add(buffered);
                    _expectedRecvSeq++;
                }
            }
            else if (_reorderBuf.Count < WindowSize * 2)
            {
                _reorderBuf[seq] = rawFrame;
            }
        }

        if (ready is not null)
        {
            foreach (var item in ready)
            {
                if (TunnelStreamFrame.TryDeserialize(item, out var frame))
                {
                    try { FrameReceived?.Invoke(frame); } catch { }
                }
            }
        }
    }

    private void ProcessPeerAck(uint ackSeq)
    {
        if (ackSeq <= _highestAckedByPeer)
            return;

        uint prev = _highestAckedByPeer;
        _highestAckedByPeer = ackSeq;

        int released = 0;
        for (uint s = prev + 1; s <= ackSeq; s++)
        {
            if (_unacked.TryRemove(s, out _))
                released++;
        }
        if (released > 0)
            _windowSem.Release(released);
    }

    private async Task TimerLoopAsync()
    {
        var token = _cts.Token;
        long lastKeepAliveTick = Environment.TickCount64;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(15, token).ConfigureAwait(false);
                long now = Environment.TickCount64;

                // 1. Dead-peer watchdog
                if (now - Volatile.Read(ref _lastRxTicks) > DeadPeerTimeoutMs)
                {
                    Disconnected?.Invoke("P2P 對端逾時無回應（超過 30 秒）");
                    await _cts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                // 2. Send delayed cumulative ACK
                if (_ackDirty)
                {
                    _ackDirty = false;
                    var ackBuf = new byte[5];
                    ackBuf[0] = PktAck;
                    BinaryPrimitives.WriteUInt32BigEndian(ackBuf.AsSpan(1, 4), Volatile.Read(ref _expectedRecvSeq) - 1);
                    await SendEncryptedAsync(ackBuf, token).ConfigureAwait(false);
                }

                // 3. Retransmit timed-out unacked packets (oldest first)
                if (!_unacked.IsEmpty)
                {
                    int burst = 0;
                    foreach (var kv in _unacked)
                    {
                        var pkt = kv.Value;
                        int rto = Math.Min(InitialRtoMs * (1 << Math.Min(pkt.Retries, 4)), MaxRtoMs);
                        if (now - pkt.LastSentTick >= rto)
                        {
                            pkt.LastSentTick = now;
                            pkt.Retries++;
                            // Refresh piggybacked ACK inside retransmitted packet
                            BinaryPrimitives.WriteUInt32BigEndian(pkt.PlainBody.AsSpan(5, 4), Volatile.Read(ref _expectedRecvSeq) - 1);
                            await SendEncryptedAsync(pkt.PlainBody, token).ConfigureAwait(false);
                            if (++burst >= 24) break;
                        }
                    }
                }

                // 4. NAT pinhole keep-alive every 8 seconds
                if (now - lastKeepAliveTick >= 8_000)
                {
                    lastKeepAliveTick = now;
                    await SendEncryptedAsync([PktKeepAlive], token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        try { _udp.Dispose(); } catch { }
        try { await Task.WhenAll(_recvTask, _timerTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        _windowSem.Dispose();
        _cts.Dispose();
    }
}
