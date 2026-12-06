using System.Collections.Concurrent;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Core.Services;

/// <summary>
/// Aggregates channel view requests across multiple DVR endpoints, quality profiles, and live/playback sessions.
/// Opens one multiplexed HTTP stream per (EndpointId, StreamQualityProfile, PlaybackStartUnix, PlaybackEndUnix) group.
/// </summary>
public sealed class MultiDvrStreamCoordinator : IAsyncDisposable
{
    private readonly Func<DvrProtocolType, IDvrStreamClient> _clientFactory;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly Dictionary<GroupKey, ActiveGroup> _activeGroups = [];
    private readonly ConcurrentDictionary<string, DvrEndpoint> _endpoints = [];

    public event Action<EncodedVideoFrame>? VideoFrameReceived;
    public event Action<EncodedAudioFrame>? AudioFrameReceived;
    public event Action<StreamStatusUpdate>? StatusChanged;

    public MultiDvrStreamCoordinator(Func<DvrProtocolType, IDvrStreamClient> clientFactory)
    {
        _clientFactory = clientFactory;
    }

    public void UpdateEndpoints(IEnumerable<DvrEndpoint> endpoints)
    {
        _endpoints.Clear();
        foreach (var ep in endpoints)
        {
            _endpoints[ep.Id] = ep;
        }
    }

    public async Task ApplyRequestsAsync(IReadOnlyList<ChannelStreamRequest> requests, CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = new Dictionary<GroupKey, DesiredGroup>();
            foreach (var req in requests)
            {
                if (!_endpoints.ContainsKey(req.EndpointId))
                    continue;
                if (req.ChannelIndex is < 0 or >= 32)
                    continue;

                var key = new GroupKey(req.EndpointId, req.Quality, req.PlaybackStartUnix, req.PlaybackEndUnix);
                if (!desired.TryGetValue(key, out var group))
                {
                    group = new DesiredGroup([], []);
                    desired[key] = group;
                }
                group.VideoChannels.Add(req.ChannelIndex);
                if (req.IncludeAudio)
                    group.AudioChannels.Add(req.ChannelIndex);
            }

            // 1. Stop groups no longer needed or whose channel mask changed
            var toStop = new List<GroupKey>();
            foreach (var (key, active) in _activeGroups)
            {
                if (!desired.TryGetValue(key, out var next) ||
                    !active.VideoSet.SetEquals(next.VideoChannels) ||
                    !active.AudioSet.SetEquals(next.AudioChannels))
                {
                    toStop.Add(key);
                }
            }

            foreach (var key in toStop)
            {
                var active = _activeGroups[key];
                _activeGroups.Remove(key);
                await StopGroupAsync(active).ConfigureAwait(false);
            }

            // 2. Start new or updated groups
            foreach (var (key, group) in desired)
            {
                if (_activeGroups.ContainsKey(key))
                    continue;

                if (!_endpoints.TryGetValue(key.EndpointId, out var endpoint))
                    continue;

                var cts = new CancellationTokenSource();
                var client = _clientFactory(endpoint.Protocol);
                var videoArray = group.VideoChannels.ToArray();
                var audioArray = group.AudioChannels.ToArray();

                var task = Task.Run(async () =>
                {
                    await RunGroupLoopAsync(
                        endpoint, client, videoArray, audioArray,
                        key.Quality, key.PlaybackStartUnix, key.PlaybackEndUnix,
                        cts.Token).ConfigureAwait(false);
                }, CancellationToken.None);

                _activeGroups[key] = new ActiveGroup(key, group.VideoChannels, group.AudioChannels, cts, client, task);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task StopAllAsync()
    {
        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var all = _activeGroups.Values.ToList();
            _activeGroups.Clear();
            foreach (var group in all)
            {
                await StopGroupAsync(group).ConfigureAwait(false);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task RunGroupLoopAsync(
        DvrEndpoint endpoint,
        IDvrStreamClient client,
        int[] videoChannels,
        int[] audioChannels,
        StreamQualityProfile quality,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken ct)
    {
        if (endpoint.IsLikelyTutkP2pSerial)
        {
            StatusChanged?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Error,
                $"{endpoint.DisplayLabel} 為 TUTK P2P 序號，請改用 IP/DDNS 或設定 Tunnel"));
            return;
        }

        var isPlayback = playbackStartUnix >= 0;
        var modeLabel = isPlayback ? "回放" : "即時";
        var qualLabel = quality == StreamQualityProfile.MainStream ? "主碼流" : "子碼流";

        var backoffMs = 1000;
        var stoppedByFatalError = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                StatusChanged?.Invoke(new StreamStatusUpdate(
                    endpoint.Id, quality, StreamConnectionState.Connecting,
                    $"連線中 {endpoint.DisplayLabel} ({modeLabel} · {qualLabel})"));

                await client.StreamAsync(
                    endpoint,
                    videoChannels,
                    audioChannels,
                    quality,
                    frame => VideoFrameReceived?.Invoke(frame),
                    audio => AudioFrameReceived?.Invoke(audio),
                    status => StatusChanged?.Invoke(status),
                    ct,
                    playbackStartUnix,
                    playbackEndUnix).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                    break;

                if (isPlayback)
                {
                    StatusChanged?.Invoke(new StreamStatusUpdate(
                        endpoint.Id, quality, StreamConnectionState.Disconnected,
                        $"{endpoint.DisplayLabel} 該區段回放已結束或無錄影資料"));
                    break;
                }

                backoffMs = 1000;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (NotSupportedException ex)
            {
                stoppedByFatalError = true;
                StatusChanged?.Invoke(new StreamStatusUpdate(
                    endpoint.Id, quality, StreamConnectionState.Error, ex.Message));
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                // Stop immediately on wrong password / locked account to avoid triggering NVR brute-force lockout
                stoppedByFatalError = true;
                StatusChanged?.Invoke(new StreamStatusUpdate(
                    endpoint.Id, quality, StreamConnectionState.Error, ex.Message));
                break;
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke(new StreamStatusUpdate(
                    endpoint.Id, quality, StreamConnectionState.Reconnecting,
                    $"{endpoint.DisplayLabel} {modeLabel}中斷 ({ex.Message})，{backoffMs / 1000.0:F0}s 後重試..."));

                try
                {
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                backoffMs = Math.Min(backoffMs * 2, 10_000);
            }
        }

        if (!stoppedByFatalError && (!isPlayback || ct.IsCancellationRequested))
        {
            StatusChanged?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Disconnected, "已停止"));
        }
    }

    private static async Task StopGroupAsync(ActiveGroup group)
    {
        try { await group.Cts.CancelAsync().ConfigureAwait(false); } catch { }
        try { await group.RunTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        try { await group.Client.DisposeAsync().ConfigureAwait(false); } catch { }
        group.Cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync().ConfigureAwait(false);
        _syncLock.Dispose();
    }

    private readonly record struct GroupKey(
        string EndpointId,
        StreamQualityProfile Quality,
        long PlaybackStartUnix,
        long PlaybackEndUnix);

    private sealed record DesiredGroup(SortedSet<int> VideoChannels, SortedSet<int> AudioChannels);

    private sealed record ActiveGroup(
        GroupKey Key,
        SortedSet<int> VideoSet,
        SortedSet<int> AudioSet,
        CancellationTokenSource Cts,
        IDvrStreamClient Client,
        Task RunTask);
}
