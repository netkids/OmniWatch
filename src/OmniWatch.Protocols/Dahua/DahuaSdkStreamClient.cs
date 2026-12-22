using System.Runtime.InteropServices;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.Dahua;

/// <summary>
/// Dahua Port-37777 (dhnetsdk.dll) native stream client supporting both multi-channel live view
/// (CLIENT_RealPlayEx main/sub stream) and time-based remote recording playback (CLIENT_PlayBackByTimeEx)
/// with shared device login handle and zero-PlayCtrl DHAV -> Annex-B H.264/H.265 + G.711/AAC demuxing.
/// </summary>
public sealed class DahuaSdkStreamClient : IDvrStreamClient, IDvrHighSpeedBackupClient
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
        if (!DahuaSdkNative.EnsureInitialized(out var initErr))
            throw new InvalidOperationException(initErr);

        ushort sdkPort = ResolveSdkPort(endpoint);
        var modeTag = playbackStartUnix > 0 ? "回放" : "即時";

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id, quality, StreamConnectionState.Connecting,
            $"大華 SDK 登入中 {endpoint.Host}:{sdkPort}..."));

        IntPtr loginId = IntPtr.Zero;
        int loginErr = 0;
        await Task.Run(() =>
        {
            loginId = DahuaSdkNative.Login(
                endpoint.Host,
                sdkPort,
                string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username,
                endpoint.Password ?? string.Empty,
                out _,
                out loginErr);
        }, cancellationToken).ConfigureAwait(false);

        if (loginId == IntPtr.Zero)
        {
            var msg = $"大華 37777 埠登入失敗 ({endpoint.Host}:{sdkPort})：{DahuaSdkNative.FormatLoginError(loginErr)}";
            if (loginErr is 1 or 2 or 7 or 8)
                throw new UnauthorizedAccessException(msg);
            throw new IOException(msg);
        }

        var audioSet = audioChannelIndices.Count > 0 ? new HashSet<int>(audioChannelIndices) : null;
        var activeHandles = new List<(IntPtr Handle, bool IsPlayback, object CallbackRef)>();

        try
        {
            bool isPlayback = playbackStartUnix > 0;
            int rType = quality == StreamQualityProfile.MainStream
                ? DahuaSdkNative.RealPlayMainStream
                : DahuaSdkNative.RealPlaySubStream;

            DateTime startLocal = isPlayback
                ? DateTimeOffset.FromUnixTimeSeconds(playbackStartUnix).LocalDateTime
                : DateTime.Now.AddMinutes(-10);
            DateTime endLocal = playbackEndUnix > playbackStartUnix && isPlayback
                ? DateTimeOffset.FromUnixTimeSeconds(playbackEndUnix).LocalDateTime
                : startLocal.AddHours(2);

            foreach (var ch in channelIndices)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool includeAudio = audioSet?.Contains(ch) == true && onAudioFrame is not null;
                var demuxer = new DahuaDhavDemuxer(
                    endpoint.Id, ch, quality, playbackStartUnix,
                    onVideoFrame, includeAudio ? onAudioFrame : null);

                if (isPlayback)
                {
                    DahuaSdkNative.PlaybackDataCallBack pbCb = (_, _, bufferPtr, bufSize, _) =>
                    {
                        if (cancellationToken.IsCancellationRequested || bufferPtr == IntPtr.Zero || bufSize == 0)
                            return 0;

                        var managed = new byte[bufSize];
                        Marshal.Copy(bufferPtr, managed, 0, (int)bufSize);
                        demuxer.Feed(managed);
                        return 1;
                    };

                    var handle = DahuaSdkNative.StartPlayBackByTime(loginId, ch, startLocal, endLocal, pbCb);
                    if (handle != IntPtr.Zero)
                        activeHandles.Add((handle, true, pbCb));
                }
                else
                {
                    DahuaSdkNative.RealDataCallBackEx liveCb = (_, dataType, bufferPtr, bufSize, _, _) =>
                    {
                        if (cancellationToken.IsCancellationRequested || bufferPtr == IntPtr.Zero || bufSize == 0)
                            return;

                        if (dataType == 0) // Original DHAV stream
                        {
                            var managed = new byte[bufSize];
                            Marshal.Copy(bufferPtr, managed, 0, (int)bufSize);
                            demuxer.Feed(managed);
                        }
                    };

                    var handle = DahuaSdkNative.StartRealPlay(loginId, ch, rType, liveCb);
                    // Fallback to MainStream if sub-stream is unavailable on this channel
                    if (handle == IntPtr.Zero && rType == DahuaSdkNative.RealPlaySubStream)
                        handle = DahuaSdkNative.StartRealPlay(loginId, ch, DahuaSdkNative.RealPlayMainStream, liveCb);

                    if (handle != IntPtr.Zero)
                        activeHandles.Add((handle, false, liveCb));
                }
            }

            if (activeHandles.Count == 0)
            {
                throw new IOException($"大華 37777 埠{modeTag}串流開啟失敗 (SDK 錯誤碼 {DahuaSdkNative.GetLastError()})");
            }

            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Streaming,
                $"大華 SDK (37777) {modeTag}串流中 {endpoint.DisplayLabel} ({activeHandles.Count} 路)"));

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            foreach (var item in activeHandles)
            {
                if (item.IsPlayback)
                    DahuaSdkNative.StopPlayBack(item.Handle);
                else
                    DahuaSdkNative.StopRealPlay(item.Handle);

                GC.KeepAlive(item.CallbackRef);
            }

            DahuaSdkNative.Logout(loginId);
        }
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
        if (!DahuaSdkNative.EnsureInitialized(out _))
            return false;
        if (!DahuaSdkNative.SupportsDownloadByTime)
            return false;

        ushort sdkPort = ResolveSdkPort(endpoint);
        onNativeProgress?.Invoke(0, 0, $"大華 SDK 原生高速通道登入中 ({endpoint.Host}:{sdkPort})...");

        IntPtr loginId = IntPtr.Zero;
        int loginErr = 0;
        await Task.Run(() =>
        {
            loginId = DahuaSdkNative.Login(
                endpoint.Host,
                sdkPort,
                string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username,
                endpoint.Password ?? string.Empty,
                out _,
                out loginErr);
        }, cancellationToken).ConfigureAwait(false);

        if (loginId == IntPtr.Zero)
        {
            var msg = $"大華 37777 埠登入失敗 ({endpoint.Host}:{sdkPort})：{DahuaSdkNative.FormatLoginError(loginErr)}";
            if (loginErr is 1 or 2 or 5 or 6)
                throw new UnauthorizedAccessException(msg);
            return false;
        }

        IntPtr dlHandle = IntPtr.Zero;
        DahuaSdkNative.PlaybackDataCallBack? dlCb = null;

        try
        {
            var startLocal = DateTimeOffset.FromUnixTimeSeconds(startUnix).LocalDateTime;
            var endLocal = DateTimeOffset.FromUnixTimeSeconds(endUnix).LocalDateTime;
            long receivedBytes = 0;
            long lastDataTicks = DateTime.UtcNow.Ticks;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var demuxer = new DahuaDhavDemuxer(
                endpoint.Id,
                channelIndex,
                quality,
                startUnix,
                onVideoFrame,
                includeAudio ? onAudioFrame : null);

            dlCb = (_, _, bufferPtr, bufSize, _) =>
            {
                if (cancellationToken.IsCancellationRequested || bufferPtr == IntPtr.Zero || bufSize == 0)
                    return 0;

                Interlocked.Add(ref receivedBytes, bufSize);
                Volatile.Write(ref lastDataTicks, DateTime.UtcNow.Ticks);

                var managed = new byte[bufSize];
                Marshal.Copy(bufferPtr, managed, 0, (int)bufSize);
                demuxer.Feed(managed);
                return 1;
            };

            dlHandle = DahuaSdkNative.StartDownloadByTime(loginId, channelIndex, startLocal, endLocal, dlCb);
            if (dlHandle == IntPtr.Zero)
                return false;

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);

                long bytes = Interlocked.Read(ref receivedBytes);
                double idleSec = (DateTime.UtcNow - new DateTime(Volatile.Read(ref lastDataTicks), DateTimeKind.Utc)).TotalSeconds;

                if (DahuaSdkNative.GetDownloadPos(dlHandle, out int totalKb, out int downKb))
                {
                    if (downKb == -1)
                    {
                        onNativeProgress?.Invoke(100, bytes, $"⚡ 大華原生高速下載完成 ({bytes / (1024.0 * 1024.0):F1} MB)");
                        break;
                    }
                    if (downKb == -2)
                    {
                        if (bytes >= 32 * 1024)
                            break;
                        return false;
                    }

                    double pct = totalKb > 0
                        ? Math.Clamp(downKb * 100.0 / totalKb, 0, 99.5)
                        : 0;
                    double mb = bytes / (1024.0 * 1024.0);
                    double mbps = sw.Elapsed.TotalSeconds > 0.5 ? mb / sw.Elapsed.TotalSeconds : 0;
                    onNativeProgress?.Invoke(
                        pct,
                        bytes,
                        $"⚡ 大華原生高速下載中 {pct:F0}% · {mb:F1} MB" + (mbps >= 0.05 ? $" ({mbps:F1} MB/s)" : ""));
                }

                if (bytes == 0 && sw.Elapsed.TotalSeconds >= 14.0)
                    break; // No recording in range
                if (bytes > 0 && idleSec >= 5.0)
                    break; // Clean idle EOF
            }

            return true;
        }
        finally
        {
            if (dlHandle != IntPtr.Zero)
                DahuaSdkNative.StopDownload(dlHandle);
            GC.KeepAlive(dlCb);
            DahuaSdkNative.Logout(loginId);
        }
    }

    public static ushort ResolveSdkPort(DvrEndpoint ep)
    {
        if (ep.Port is >= 1 and <= 65535 && ep.Port is not (80 or 443 or 554))
            return (ushort)ep.Port;
        return 37777;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
