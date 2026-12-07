using System.Net;
using System.Net.Sockets;

namespace OmniWatch.Protocols.Tutk;

/// <summary>
/// Active lease on a shared TUTK P2P Tunnel port mapping (127.0.0.1:LocalPort -&gt; remote DVR HTTP port).
/// Disposing releases the reference; when the last stream using this device closes, the tunnel tears down cleanly.
/// </summary>
public sealed class TutkTunnelLease : IAsyncDisposable
{
    private readonly Action _onRelease;
    private int _disposed;

    public string Uid { get; }
    public int LocalPort { get; }
    public int RemotePort { get; }

    internal TutkTunnelLease(string uid, int localPort, int remotePort, Action onRelease)
    {
        Uid = uid;
        LocalPort = localPort;
        RemotePort = remotePort;
        _onRelease = onRelease;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _onRelease();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Thread-safe reference-counted connection pool for TUTK P2PTunnel sessions.
/// Shares a single P2P hole-punching session + local port mapping across concurrent streams
/// (e.g. SubStream + MainStream + Remote AI Scanner) targeting the same 20-char DVR UID.
/// </summary>
public static class TutkTunnelSessionPool
{
    private sealed class TunnelEntry
    {
        public required string Key { get; init; }
        public required string Uid { get; init; }
        public required int SessionId { get; init; }
        public required int MappingIndex { get; init; }
        public required int LocalPort { get; init; }
        public required int RemotePort { get; init; }
        public int RefCount;
    }

    private static readonly SemaphoreSlim PoolGate = new(1, 1);
    private static readonly Dictionary<string, TunnelEntry> ActiveTunnels = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<TutkTunnelLease> AcquireAsync(
        string uid,
        int remotePort,
        string username,
        string password,
        CancellationToken ct)
    {
        var cleanUid = NormalizeUid(uid);
        ushort targetPort = (ushort)Math.Clamp(remotePort > 0 ? remotePort : 80, 1, 65535);
        var key = $"{cleanUid}:{targetPort}:{username}";

        await PoolGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ActiveTunnels.TryGetValue(key, out var existing))
            {
                existing.RefCount++;
                return new TutkTunnelLease(cleanUid, existing.LocalPort, existing.RemotePort, () => Release(key, existing));
            }

            // Connect & map off the UI thread (P2P hole-punching can take 1-5 seconds)
            var entry = await Task.Run(() => CreateTunnelEntry(key, cleanUid, targetPort, username, password), ct)
                .ConfigureAwait(false);

            entry.RefCount = 1;
            ActiveTunnels[key] = entry;
            return new TutkTunnelLease(cleanUid, entry.LocalPort, entry.RemotePort, () => Release(key, entry));
        }
        finally
        {
            PoolGate.Release();
        }
    }

    /// <summary>
    /// Invalidates a broken tunnel immediately (e.g. after HTTP socket failure) so the next retry re-punches cleanly.
    /// </summary>
    public static void Invalidate(string uid, int remotePort, string username)
    {
        var cleanUid = NormalizeUid(uid);
        ushort targetPort = (ushort)Math.Clamp(remotePort > 0 ? remotePort : 80, 1, 65535);
        var key = $"{cleanUid}:{targetPort}:{username}";

        PoolGate.Wait();
        try
        {
            if (ActiveTunnels.Remove(key, out var entry))
                TearDownEntry(entry);
        }
        finally
        {
            PoolGate.Release();
        }
    }

    public static void ShutdownAll()
    {
        PoolGate.Wait();
        try
        {
            foreach (var entry in ActiveTunnels.Values)
                TearDownEntry(entry);
            ActiveTunnels.Clear();
        }
        finally
        {
            PoolGate.Release();
        }
    }

    public static string NormalizeUid(string rawHost)
    {
        var s = (rawHost ?? string.Empty).Trim();
        if (s.StartsWith("tutk://", StringComparison.OrdinalIgnoreCase))
            s = s["tutk://".Length..];
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        return s.Trim().ToUpperInvariant();
    }

    private static TunnelEntry CreateTunnelEntry(
        string key,
        string uid,
        ushort remotePort,
        string username,
        string password)
    {
        if (!TutkNativeLibrary.EnsureInitialized(out var err))
            throw new NotSupportedException(err);

        int sid = TutkNativeLibrary.Connect(uid, username, password, out int deviceErr);
        if (sid < 0)
        {
            var msg = $"TUTK P2P 連線 {uid} 失敗：{TutkNativeLibrary.FormatError(sid)} (DeviceCB={deviceErr})";
            // Stop auto-retry immediately on explicit credential / permission / license rejections
            if (sid is -20012 or -20017 or -20005 or -20006)
                throw new UnauthorizedAccessException($"{msg} — 已停止自動重試以避免鎖定帳號");
            throw new IOException(msg);
        }

        ushort localPort = AllocateFreeLoopbackPort();
        int mappingIdx = TutkNativeLibrary.StartPortMapping(sid, localPort, remotePort);
        if (mappingIdx < 0)
        {
            TutkNativeLibrary.Disconnect(sid);
            throw new IOException(
                $"TUTK P2P 埠轉發失敗 (127.0.0.1:{localPort} -> :{remotePort})：{TutkNativeLibrary.FormatError(mappingIdx)}");
        }

        return new TunnelEntry
        {
            Key = key,
            Uid = uid,
            SessionId = sid,
            MappingIndex = mappingIdx,
            LocalPort = localPort,
            RemotePort = remotePort
        };
    }

    private static void Release(string key, TunnelEntry entry)
    {
        PoolGate.Wait();
        try
        {
            entry.RefCount--;
            if (entry.RefCount <= 0 &&
                ActiveTunnels.TryGetValue(key, out var current) &&
                ReferenceEquals(current, entry))
            {
                ActiveTunnels.Remove(key);
                TearDownEntry(entry);
            }
        }
        finally
        {
            PoolGate.Release();
        }
    }

    private static void TearDownEntry(TunnelEntry entry)
    {
        TutkNativeLibrary.StopPortMapping(entry.MappingIndex);
        TutkNativeLibrary.Disconnect(entry.SessionId);
    }

    private static ushort AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return (ushort)port;
    }
}
