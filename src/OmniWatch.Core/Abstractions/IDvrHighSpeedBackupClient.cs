using OmniWatch.Core.Models;

namespace OmniWatch.Core.Abstractions;

/// <summary>
/// Optional interface implemented by stream clients that support native high-speed remote recording
/// download (e.g. Hikvision NET_DVR_GetFileByTime_V40, Dahua CLIENT_DownloadByTimeEx,
/// iCatch net_video.cgi?complete=1, XMeye DVRIP DownloadStart, ONVIF Rate-Control: no).
/// Delivers unthrottled (5x~30x) video/audio frames into the standard MP4 remuxer.
/// </summary>
public interface IDvrHighSpeedBackupClient
{
    /// <summary>
    /// Downloads remote recordings for <paramref name="channelIndex"/> in [<paramref name="startUnix"/>, <paramref name="endUnix"/>]
    /// using the device's native high-speed backup protocol.
    /// Returns <c>true</c> if high-speed mode handled the request (including clean "no recording" completion),
    /// or <c>false</c> to fall back gracefully to standard playback streaming.
    /// </summary>
    Task<bool> TryHighSpeedBackupAsync(
        DvrEndpoint endpoint,
        int channelIndex,
        StreamQualityProfile quality,
        long startUnix,
        long endUnix,
        bool includeAudio,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<double, long, string>? onNativeProgress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Optional extension for protocols (such as iCatch/iWatchDVR HTTP CGI &amp; TUTK P2P) whose native
/// download endpoint can multiplex multiple channels simultaneously over a single high-speed stream.
/// </summary>
public interface IDvrMultiChannelHighSpeedBackupClient : IDvrHighSpeedBackupClient
{
    Task<bool> TryHighSpeedBackupMultiChannelAsync(
        DvrEndpoint endpoint,
        IReadOnlyCollection<int> channelIndices,
        StreamQualityProfile quality,
        long startUnix,
        long endUnix,
        bool includeAudio,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        CancellationToken cancellationToken);
}
