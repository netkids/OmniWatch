using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;
using OmniWatch.Tunnel;

namespace OmniWatch.Protocols.OmniTunnel;

/// <summary>
/// Universal transparent P2P tunnel decorator for ANY <see cref="IDvrStreamClient"/> (Hikvision 8000,
/// Dahua 37777, XMeye 34567, iCatch 80, ONVIF, Uniview, RTSP).
/// When <see cref="DvrEndpoint.UsesOmniTunnel"/> is false, delegates directly with zero overhead.
/// When true, acquires a pooled Cloudflare-DO-signaled P2P UDP tunnel (with automatic E2EE DO relay fallback),
/// maps remote LAN targets to local loopback ports (127.0.0.1:&lt;port&gt;), and runs the inner protocol transparently.
/// </summary>
public sealed class OmniTunnelStreamClientWrapper(IDvrStreamClient inner)
    : IDvrStreamClient, IDvrMultiChannelHighSpeedBackupClient
{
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
        if (!endpoint.UsesOmniTunnel)
        {
            await inner.StreamAsync(
                endpoint, channelIndices, audioChannelIndices, quality,
                onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
            return;
        }

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id, quality, StreamConnectionState.Connecting,
            $"OmniTunnel 雲端信令 P2P 打洞中 ({endpoint.OmniRelaySiteCode})..."));

        await using var lease = await OmniTunnelSessionPool.AcquireAsync(
            endpoint.OmniRelayUrl!,
            endpoint.OmniRelaySiteCode!,
            endpoint.OmniRelaySecret!,
            cancellationToken,
            directOnly: endpoint.OmniRelayDirectOnly).ConfigureAwait(false);

        int mainPort = endpoint.Port > 0 ? endpoint.Port : 80;
        int localMainPort = lease.Session.GetOrCreateLocalForwardPort(endpoint.Host, mainPort);

        int? localRtspPort = null;
        if (endpoint.RtspPort.HasValue && endpoint.RtspPort.Value > 0)
        {
            localRtspPort = lease.Session.GetOrCreateLocalForwardPort(endpoint.Host, endpoint.RtspPort.Value);
        }
        else if (endpoint.Protocol is DvrProtocolType.Rtsp or DvrProtocolType.Uniview or DvrProtocolType.Onvif &&
                 mainPort != 554)
        {
            // Forward default RTSP 554 as well when ONVIF/RTSP management port differs from 554
            localRtspPort = lease.Session.GetOrCreateLocalForwardPort(endpoint.Host, 554);
        }

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id, quality, StreamConnectionState.Connecting,
            $"OmniTunnel {lease.Session.TransportSummary} -> {endpoint.Host}:{mainPort}"));

        var tunneledEndpoint = BuildTunneledEndpoint(endpoint, localMainPort, localRtspPort);

        await inner.StreamAsync(
            tunneledEndpoint, channelIndices, audioChannelIndices, quality,
            onVideoFrame, onAudioFrame, onStatus, cancellationToken,
            playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
    }

    public async Task<bool> TryHighSpeedBackupAsync(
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
        if (inner is not IDvrHighSpeedBackupClient hsInner)
            return false;

        if (!endpoint.UsesOmniTunnel)
        {
            return await hsInner.TryHighSpeedBackupAsync(
                endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false);
        }

        onNativeProgress?.Invoke(0, 0, $"OmniTunnel 雲端信令 P2P 打洞中 ({endpoint.OmniRelaySiteCode})...");

        await using var lease = await OmniTunnelSessionPool.AcquireAsync(
            endpoint.OmniRelayUrl!,
            endpoint.OmniRelaySiteCode!,
            endpoint.OmniRelaySecret!,
            cancellationToken,
            directOnly: endpoint.OmniRelayDirectOnly).ConfigureAwait(false);

        var (localMainPort, localRtspPort) = MapTunnelPorts(endpoint, lease.Session);
        var tunneledEndpoint = BuildTunneledEndpoint(endpoint, localMainPort, localRtspPort);

        return await hsInner.TryHighSpeedBackupAsync(
            tunneledEndpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
            onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false);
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
        if (inner is not IDvrMultiChannelHighSpeedBackupClient mcInner)
            return false;

        if (!endpoint.UsesOmniTunnel)
        {
            return await mcInner.TryHighSpeedBackupMultiChannelAsync(
                endpoint, channelIndices, quality, startUnix, endUnix, includeAudio,
                onVideoFrame, onAudioFrame, onStatus, cancellationToken).ConfigureAwait(false);
        }

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id, quality, StreamConnectionState.Connecting,
            $"OmniTunnel 雲端信令 P2P 打洞中 ({endpoint.OmniRelaySiteCode})..."));

        await using var lease = await OmniTunnelSessionPool.AcquireAsync(
            endpoint.OmniRelayUrl!,
            endpoint.OmniRelaySiteCode!,
            endpoint.OmniRelaySecret!,
            cancellationToken,
            directOnly: endpoint.OmniRelayDirectOnly).ConfigureAwait(false);

        var (localMainPort, localRtspPort) = MapTunnelPorts(endpoint, lease.Session);
        var tunneledEndpoint = BuildTunneledEndpoint(endpoint, localMainPort, localRtspPort);

        return await mcInner.TryHighSpeedBackupMultiChannelAsync(
            tunneledEndpoint, channelIndices, quality, startUnix, endUnix, includeAudio,
            onVideoFrame, onAudioFrame, onStatus, cancellationToken).ConfigureAwait(false);
    }

    private static (int LocalMainPort, int? LocalRtspPort) MapTunnelPorts(
        DvrEndpoint endpoint, OmniTunnelClientSession session)
    {
        int mainPort = endpoint.Port > 0 ? endpoint.Port : 80;
        int localMainPort = session.GetOrCreateLocalForwardPort(endpoint.Host, mainPort);

        int? localRtspPort = null;
        if (endpoint.RtspPort.HasValue && endpoint.RtspPort.Value > 0)
        {
            localRtspPort = session.GetOrCreateLocalForwardPort(endpoint.Host, endpoint.RtspPort.Value);
        }
        else if (endpoint.Protocol is DvrProtocolType.Rtsp or DvrProtocolType.Uniview or DvrProtocolType.Onvif &&
                 mainPort != 554)
        {
            localRtspPort = session.GetOrCreateLocalForwardPort(endpoint.Host, 554);
        }

        return (localMainPort, localRtspPort);
    }

    private static DvrEndpoint BuildTunneledEndpoint(DvrEndpoint endpoint, int localMainPort, int? localRtspPort) =>
        new()
        {
            Id = endpoint.Id,
            Name = endpoint.Name,
            Alias = endpoint.Alias,
            Host = "127.0.0.1",
            Port = localMainPort,
            RtspPort = localRtspPort,
            Username = endpoint.Username,
            Password = endpoint.Password,
            Protocol = endpoint.Protocol,
            ChannelCount = endpoint.ChannelCount,
            UseTls = endpoint.UseTls,
            AllowDragReorder = endpoint.AllowDragReorder,
            RtspMainUrlTemplate = endpoint.RtspMainUrlTemplate,
            RtspSubUrlTemplate = endpoint.RtspSubUrlTemplate,
            OnvifServiceUrl = endpoint.OnvifServiceUrl is not null
                ? RewriteHostPort(endpoint.OnvifServiceUrl, "127.0.0.1", localMainPort)
                : null
        };

    private static string RewriteHostPort(string url, string newHost, int newPort)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var ub = new UriBuilder(uri) { Host = newHost, Port = newPort };
            return ub.Uri.ToString();
        }
        return url;
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
