using System.Collections.Concurrent;

namespace OmniWatch.Tunnel;

/// <summary>
/// Reference-counted pool of active <see cref="OmniTunnelClientSession"/> connections keyed by
/// (SignalUrl, SiteCode, SiteSecret) so multiple DVRs/channels at the same remote site share ONE single P2P UDP tunnel.
/// </summary>
public static class OmniTunnelSessionPool
{
    internal sealed class PooledEntry
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public OmniTunnelClientSession? Session;
        public int RefCount;
    }

    private static readonly ConcurrentDictionary<string, PooledEntry> Entries = new(StringComparer.Ordinal);

    public sealed class Lease : IAsyncDisposable
    {
        private readonly string _key;
        private readonly PooledEntry _entry;
        private int _released;

        public OmniTunnelClientSession Session { get; }

        internal Lease(string key, PooledEntry entry, OmniTunnelClientSession session)
        {
            _key = key;
            _entry = entry;
            Session = session;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            await _entry.Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                _entry.RefCount = Math.Max(0, _entry.RefCount - 1);
                if (_entry.RefCount == 0 && _entry.Session is not null)
                {
                    var s = _entry.Session;
                    _entry.Session = null;
                    await s.DisposeAsync().ConfigureAwait(false);
                    Entries.TryRemove(_key, out _);
                }
            }
            finally
            {
                _entry.Lock.Release();
            }
        }
    }

    public static async Task<Lease> AcquireAsync(
        string signalUrl,
        string siteCode,
        string siteSecret,
        CancellationToken ct,
        bool directOnly = false)
    {
        var normUrl = OmniTunnelClientSession.NormalizeWebSocketUrl(signalUrl);
        var normSite = siteCode.Trim().ToUpperInvariant();
        var key = $"{normUrl}|{normSite}|{TunnelCrypto.ComputeAuthHash(normSite, siteSecret)}|{(directOnly ? "D" : "R")}";

        var entry = Entries.GetOrAdd(key, _ => new PooledEntry());
        await entry.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (entry.Session is null || !entry.Session.IsAlive)
            {
                if (entry.Session is not null)
                {
                    try { await entry.Session.DisposeAsync().ConfigureAwait(false); } catch { }
                    entry.Session = null;
                }

                entry.Session = await OmniTunnelClientSession.ConnectAsync(
                    normUrl, normSite, siteSecret, ct, directOnly: directOnly)
                    .ConfigureAwait(false);
            }

            entry.RefCount++;
            return new Lease(key, entry, entry.Session);
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    public static async Task ShutdownAllAsync()
    {
        foreach (var kv in Entries.ToArray())
        {
            if (Entries.TryRemove(kv.Key, out var entry))
            {
                await entry.Lock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (entry.Session is not null)
                    {
                        await entry.Session.DisposeAsync().ConfigureAwait(false);
                        entry.Session = null;
                    }
                }
                finally
                {
                    entry.Lock.Release();
                }
            }
        }
    }
}
