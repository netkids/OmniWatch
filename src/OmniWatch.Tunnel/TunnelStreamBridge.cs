using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace OmniWatch.Tunnel;

/// <summary>
/// Client-side local TCP loopback listener (127.0.0.1:&lt;ephemeralPort&gt;) that multiplexes
/// incoming TCP connections from OmniWatch protocol clients over an <see cref="ITunnelMuxTransport"/>.
/// </summary>
public sealed class TunnelClientMux : IAsyncDisposable
{
    private readonly ITunnelMuxTransport _transport;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<ushort, ActiveStream> _streams = new();
    private readonly ConcurrentDictionary<string, LocalPortForward> _forwards = new(StringComparer.OrdinalIgnoreCase);
    private int _nextStreamId;
    private int _disposed;

    private sealed class ActiveStream : IDisposable
    {
        public required TcpClient Tcp { get; init; }
        public required NetworkStream NetStream { get; init; }
        public required TaskCompletionSource<string?> OpenTcs { get; init; }
        public required Channel<byte[]> OutboundToLocal { get; init; }
        public CancellationTokenSource Cts { get; } = new();
        private int _closed;

        public bool MarkClosed() => Interlocked.Exchange(ref _closed, 1) == 0;

        public void Dispose()
        {
            OutboundToLocal.Writer.TryComplete();
            try { Cts.Cancel(); } catch { }
            try { Tcp.Dispose(); } catch { }
            Cts.Dispose();
        }
    }

    private sealed class LocalPortForward : IAsyncDisposable
    {
        public required TcpListener Listener { get; init; }
        public required int LocalPort { get; init; }
        public required Task AcceptTask { get; init; }

        public async ValueTask DisposeAsync()
        {
            try { Listener.Stop(); } catch { }
            try { await AcceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
    }

    public TunnelClientMux(ITunnelMuxTransport transport)
    {
        _transport = transport;
        _transport.FrameReceived += OnFrameReceived;
        _transport.Disconnected += _ => CloseAllStreams();
    }

    public int GetOrCreateForwardPort(string targetHost, int targetPort)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var key = $"{targetHost.Trim()}:{targetPort}";
        var fwd = _forwards.GetOrAdd(key, _ =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(32);
            int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var task = Task.Run(() => AcceptLoopAsync(listener, targetHost.Trim(), targetPort, _cts.Token));
            return new LocalPortForward { Listener = listener, LocalPort = localPort, AcceptTask = task };
        });
        return fwd.LocalPort;
    }

    private async Task AcceptLoopAsync(TcpListener listener, string targetHost, int targetPort, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcp.NoDelay = true;
                _ = Task.Run(() => HandleAcceptedTcpAsync(tcp, targetHost, targetPort, ct), CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task HandleAcceptedTcpAsync(TcpClient tcp, string targetHost, int targetPort, CancellationToken ct)
    {
        ushort streamId = AllocateStreamId();
        var stream = new ActiveStream
        {
            Tcp = tcp,
            NetStream = tcp.GetStream(),
            OpenTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously),
            OutboundToLocal = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(512)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            })
        };

        _streams[streamId] = stream;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stream.Cts.Token);
            using var openTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            openTimeout.CancelAfter(TimeSpan.FromSeconds(8));

            await _transport.SendFrameAsync(TunnelStreamFrame.CreateOpen(streamId, targetHost, targetPort), openTimeout.Token)
                .ConfigureAwait(false);

            var openErr = await stream.OpenTcs.Task.WaitAsync(openTimeout.Token).ConfigureAwait(false);
            if (openErr is not null)
                return;

            var writeTask = DrainToLocalTcpAsync(stream, linked.Token);
            var readTask = PumpFromLocalTcpAsync(streamId, stream, linked.Token);
            await Task.WhenAny(writeTask, readTask).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            await CloseStreamAsync(streamId, notifyPeer: true).ConfigureAwait(false);
        }
    }

    private async Task PumpFromLocalTcpAsync(ushort streamId, ActiveStream stream, CancellationToken ct)
    {
        int chunkSize = Math.Max(512, _transport.MaxPayloadBytes);
        var buf = new byte[chunkSize];
        while (!ct.IsCancellationRequested)
        {
            int n = await stream.NetStream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;

            var copy = new byte[n];
            Buffer.BlockCopy(buf, 0, copy, 0, n);
            await _transport.SendFrameAsync(TunnelStreamFrame.CreateData(streamId, copy), ct).ConfigureAwait(false);
        }
    }

    private static async Task DrainToLocalTcpAsync(ActiveStream stream, CancellationToken ct)
    {
        await foreach (var chunk in stream.OutboundToLocal.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (chunk.Length > 0)
                await stream.NetStream.WriteAsync(chunk, ct).ConfigureAwait(false);
        }
    }

    private void OnFrameReceived(TunnelStreamFrame frame)
    {
        if (!_streams.TryGetValue(frame.StreamId, out var stream))
            return;

        switch (frame.Command)
        {
            case TunnelStreamCommand.OpenOk:
                stream.OpenTcs.TrySetResult(null);
                break;

            case TunnelStreamCommand.OpenFail:
                var err = frame.Payload.Length > 0 ? Encoding.UTF8.GetString(frame.Payload) : "遠端連線失敗";
                stream.OpenTcs.TrySetResult(err);
                break;

            case TunnelStreamCommand.Data:
                if (frame.Payload.Length > 0 && !stream.OutboundToLocal.Writer.TryWrite(frame.Payload))
                {
                    // Backpressure: spin-wait asynchronously without blocking transport receive loop
                    _ = stream.OutboundToLocal.Writer.WriteAsync(frame.Payload, stream.Cts.Token);
                }
                break;

            case TunnelStreamCommand.Close:
                stream.OpenTcs.TrySetResult("對端已關閉連線");
                _ = CloseStreamAsync(frame.StreamId, notifyPeer: false);
                break;
        }
    }

    private async Task CloseStreamAsync(ushort streamId, bool notifyPeer)
    {
        if (!_streams.TryRemove(streamId, out var stream) || !stream.MarkClosed())
            return;

        stream.Dispose();
        if (notifyPeer && _disposed == 0)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await _transport.SendFrameAsync(TunnelStreamFrame.CreateClose(streamId), cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private void CloseAllStreams()
    {
        foreach (var id in _streams.Keys.ToArray())
        {
            if (_streams.TryRemove(id, out var s))
                s.Dispose();
        }
    }

    private ushort AllocateStreamId()
    {
        while (true)
        {
            int next = Interlocked.Increment(ref _nextStreamId);
            ushort id = (ushort)((next % 65000) + 1);
            if (!_streams.ContainsKey(id))
                return id;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _transport.FrameReceived -= OnFrameReceived;
        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        foreach (var fwd in _forwards.Values)
            await fwd.DisposeAsync().ConfigureAwait(false);
        _forwards.Clear();
        CloseAllStreams();
        _cts.Dispose();
    }
}

/// <summary>
/// Agent-side stream multiplexer that accepts TunnelStreamCommand.Open requests from remote OmniWatch
/// clients, enforces the local target allowlist policy, and bridges TCP streams to local DVRs/NVRs.
/// </summary>
public sealed class TunnelAgentMux : IAsyncDisposable
{
    private readonly ITunnelMuxTransport _transport;
    private readonly Func<string, int, bool> _isTargetAllowed;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<ushort, AgentStream> _streams = new();
    private int _disposed;

    private sealed class AgentStream : IDisposable
    {
        public required TcpClient Tcp { get; init; }
        public required NetworkStream NetStream { get; init; }
        public required Channel<byte[]> OutboundToTarget { get; init; }
        public CancellationTokenSource Cts { get; } = new();
        private int _closed;

        public bool MarkClosed() => Interlocked.Exchange(ref _closed, 1) == 0;

        public void Dispose()
        {
            OutboundToTarget.Writer.TryComplete();
            try { Cts.Cancel(); } catch { }
            try { Tcp.Dispose(); } catch { }
            Cts.Dispose();
        }
    }

    public TunnelAgentMux(
        ITunnelMuxTransport transport,
        Func<string, int, bool> isTargetAllowed,
        Action<string>? log = null)
    {
        _transport = transport;
        _isTargetAllowed = isTargetAllowed;
        _log = log;
        _transport.FrameReceived += OnFrameReceived;
        _transport.Disconnected += _ => CloseAllStreams();
    }

    private void OnFrameReceived(TunnelStreamFrame frame)
    {
        switch (frame.Command)
        {
            case TunnelStreamCommand.Open:
                _ = Task.Run(() => HandleOpenAsync(frame.StreamId, frame.Payload), CancellationToken.None);
                break;

            case TunnelStreamCommand.Data:
                if (_streams.TryGetValue(frame.StreamId, out var s) && frame.Payload.Length > 0)
                {
                    if (!s.OutboundToTarget.Writer.TryWrite(frame.Payload))
                        _ = s.OutboundToTarget.Writer.WriteAsync(frame.Payload, s.Cts.Token);
                }
                break;

            case TunnelStreamCommand.Close:
                _ = CloseStreamAsync(frame.StreamId, notifyPeer: false);
                break;
        }
    }

    private async Task HandleOpenAsync(ushort streamId, byte[] targetBytes)
    {
        var raw = Encoding.UTF8.GetString(targetBytes).Trim();
        int colon = raw.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(raw[(colon + 1)..], out int port) || port is < 1 or > 65535)
        {
            await SafeSendAsync(TunnelStreamFrame.CreateOpenFail(streamId, "目標格式錯誤")).ConfigureAwait(false);
            return;
        }

        var host = raw[..colon].Trim();
        if (!_isTargetAllowed(host, port))
        {
            _log?.Invoke($"[拒絕連線] 目標 {host}:{port} 不在代理白名單內");
            await SafeSendAsync(TunnelStreamFrame.CreateOpenFail(streamId, $"代理未允許存取目標 {host}:{port}")).ConfigureAwait(false);
            return;
        }

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            connectCts.CancelAfter(TimeSpan.FromSeconds(6));
            await tcp.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            _log?.Invoke($"[連線目標失敗] {host}:{port} -> {ex.Message}");
            await SafeSendAsync(TunnelStreamFrame.CreateOpenFail(streamId, $"無法連至現場設備 {host}:{port}：{ex.Message}")).ConfigureAwait(false);
            return;
        }

        var stream = new AgentStream
        {
            Tcp = tcp,
            NetStream = tcp.GetStream(),
            OutboundToTarget = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(512)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            })
        };

        _streams[streamId] = stream;
        _log?.Invoke($"[開啟串流 #{streamId}] -> {host}:{port} ({_transport.TransportSummary})");

        try
        {
            await SafeSendAsync(TunnelStreamFrame.CreateOpenOk(streamId)).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, stream.Cts.Token);
            var writeTask = DrainToTargetAsync(stream, linked.Token);
            var readTask = PumpFromTargetAsync(streamId, stream, linked.Token);
            await Task.WhenAny(writeTask, readTask).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            await CloseStreamAsync(streamId, notifyPeer: true).ConfigureAwait(false);
        }
    }

    private async Task PumpFromTargetAsync(ushort streamId, AgentStream stream, CancellationToken ct)
    {
        int chunkSize = Math.Max(512, _transport.MaxPayloadBytes);
        var buf = new byte[chunkSize];
        while (!ct.IsCancellationRequested)
        {
            int n = await stream.NetStream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;

            var copy = new byte[n];
            Buffer.BlockCopy(buf, 0, copy, 0, n);
            await _transport.SendFrameAsync(TunnelStreamFrame.CreateData(streamId, copy), ct).ConfigureAwait(false);
        }
    }

    private static async Task DrainToTargetAsync(AgentStream stream, CancellationToken ct)
    {
        await foreach (var chunk in stream.OutboundToTarget.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (chunk.Length > 0)
                await stream.NetStream.WriteAsync(chunk, ct).ConfigureAwait(false);
        }
    }

    private async Task SafeSendAsync(TunnelStreamFrame frame)
    {
        if (_disposed != 0) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _transport.SendFrameAsync(frame, cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task CloseStreamAsync(ushort streamId, bool notifyPeer)
    {
        if (!_streams.TryRemove(streamId, out var stream) || !stream.MarkClosed())
            return;

        stream.Dispose();
        if (notifyPeer)
            await SafeSendAsync(TunnelStreamFrame.CreateClose(streamId)).ConfigureAwait(false);
    }

    private void CloseAllStreams()
    {
        foreach (var id in _streams.Keys.ToArray())
        {
            if (_streams.TryRemove(id, out var s))
                s.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _transport.FrameReceived -= OnFrameReceived;
        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        CloseAllStreams();
        _cts.Dispose();
    }
}
