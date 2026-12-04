using OmniWatch.Core.Models;

namespace OmniWatch.Core.Abstractions;

public interface IDvrStreamClient : IAsyncDisposable
{
    Task StreamAsync(
        DvrEndpoint endpoint,
        IReadOnlyCollection<int> channelIndices,
        IReadOnlyCollection<int> audioChannelIndices,
        StreamQualityProfile quality,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        CancellationToken cancellationToken,
        long playbackStartUnix = -1,
        long playbackEndUnix = -1);
}

public interface IDvrDeviceProbe
{
    Task<DvrDeviceInfo?> ProbeAsync(DvrEndpoint endpoint, CancellationToken cancellationToken);
}

public sealed record DvrDeviceInfo(
    string? Platform,
    string? Oem,
    bool UsesEncryptedCmdChannel,
    int? DetectedChannelCount);
