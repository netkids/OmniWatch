using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;
using OmniWatch.Protocols.ICatch;

namespace OmniWatch.Protocols.Tutk;

/// <summary>
/// Official TUTK Kalay P2P Tunnel streaming client implementing IDvrStreamClient.
/// Maps a 20-char TUTK UID to a local loopback TCP port via TutkTunnelSessionPool and delegates
/// all live multi-channel, sub/main stream, audio, remote playback, and AI remote scanning
/// seamlessly to ICatchHttpStreamClient.
/// </summary>
public sealed class TutkP2pTunnelStreamClient : IDvrStreamClient, IDvrMultiChannelHighSpeedBackupClient
{
    private readonly ICatchHttpStreamClient _httpClient = new();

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
        var uid = TutkTunnelSessionPool.NormalizeUid(endpoint.Host);
        var remotePort = endpoint.Port > 0 ? endpoint.Port : 80;

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id,
            quality,
            StreamConnectionState.Connecting,
            $"正在建立 TUTK P2P 通道：{endpoint.DisplayLabel} ({uid})..."));

        await using var lease = await TutkTunnelSessionPool
            .AcquireAsync(uid, remotePort, endpoint.Username, endpoint.Password, cancellationToken)
            .ConfigureAwait(false);

        var tunneledEndpoint = new DvrEndpoint
        {
            Id = endpoint.Id,
            Name = endpoint.Name,
            Alias = endpoint.Alias,
            Host = "127.0.0.1",
            Port = lease.LocalPort,
            Username = endpoint.Username,
            Password = endpoint.Password,
            Protocol = DvrProtocolType.ICatchHttp,
            ChannelCount = endpoint.ChannelCount,
            UseTls = false
        };

        try
        {
            await _httpClient.StreamAsync(
                tunneledEndpoint,
                channelIndices,
                audioChannelIndices,
                quality,
                onVideoFrame,
                onAudioFrame,
                onStatus,
                cancellationToken,
                playbackStartUnix,
                playbackEndUnix).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Invalidate broken tunnel so next reconnect re-establishes P2P cleanly
            TutkTunnelSessionPool.Invalidate(uid, remotePort, endpoint.Username);
            throw;
        }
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
        var uid = TutkTunnelSessionPool.NormalizeUid(endpoint.Host);
        var remotePort = endpoint.Port > 0 ? endpoint.Port : 80;

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id,
            quality,
            StreamConnectionState.Connecting,
            $"⚡ 正在建立 TUTK P2P 高速備份通道：{endpoint.DisplayLabel} ({uid})..."));

        await using var lease = await TutkTunnelSessionPool
            .AcquireAsync(uid, remotePort, endpoint.Username, endpoint.Password, cancellationToken)
            .ConfigureAwait(false);

        var tunneledEndpoint = new DvrEndpoint
        {
            Id = endpoint.Id,
            Name = endpoint.Name,
            Alias = endpoint.Alias,
            Host = "127.0.0.1",
            Port = lease.LocalPort,
            Username = endpoint.Username,
            Password = endpoint.Password,
            Protocol = DvrProtocolType.ICatchHttp,
            ChannelCount = endpoint.ChannelCount,
            UseTls = false
        };

        try
        {
            return await _httpClient.TryHighSpeedBackupMultiChannelAsync(
                tunneledEndpoint,
                channelIndices,
                quality,
                startUnix,
                endUnix,
                includeAudio,
                onVideoFrame,
                onAudioFrame,
                onStatus,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            TutkTunnelSessionPool.Invalidate(uid, remotePort, endpoint.Username);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _httpClient.DisposeAsync();
}
