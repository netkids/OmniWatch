using System.Runtime.InteropServices;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.Hikvision;

/// <summary>
/// Hikvision Port-8000 (HCNetSDK) native stream client supporting both multi-channel live view
/// (NET_DVR_RealPlay_V40) and remote time-based recording playback (NET_DVR_PlayBackByTime_V40)
/// with automatic analog/IP channel offset mapping (byStartChan / byStartDChan=33), shared login session,
/// MPEG-PS -> Annex-B H.264/H.265 + G.711/AAC demuxing, and SubStream-to-MainStream playback fallback.
/// </summary>
public sealed class HikvisionSdkStreamClient : IDvrStreamClient, IDvrHighSpeedBackupClient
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
        if (!HikvisionSdkNative.EnsureInitialized(out var initErr))
            throw new InvalidOperationException(initErr);

        ushort sdkPort = ResolveSdkPort(endpoint);
        bool useEzvizCloud = endpoint.IsHikvisionEzvizSerial;
        var modeTag = playbackStartUnix > 0 ? "回放" : "即時";

        // Login once per device and share the lUserID across all active channels on this endpoint
        int userId = -1;
        HikvisionSdkNative.NetDvrDeviceInfoV30 devInfo = default;

        if (useEzvizCloud)
        {
            if (!HikvisionSdkNative.SupportsOpenEzviz)
                throw new NotSupportedException("目前載入的 HCNetSDK.dll 未匯出 NET_DVR_CreateOpenEzvizUser，請改用海康官方 V6.1+ Windows x64 SDK。");

            var (cloudToken, cloudServerDefault, cloudAppIdDefault) = HikvisionSdkNative.GetCloudProvisionedEzviz();
            var token = !string.IsNullOrWhiteSpace(endpoint.EzvizAccessToken)
                ? endpoint.EzvizAccessToken.Trim()
                : !string.IsNullOrWhiteSpace(cloudToken)
                    ? cloudToken
                    : Environment.GetEnvironmentVariable("OMNIWATCH_EZVIZ_ACCESS_TOKEN")?.Trim();

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new NotSupportedException(
                    $"偵測到海康 9 碼序列號 ({endpoint.Host.Trim()})，請於端點設定的「螢石 / Hik-Connect AccessToken」欄位、官方雲端授權 API 或環境變數 OMNIWATCH_EZVIZ_ACCESS_TOKEN 提供授權 Token。");
            }

            var cloudServer = !string.IsNullOrWhiteSpace(endpoint.EzvizServerAddress)
                ? endpoint.EzvizServerAddress.Trim()
                : !string.IsNullOrWhiteSpace(cloudServerDefault)
                    ? cloudServerDefault
                    : "open.ys7.com";
            var appId = !string.IsNullOrWhiteSpace(endpoint.EzvizAppId)
                ? endpoint.EzvizAppId.Trim()
                : cloudAppIdDefault;
            ushort cloudPort = endpoint.Port is 443 or 80 ? (ushort)endpoint.Port : (ushort)443;

            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Connecting,
                $"海康雲端序列號登入中 {endpoint.Host.Trim()} @ {cloudServer}:{cloudPort}..."));

            await Task.Run(() =>
            {
                userId = HikvisionSdkNative.CreateOpenEzvizUser(
                    cloudServer,
                    cloudPort,
                    endpoint.Host,
                    token,
                    appId,
                    out var infoV40);
                devInfo = infoV40.struDeviceV30;
            }, cancellationToken).ConfigureAwait(false);

            if (userId < 0)
            {
                var errCode = HikvisionSdkNative.GetLastError();
                var msg = $"海康螢石雲／Hik-Connect 序列號登入失敗 ({endpoint.Host.Trim()} @ {cloudServer})：{HikvisionSdkNative.FormatError(errCode)}";
                if (errCode is 1 or 47 or 153 or 2189)
                    throw new UnauthorizedAccessException(msg);
                throw new IOException(msg);
            }
        }
        else
        {
            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Connecting,
                $"海康 SDK 登入中 {endpoint.Host}:{sdkPort}..."));

            await Task.Run(() =>
            {
                userId = HikvisionSdkNative.LoginV30(
                    endpoint.Host,
                    sdkPort,
                    string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username,
                    endpoint.Password ?? string.Empty,
                    out devInfo);
            }, cancellationToken).ConfigureAwait(false);

            if (userId < 0)
            {
                var errCode = HikvisionSdkNative.GetLastError();
                var msg = $"海康 8000 埠登入失敗 ({endpoint.Host}:{sdkPort})：{HikvisionSdkNative.FormatError(errCode)}";
                if (errCode is 1 or 47 or 153)
                    throw new UnauthorizedAccessException(msg);
                throw new IOException(msg);
            }
        }

        var audioSet = audioChannelIndices.Count > 0 ? new HashSet<int>(audioChannelIndices) : null;
        var activeHandles = new List<(int Handle, bool IsPlayback, HikvisionSdkNative.RealDataCallBack Callback, HikvisionPsDemuxer Demuxer)>();

        try
        {
            int analogCount = devInfo.byChanNum;
            int analogStart = devInfo.byStartChan > 0 ? devInfo.byStartChan : 1;
            int digitalStart = devInfo.byStartDChan > 0 ? devInfo.byStartDChan : 33;

            uint reqStreamType = quality == StreamQualityProfile.MainStream ? 0u : 1u;
            DateTime startLocal = playbackStartUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(playbackStartUnix).LocalDateTime
                : DateTime.Now.AddMinutes(-10);
            DateTime endLocal = playbackEndUnix > playbackStartUnix && playbackStartUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(playbackEndUnix).LocalDateTime
                : startLocal.AddHours(2);

            foreach (var ch in channelIndices)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int realChannel = (analogCount > 0 && ch < analogCount)
                    ? analogStart + ch
                    : digitalStart + Math.Max(0, ch - analogCount);

                bool includeAudio = audioSet?.Contains(ch) == true && onAudioFrame is not null;
                var demuxer = new HikvisionPsDemuxer(
                    endpoint.Id, ch, quality, playbackStartUnix,
                    onVideoFrame, includeAudio ? onAudioFrame : null);

                // Dedicated callback delegate kept strongly referenced for the lifetime of this stream
                HikvisionSdkNative.RealDataCallBack callback = (_, dataType, bufferPtr, bufSize, _) =>
                {
                    if (cancellationToken.IsCancellationRequested || bufferPtr == IntPtr.Zero || bufSize == 0)
                        return;

                    if (dataType is HikvisionSdkNative.NetDvrStreamData or HikvisionSdkNative.NetDvrSysHead)
                    {
                        var managed = new byte[bufSize];
                        Marshal.Copy(bufferPtr, managed, 0, (int)bufSize);
                        if (dataType == HikvisionSdkNative.NetDvrStreamData)
                            demuxer.Feed(managed);
                    }
                };

                int handle;
                bool isPlayback = playbackStartUnix > 0;
                if (isPlayback)
                {
                    handle = HikvisionSdkNative.StartPlayBackByTime(userId, realChannel, reqStreamType, startLocal, endLocal, callback);
                    // Fallback to MainStream (0) if NVR does not record SubStream archives
                    if (handle < 0 && reqStreamType == 1)
                    {
                        handle = HikvisionSdkNative.StartPlayBackByTime(userId, realChannel, 0, startLocal, endLocal, callback);
                    }
                }
                else
                {
                    handle = HikvisionSdkNative.RealPlayV40(userId, realChannel, reqStreamType, callback);
                    // Fallback to MainStream if channel does not expose SubStream
                    if (handle < 0 && reqStreamType == 1)
                    {
                        handle = HikvisionSdkNative.RealPlayV40(userId, realChannel, 0, callback);
                    }
                }

                if (handle >= 0)
                {
                    activeHandles.Add((handle, isPlayback, callback, demuxer));
                }
            }

            if (activeHandles.Count == 0)
            {
                var errCode = HikvisionSdkNative.GetLastError();
                throw new IOException($"海康 8000 埠{modeTag}串流開啟失敗：{HikvisionSdkNative.FormatError(errCode)}");
            }

            var connTag = useEzvizCloud ? "雲端序列號" : $"SDK ({sdkPort})";
            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Streaming,
                $"海康 {connTag} {modeTag}串流中 {endpoint.DisplayLabel} ({activeHandles.Count} 路)"));

            // Keep stream & callback delegates alive until cancelled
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
                    HikvisionSdkNative.StopPlayBack(item.Handle);
                else
                    HikvisionSdkNative.StopRealPlay(item.Handle);

                item.Demuxer.Flush();
                GC.KeepAlive(item.Callback);
            }

            if (useEzvizCloud)
                HikvisionSdkNative.DeleteOpenEzvizUser(userId);
            else
                HikvisionSdkNative.Logout(userId);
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
        if (!HikvisionSdkNative.EnsureInitialized(out _))
            return false;
        if (!HikvisionSdkNative.SupportsDownloadByTime)
            return false;

        ushort sdkPort = ResolveSdkPort(endpoint);
        bool useEzvizCloud = endpoint.IsHikvisionEzvizSerial;

        int userId = -1;
        HikvisionSdkNative.NetDvrDeviceInfoV30 devInfo = default;

        if (useEzvizCloud)
        {
            if (!HikvisionSdkNative.SupportsOpenEzviz)
                return false;

            var (cloudToken, cloudServerDefault, cloudAppIdDefault) = HikvisionSdkNative.GetCloudProvisionedEzviz();
            var token = !string.IsNullOrWhiteSpace(endpoint.EzvizAccessToken)
                ? endpoint.EzvizAccessToken.Trim()
                : !string.IsNullOrWhiteSpace(cloudToken)
                    ? cloudToken
                    : Environment.GetEnvironmentVariable("OMNIWATCH_EZVIZ_ACCESS_TOKEN")?.Trim();
            if (string.IsNullOrWhiteSpace(token))
                return false;

            var cloudServer = !string.IsNullOrWhiteSpace(endpoint.EzvizServerAddress)
                ? endpoint.EzvizServerAddress.Trim()
                : !string.IsNullOrWhiteSpace(cloudServerDefault)
                    ? cloudServerDefault
                    : "open.ys7.com";
            var appId = !string.IsNullOrWhiteSpace(endpoint.EzvizAppId)
                ? endpoint.EzvizAppId.Trim()
                : cloudAppIdDefault;
            ushort cloudPort = endpoint.Port is 443 or 80 ? (ushort)endpoint.Port : (ushort)443;

            onNativeProgress?.Invoke(0, 0, $"海康雲端高速通道登入中 ({endpoint.Host.Trim()})...");

            await Task.Run(() =>
            {
                userId = HikvisionSdkNative.CreateOpenEzvizUser(
                    cloudServer, cloudPort, endpoint.Host, token, appId, out var infoV40);
                devInfo = infoV40.struDeviceV30;
            }, cancellationToken).ConfigureAwait(false);

            if (userId < 0)
            {
                var errCode = HikvisionSdkNative.GetLastError();
                var msg = $"海康螢石雲／Hik-Connect 序列號登入失敗：{HikvisionSdkNative.FormatError(errCode)}";
                if (errCode is 1 or 47 or 153 or 2189)
                    throw new UnauthorizedAccessException(msg);
                return false;
            }
        }
        else
        {
            onNativeProgress?.Invoke(0, 0, $"海康 SDK 原生高速通道登入中 ({endpoint.Host}:{sdkPort})...");

            await Task.Run(() =>
            {
                userId = HikvisionSdkNative.LoginV30(
                    endpoint.Host,
                    sdkPort,
                    string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username,
                    endpoint.Password ?? string.Empty,
                    out devInfo);
            }, cancellationToken).ConfigureAwait(false);

            if (userId < 0)
            {
                var errCode = HikvisionSdkNative.GetLastError();
                var msg = $"海康 8000 埠登入失敗 ({endpoint.Host}:{sdkPort})：{HikvisionSdkNative.FormatError(errCode)}";
                if (errCode is 1 or 47 or 153)
                    throw new UnauthorizedAccessException(msg);
                return false;
            }
        }

        string tempPsPath = Path.Combine(Path.GetTempPath(), $"ow_hik_{Guid.NewGuid():N}.ps");
        int downloadHandle = -1;

        try
        {
            int analogCount = devInfo.byChanNum;
            int analogStart = devInfo.byStartChan > 0 ? devInfo.byStartChan : 1;
            int digitalStart = devInfo.byStartDChan > 0 ? devInfo.byStartDChan : 33;
            int realChannel = (analogCount > 0 && channelIndex < analogCount)
                ? analogStart + channelIndex
                : digitalStart + Math.Max(0, channelIndex - analogCount);

            uint reqStreamType = quality == StreamQualityProfile.MainStream ? 0u : 1u;
            DateTime startLocal = DateTimeOffset.FromUnixTimeSeconds(startUnix).LocalDateTime;
            DateTime endLocal = DateTimeOffset.FromUnixTimeSeconds(endUnix).LocalDateTime;

            downloadHandle = await Task.Run(() =>
                HikvisionSdkNative.StartDownloadByTime(userId, realChannel, reqStreamType, startLocal, endLocal, tempPsPath),
                cancellationToken).ConfigureAwait(false);

            if (downloadHandle < 0)
            {
                var errCode = HikvisionSdkNative.GetLastError();
                if (errCode == 152) // No recording file in this time range -> cleanly handled
                    return true;
                return false;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastFileBytes = 0;
            double lastActivitySec = 0;
            int lastPos = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);

                int pos = HikvisionSdkNative.GetDownloadPos(downloadHandle);
                long fileBytes = 0;
                try
                {
                    if (File.Exists(tempPsPath))
                        fileBytes = new FileInfo(tempPsPath).Length;
                }
                catch { }

                if (fileBytes > lastFileBytes || pos > lastPos)
                {
                    lastFileBytes = fileBytes;
                    lastPos = Math.Max(lastPos, pos);
                    lastActivitySec = sw.Elapsed.TotalSeconds;
                }

                if (pos == 100)
                {
                    onNativeProgress?.Invoke(92, fileBytes, $"海康高速下載完成 ({fileBytes / (1024.0 * 1024.0):F1} MB)，正在零轉碼封裝 MP4...");
                    break;
                }

                if (pos == 200 || pos < 0)
                {
                    if (fileBytes >= 64 * 1024)
                        break; // Demux what we already received
                    return false;
                }

                if (pos == 0 && fileBytes == 0 && sw.Elapsed.TotalSeconds >= 15.0)
                    break; // No data in range

                if (fileBytes > 0 && sw.Elapsed.TotalSeconds - lastActivitySec >= 20.0)
                    break; // Download stalled -> flush received file

                double scaledPct = Math.Clamp(pos * 0.90, 0, 90);
                double mb = fileBytes / (1024.0 * 1024.0);
                double mbps = sw.Elapsed.TotalSeconds > 0.5 ? mb / sw.Elapsed.TotalSeconds : 0;
                onNativeProgress?.Invoke(
                    scaledPct,
                    fileBytes,
                    $"⚡ 海康原生高速下載中 {pos}% · {mb:F1} MB" + (mbps >= 0.05 ? $" ({mbps:F1} MB/s)" : ""));
            }

            // Must stop download handle BEFORE reading tempPsPath so HCNetSDK flushes & unlocks the file
            HikvisionSdkNative.StopDownload(downloadHandle);
            downloadHandle = -1;

            if (!File.Exists(tempPsPath))
                return true;

            long totalPsBytes = new FileInfo(tempPsPath).Length;
            if (totalPsBytes < 1024)
                return true;

            // Demux the downloaded MPEG-PS stream at full local disk speed into Mp4RemuxRecorder
            var demuxer = new HikvisionPsDemuxer(
                endpoint.Id,
                channelIndex,
                quality,
                startUnix,
                onVideoFrame,
                includeAudio ? onAudioFrame : null);

            await Task.Run(() =>
            {
                using var fs = new FileStream(tempPsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144);
                var buf = new byte[262144];
                long readTotal = 0;
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    demuxer.Feed(buf.AsSpan(0, n));
                    readTotal += n;
                    double remuxPct = 92.0 + (readTotal * 7.5 / Math.Max(1, totalPsBytes));
                    onNativeProgress?.Invoke(
                        Math.Clamp(remuxPct, 92, 99.5),
                        totalPsBytes,
                        $"⚡ 零轉碼封裝 MP4 ({readTotal / (1024.0 * 1024.0):F1} / {totalPsBytes / (1024.0 * 1024.0):F1} MB)...");
                }
                demuxer.Flush();
            }, CancellationToken.None).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException)
        {
            if (downloadHandle >= 0)
            {
                HikvisionSdkNative.StopDownload(downloadHandle);
                downloadHandle = -1;
            }

            // If user cancelled after substantial data was downloaded, quickly remux the partial PS into playable MP4
            try
            {
                if (File.Exists(tempPsPath))
                {
                    long partialBytes = new FileInfo(tempPsPath).Length;
                    if (partialBytes >= 64 * 1024)
                    {
                        var demuxer = new HikvisionPsDemuxer(
                            endpoint.Id, channelIndex, quality, startUnix,
                            onVideoFrame, includeAudio ? onAudioFrame : null);
                        using var fs = new FileStream(tempPsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144);
                        var buf = new byte[262144];
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                            demuxer.Feed(buf.AsSpan(0, n));
                        demuxer.Flush();
                    }
                }
            }
            catch { }

            throw;
        }
        finally
        {
            if (downloadHandle >= 0)
                HikvisionSdkNative.StopDownload(downloadHandle);

            try
            {
                if (File.Exists(tempPsPath))
                    File.Delete(tempPsPath);
            }
            catch { }

            if (useEzvizCloud)
                HikvisionSdkNative.DeleteOpenEzvizUser(userId);
            else
                HikvisionSdkNative.Logout(userId);
        }
    }

    public static ushort ResolveSdkPort(DvrEndpoint ep)
    {
        if (ep.Port is >= 1 and <= 65535 && ep.Port is not (80 or 443 or 554))
            return (ushort)ep.Port;
        return 8000;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
