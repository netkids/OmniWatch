using System.Diagnostics;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

public enum RemoteBackupChannelState
{
    Pending,
    Downloading,
    Completed,
    NoRecording,
    Cancelled,
    Failed
}

public sealed record RemoteBackupRequest(
    DvrEndpoint Endpoint,
    IReadOnlyList<int> ChannelIndices,
    DateTime StartLocal,
    DateTime EndLocal,
    StreamQualityProfile Quality,
    bool IncludeAudio,
    bool EnableAudioNoiseReduction,
    string OutputDirectory);

public sealed record RemoteBackupChannelProgress(
    int ChannelIndex,
    RemoteBackupChannelState State,
    double ProgressPercent,
    long VideoFrames,
    long BytesWritten,
    double SpeedMultiplier,
    long CurrentMediaUnix,
    string OutputFilePath,
    string Message);

public sealed record RemoteBackupOverallProgress(
    int CompletedChannels,
    int TotalChannels,
    int CurrentChannelIndex,
    double OverallPercent,
    bool IsIndeterminate,
    long TotalBytesSoFar,
    double CurrentSpeedMultiplier,
    TimeSpan Elapsed,
    TimeSpan? EstimatedRemaining,
    string StatusMessage,
    RemoteBackupChannelProgress ChannelProgress);

public sealed record RemoteBackupSummary(
    int SucceededCount,
    int NoDataCount,
    int FailedCount,
    bool WasCancelled,
    long TotalBytes,
    List<string> SavedFiles);

/// <summary>
/// Cross-protocol remote DVR/NVR recording backup service.
/// Connects to the remote device's playback stream via any supported <see cref="IDvrStreamClient"/>
/// (iCatch HTTP, ONVIF Profile G, Hikvision 8000 SDK/RTSP, Dahua 37777 SDK/RTSP, XMeye 34567 DVRIP,
/// Uniview UNV, TUTK P2P, and OmniTunnel P2P), remuxes H.264/H.265 video zero-reencode with true
/// media-paced timestamps + optional noise-reduced AAC audio, and writes crash-safe standard MP4 files.
/// </summary>
public sealed class RemoteRecordingBackupService
{
    private readonly Func<DvrProtocolType, IDvrStreamClient> _clientFactory;

    public RemoteRecordingBackupService(Func<DvrProtocolType, IDvrStreamClient> clientFactory)
    {
        _clientFactory = clientFactory;
    }

    public static string GetDefaultBackupDirectory()
    {
        var portableDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        return !string.IsNullOrWhiteSpace(portableDataDir)
            ? Path.Combine(portableDataDir.Trim(), "Backups")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "OmniWatch",
                "Backups");
    }

    public async Task<RemoteBackupSummary> BackupAsync(
        RemoteBackupRequest request,
        Action<RemoteBackupOverallProgress>? onProgress,
        CancellationToken ct)
    {
        if (!FFmpegBootstrap.IsInitialized)
            throw new InvalidOperationException("FFmpeg 媒體引擎尚未初始化，無法封裝 MP4 備份檔");

        if (request.ChannelIndices.Count == 0)
            throw new InvalidOperationException("請至少選擇一個要備份的通道");

        long startUnix = new DateTimeOffset(request.StartLocal).ToUnixTimeSeconds();
        long endUnix = new DateTimeOffset(request.EndLocal).ToUnixTimeSeconds();
        if (endUnix <= startUnix)
            throw new InvalidOperationException("結束時間必須晚於開始時間");

        var outputDir = string.IsNullOrWhiteSpace(request.OutputDirectory)
            ? GetDefaultBackupDirectory()
            : request.OutputDirectory.Trim();
        Directory.CreateDirectory(outputDir);

        int totalChannels = request.ChannelIndices.Count;
        int succeeded = 0;
        int noData = 0;
        int failed = 0;
        long totalBytes = 0;
        var savedFiles = new List<string>();
        bool wasCancelled = false;
        var overallClock = Stopwatch.StartNew();

        // Fast path 1: Multi-channel simultaneous high-speed download (e.g. iCatch / TUTK P2P complete=1 bitmask)
        if (totalChannels > 1)
        {
            var multiSummary = await TryBackupMultiChannelHighSpeedAsync(
                request, startUnix, endUnix, outputDir, overallClock, onProgress, ct).ConfigureAwait(false);
            if (multiSummary is not null)
                return multiSummary;
        }

        for (int idx = 0; idx < totalChannels; idx++)
        {
            if (ct.IsCancellationRequested)
            {
                wasCancelled = true;
                break;
            }

            int ch = request.ChannelIndices[idx];
            var outPath = BuildUniqueOutputPath(outputDir, request.Endpoint.DisplayLabel, ch, request.StartLocal, request.EndLocal);

            void ReportChannel(RemoteBackupChannelProgress chProg)
            {
                bool isChannelDone = chProg.State is RemoteBackupChannelState.Completed
                    or RemoteBackupChannelState.NoRecording
                    or RemoteBackupChannelState.Failed
                    or RemoteBackupChannelState.Cancelled;

                double overall = ((idx + Math.Clamp(chProg.ProgressPercent, 0, 100) / 100.0) / totalChannels) * 100.0;
                bool indeterminate = chProg.State == RemoteBackupChannelState.Downloading
                    && chProg.VideoFrames == 0
                    && chProg.BytesWritten == 0
                    && chProg.ProgressPercent < 0.5;
                long runningBytes = totalBytes + (isChannelDone ? 0 : chProg.BytesWritten);

                TimeSpan? eta = null;
                if (!indeterminate && overall is >= 2.0 and < 99.9 && overallClock.Elapsed.TotalSeconds >= 1.5)
                {
                    double remSec = overallClock.Elapsed.TotalSeconds * ((100.0 - overall) / overall);
                    if (double.IsFinite(remSec) && remSec is >= 0 and <= 86400 * 2)
                        eta = TimeSpan.FromSeconds(remSec);
                }

                onProgress?.Invoke(new RemoteBackupOverallProgress(
                    CompletedChannels: idx + (isChannelDone ? 1 : 0),
                    TotalChannels: totalChannels,
                    CurrentChannelIndex: ch,
                    OverallPercent: Math.Clamp(overall, 0, 100),
                    IsIndeterminate: indeterminate,
                    TotalBytesSoFar: runningBytes,
                    CurrentSpeedMultiplier: chProg.SpeedMultiplier,
                    Elapsed: overallClock.Elapsed,
                    EstimatedRemaining: eta,
                    StatusMessage: $"[{idx + 1}/{totalChannels}] CH{ch + 1:D2}：{chProg.Message}",
                    ChannelProgress: chProg));
            }

            var result = await BackupSingleChannelAsync(
                request, ch, startUnix, endUnix, outPath, ReportChannel, ct).ConfigureAwait(false);

            switch (result.State)
            {
                case RemoteBackupChannelState.Completed:
                    succeeded++;
                    totalBytes += result.BytesWritten;
                    savedFiles.Add(result.OutputFilePath);
                    break;
                case RemoteBackupChannelState.NoRecording:
                    noData++;
                    break;
                case RemoteBackupChannelState.Cancelled:
                    wasCancelled = true;
                    if (result.BytesWritten > 0 && File.Exists(result.OutputFilePath))
                    {
                        totalBytes += result.BytesWritten;
                        savedFiles.Add(result.OutputFilePath);
                    }
                    break;
                default:
                    failed++;
                    break;
            }

            if (wasCancelled)
                break;
        }

        return new RemoteBackupSummary(succeeded, noData, failed, wasCancelled, totalBytes, savedFiles);
    }

    private async Task<RemoteBackupChannelProgress> BackupSingleChannelAsync(
        RemoteBackupRequest request,
        int channelIndex,
        long startUnix,
        long endUnix,
        string outputPath,
        Action<RemoteBackupChannelProgress> onChannelProgress,
        CancellationToken outerCt)
    {
        long targetDurationSec = Math.Max(1, endUnix - startUnix);
        long targetDurationMs = targetDurationSec * 1000L;

        onChannelProgress(new RemoteBackupChannelProgress(
            channelIndex, RemoteBackupChannelState.Downloading, 0, 0, 0, 0, startUnix, outputPath,
            "正在連線遠端主機請求錄影資料..."));

        using var channelCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        await using var client = _clientFactory(request.Endpoint.Protocol);

        var frameLock = new Lock();
        Mp4RemuxRecorder? recorder = null;
        var wallClock = Stopwatch.StartNew();

        long firstBlockUnix = 0;
        long lastBlockUnix = 0;
        long continuousGapOffsetSec = 0;
        int framesInCurrentSec = 0;
        double estimatedFps = 15.0;
        double currentPtsMs = 0.0;
        double currentSecBaseMs = 0.0;
        long lastPacketTicks = DateTime.UtcNow.Ticks;
        bool hasStartedRecording = false;
        bool reachedTargetEnd = false;
        bool reachedIdleEof = false;
        bool timedOutNoData = false;
        bool usedNativeHighSpeed = false;
        bool nativeHasData = false;
        double nativePercent = 0;
        long nativeBytes = 0;
        string? nativeStatus = null;
        string? latestStatus = null;

        try
        {
            recorder = new Mp4RemuxRecorder(
                outputPath,
                enableNoiseReduction: request.EnableAudioNoiseReduction,
                includeAudio: request.IncludeAudio,
                useFastStart: true);

            void OnVideoFrame(EncodedVideoFrame frame)
            {
                if (frame.ChannelIndex != channelIndex || frame.Payload.Length == 0)
                    return;

                if (channelCts.IsCancellationRequested)
                    return;

                lock (frameLock)
                {
                    if (channelCts.IsCancellationRequested || recorder is null)
                        return;

                    Volatile.Write(ref lastPacketTicks, DateTime.UtcNow.Ticks);

                    if (!hasStartedRecording)
                    {
                        if (!frame.IsKeyFrame)
                            return;

                        hasStartedRecording = true;
                        if (frame.Fps is >= 1 and <= 60)
                            estimatedFps = frame.Fps;

                        if (frame.BlockTimestampUnix > 1_000_000_000)
                        {
                            firstBlockUnix = frame.BlockTimestampUnix;
                            lastBlockUnix = firstBlockUnix;
                        }
                        else
                        {
                            firstBlockUnix = startUnix;
                            lastBlockUnix = startUnix;
                        }

                        framesInCurrentSec = 1;
                        currentSecBaseMs = 0.0;
                        currentPtsMs = 0.0;
                        recorder.WriteVideoFrame(frame, overridePtsMs: 0);
                        return;
                    }

                    if (frame.Fps is >= 1 and <= 60)
                        estimatedFps = frame.Fps;

                    long blockUnix = frame.BlockTimestampUnix > 1_000_000_000
                        ? frame.BlockTimestampUnix
                        : lastBlockUnix;

                    // Check if DVR timestamp passed requested EndTime (only when clock is aligned with requested range)
                    bool clockAligned = firstBlockUnix >= startUnix - 3600 && firstBlockUnix <= endUnix + 3600;
                    if (clockAligned && blockUnix > endUnix + 1 && recorder.VideoFramesWritten >= 10)
                    {
                        reachedTargetEnd = true;
                        try { channelCts.Cancel(); } catch { }
                        return;
                    }

                    if (blockUnix > lastBlockUnix)
                    {
                        if (frame.Fps <= 0 && framesInCurrentSec is >= 4 and <= 60)
                            estimatedFps = estimatedFps * 0.6 + framesInCurrentSec * 0.4;

                        long deltaSec = blockUnix - lastBlockUnix;
                        // Compress large empty recording gaps (> 5s) smoothly to 1s so playback does not freeze
                        if (deltaSec > 5)
                            continuousGapOffsetSec += (deltaSec - 1);

                        lastBlockUnix = blockUnix;
                        framesInCurrentSec = 1;

                        double nextSecBase = Math.Max(0.0, (blockUnix - firstBlockUnix - continuousGapOffsetSec) * 1000.0);
                        currentSecBaseMs = Math.Max(currentSecBaseMs + 100.0, nextSecBase);
                        currentPtsMs = Math.Max(currentPtsMs + (1000.0 / Math.Clamp(estimatedFps, 5.0, 60.0)), currentSecBaseMs);
                    }
                    else
                    {
                        framesInCurrentSec++;
                        double stepMs = 1000.0 / Math.Clamp(estimatedFps, 5.0, 60.0);
                        double nextPts = currentPtsMs + stepMs;
                        // When BlockTimestampUnix is advancing normally, avoid running past the end of the current second
                        if (lastBlockUnix > firstBlockUnix)
                            nextPts = Math.Min(nextPts, currentSecBaseMs + 995.0);
                        currentPtsMs = Math.Max(currentPtsMs + 1.0, nextPts);
                    }

                    long ptsToWrite = (long)Math.Round(currentPtsMs);
                    recorder.WriteVideoFrame(frame, overridePtsMs: ptsToWrite);

                    // Stop once requested media duration is reached
                    long mediaSpanMs = Math.Max(
                        ptsToWrite,
                        lastBlockUnix > firstBlockUnix ? (lastBlockUnix - firstBlockUnix) * 1000L : 0L);

                    if (mediaSpanMs >= targetDurationMs + 500L)
                    {
                        reachedTargetEnd = true;
                        try { channelCts.Cancel(); } catch { }
                    }
                }
            }

            void OnAudioFrame(EncodedAudioFrame audio)
            {
                if (!request.IncludeAudio || audio.ChannelIndex != channelIndex)
                    return;
                if (channelCts.IsCancellationRequested)
                    return;

                lock (frameLock)
                {
                    if (!channelCts.IsCancellationRequested && recorder is not null && hasStartedRecording)
                    {
                        Volatile.Write(ref lastPacketTicks, DateTime.UtcNow.Ticks);
                        recorder.WriteAudioFrame(audio);
                    }
                }
            }

            void OnStatus(StreamStatusUpdate status)
            {
                latestStatus = status.Message;
            }

            void OnNativeProgress(double pct, long bytes, string message)
            {
                lock (frameLock)
                {
                    if (!string.IsNullOrWhiteSpace(message))
                        nativeStatus = message;
                    if (pct > nativePercent)
                        nativePercent = Math.Clamp(pct, 0, 100);
                    if (bytes > nativeBytes)
                        nativeBytes = bytes;
                    if (bytes > 0 || pct > 0)
                    {
                        nativeHasData = true;
                        Volatile.Write(ref lastPacketTicks, DateTime.UtcNow.Ticks);
                    }
                }
            }

            // Watchdog + live progress reporter (250ms interval for smooth UI progress bars)
            var watchdogTask = Task.Run(async () =>
            {
                try
                {
                    while (!channelCts.IsCancellationRequested)
                    {
                        await Task.Delay(250, channelCts.Token).ConfigureAwait(false);

                        long frames;
                        long bytes;
                        long mediaUnix;
                        long ptsMs;
                        bool started;
                        bool hsActive;
                        bool hsHasData;
                        double hsPct;
                        long hsBytes;
                        string? hsMsg;
                        lock (frameLock)
                        {
                            started = hasStartedRecording;
                            frames = recorder?.VideoFramesWritten ?? 0;
                            bytes = recorder?.VideoBytesWritten ?? 0;
                            mediaUnix = lastBlockUnix > 0 ? lastBlockUnix : startUnix;
                            ptsMs = recorder?.LastVideoPtsMs ?? 0;
                            hsActive = usedNativeHighSpeed;
                            hsHasData = nativeHasData;
                            hsPct = nativePercent;
                            hsBytes = nativeBytes;
                            hsMsg = nativeStatus;
                        }

                        var idleSec = (DateTime.UtcNow - new DateTime(Volatile.Read(ref lastPacketTicks), DateTimeKind.Utc)).TotalSeconds;

                        if (!started)
                        {
                            // Native file-download APIs (e.g. Hikvision NET_DVR_GetFileByTime_V40) report progress
                            // directly before remuxing frames into Mp4RemuxRecorder
                            if (hsActive && hsHasData)
                            {
                                double estSpeed = wallClock.Elapsed.TotalSeconds > 0.5 && hsPct > 0.5
                                    ? ((hsPct / 100.0) * targetDurationSec) / wallClock.Elapsed.TotalSeconds
                                    : 0.0;
                                onChannelProgress(new RemoteBackupChannelProgress(
                                    channelIndex, RemoteBackupChannelState.Downloading,
                                    Math.Clamp(hsPct, 0, 99.5), frames, hsBytes, estSpeed, startUnix, outputPath,
                                    string.IsNullOrWhiteSpace(hsMsg)
                                        ? $"⚡ 原生高速下載中 {hsPct:F0}% · {hsBytes / (1024.0 * 1024.0):F1} MB"
                                        : hsMsg));
                                continue;
                            }

                            if (!hsActive && wallClock.Elapsed.TotalSeconds >= 18.0)
                            {
                                timedOutNoData = true;
                                try { channelCts.Cancel(); } catch { }
                                break;
                            }

                            onChannelProgress(new RemoteBackupChannelProgress(
                                channelIndex, RemoteBackupChannelState.Downloading, 0, 0, 0, 0, startUnix, outputPath,
                                !string.IsNullOrWhiteSpace(hsMsg)
                                    ? hsMsg
                                    : (string.IsNullOrWhiteSpace(latestStatus) ? "等待遠端主機回傳錄影關鍵幀..." : latestStatus)));
                            continue;
                        }

                        // If DVR finished streaming the requested range and stopped sending packets for 6s -> clean EOF
                        if (!hsActive && idleSec >= 6.0)
                        {
                            reachedIdleEof = true;
                            try { channelCts.Cancel(); } catch { }
                            break;
                        }

                        long mediaElapsedMs = Math.Max(
                            ptsMs,
                            mediaUnix > startUnix ? (mediaUnix - startUnix) * 1000L : 0L);
                        double mediaPct = Math.Clamp(mediaElapsedMs * 100.0 / targetDurationMs, 0.0, 99.5);
                        double pct = hsActive && hsPct > mediaPct ? Math.Clamp(hsPct, 0.0, 99.5) : mediaPct;
                        long displayBytes = Math.Max(bytes, hsBytes);
                        double speed = wallClock.Elapsed.TotalSeconds > 0.5
                            ? ((pct / 100.0) * targetDurationSec) / wallClock.Elapsed.TotalSeconds
                            : 0.0;
                        var mediaLocal = DateTimeOffset.FromUnixTimeSeconds(mediaUnix).LocalDateTime;
                        var mb = displayBytes / (1024.0 * 1024.0);
                        var speedTag = speed >= 0.2 ? $" ({speed:F1}x)" : "";
                        var prefix = hsActive ? "⚡ 高速下載中" : "下載中";

                        onChannelProgress(new RemoteBackupChannelProgress(
                            channelIndex, RemoteBackupChannelState.Downloading, pct, frames, displayBytes, speed, mediaUnix, outputPath,
                            $"{prefix} {pct:F0}% · {mediaLocal:HH:mm:ss} · {mb:F1} MB{speedTag}"));
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            Exception? streamError = null;
            try
            {
                bool handledByHighSpeed = false;
                if (client is IDvrHighSpeedBackupClient hsClient)
                {
                    lock (frameLock) { usedNativeHighSpeed = true; }
                    try
                    {
                        handledByHighSpeed = await hsClient.TryHighSpeedBackupAsync(
                            request.Endpoint,
                            channelIndex,
                            request.Quality,
                            startUnix,
                            endUnix,
                            request.IncludeAudio,
                            OnVideoFrame,
                            request.IncludeAudio ? OnAudioFrame : null,
                            OnNativeProgress,
                            channelCts.Token).ConfigureAwait(false);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (channelCts.IsCancellationRequested)
                    {
                        handledByHighSpeed = true;
                    }
                    catch when (!hasStartedRecording && !nativeHasData)
                    {
                        // Gracefully fall back to standard playback stream if native high-speed mode failed before data
                        handledByHighSpeed = false;
                    }
                }

                if (!handledByHighSpeed && !channelCts.IsCancellationRequested)
                {
                    lock (frameLock)
                    {
                        usedNativeHighSpeed = false;
                        nativeStatus = null;
                        latestStatus = "改用標準回放模式下載中...";
                    }
                    wallClock.Restart();
                    Volatile.Write(ref lastPacketTicks, DateTime.UtcNow.Ticks);

                    IReadOnlyCollection<int> audioList = request.IncludeAudio ? [channelIndex] : Array.Empty<int>();
                    await client.StreamAsync(
                        request.Endpoint,
                        [channelIndex],
                        audioList,
                        request.Quality,
                        OnVideoFrame,
                        request.IncludeAudio ? OnAudioFrame : null,
                        OnStatus,
                        channelCts.Token,
                        playbackStartUnix: startUnix,
                        playbackEndUnix: endUnix).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (channelCts.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (reachedTargetEnd || reachedIdleEof)
            {
                // Cleanly ignore trailing socket errors after target range already completed
                _ = ex;
            }
            catch (Exception ex)
            {
                streamError = ex;
            }

            try { channelCts.Cancel(); } catch { }
            await watchdogTask.ConfigureAwait(false);

            long writtenFrames = 0;
            lock (frameLock)
            {
                writtenFrames = recorder?.VideoFramesWritten ?? 0;
                recorder?.Dispose();
                recorder = null;
            }

            long finalFileBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0;

            if (outerCt.IsCancellationRequested)
            {
                if (writtenFrames == 0 || finalFileBytes < 1024)
                {
                    TryDeleteFile(outputPath);
                    var cancelEmpty = new RemoteBackupChannelProgress(
                        channelIndex, RemoteBackupChannelState.Cancelled, 0, 0, 0, 0, startUnix, string.Empty, "使用者已取消");
                    onChannelProgress(cancelEmpty);
                    return cancelEmpty;
                }

                var partialMb = finalFileBytes / (1024.0 * 1024.0);
                var cancelPartial = new RemoteBackupChannelProgress(
                    channelIndex, RemoteBackupChannelState.Cancelled, 100, writtenFrames, finalFileBytes, 0, lastBlockUnix, outputPath,
                    $"已停止（保留已下載片段：{partialMb:F2} MB）");
                onChannelProgress(cancelPartial);
                return cancelPartial;
            }

            if (streamError is not null && writtenFrames == 0)
            {
                TryDeleteFile(outputPath);
                var failProg = new RemoteBackupChannelProgress(
                    channelIndex, RemoteBackupChannelState.Failed, 0, 0, 0, 0, startUnix, string.Empty,
                    $"失敗：{streamError.Message}");
                onChannelProgress(failProg);
                return failProg;
            }

            if (writtenFrames == 0 || finalFileBytes < 1024 || timedOutNoData)
            {
                TryDeleteFile(outputPath);
                var noDataProg = new RemoteBackupChannelProgress(
                    channelIndex, RemoteBackupChannelState.NoRecording, 100, 0, 0, 0, startUnix, string.Empty,
                    "該時間區段無錄影資料");
                onChannelProgress(noDataProg);
                return noDataProg;
            }

            var finalMb = finalFileBytes / (1024.0 * 1024.0);
            var doneProg = new RemoteBackupChannelProgress(
                channelIndex, RemoteBackupChannelState.Completed, 100, writtenFrames, finalFileBytes, 0, lastBlockUnix, outputPath,
                $"✅ 完成 · {finalMb:F2} MB（{writtenFrames} 幀 · {Path.GetFileName(outputPath)}）");
            onChannelProgress(doneProg);
            return doneProg;
        }
        finally
        {
            lock (frameLock)
            {
                recorder?.Dispose();
                recorder = null;
            }
        }
    }

    private sealed class MultiChannelRecorderSlot
    {
        public required int ChannelIndex { get; init; }
        public required string OutputPath { get; init; }
        public Mp4RemuxRecorder? Recorder { get; set; }
        public long FirstBlockUnix { get; set; }
        public long LastBlockUnix { get; set; }
        public long ContinuousGapOffsetSec { get; set; }
        public int FramesInCurrentSec { get; set; }
        public double EstimatedFps { get; set; } = 15.0;
        public double CurrentPtsMs { get; set; }
        public double CurrentSecBaseMs { get; set; }
        public bool HasStarted { get; set; }
        public bool ReachedTargetEnd { get; set; }
    }

    private async Task<RemoteBackupSummary?> TryBackupMultiChannelHighSpeedAsync(
        RemoteBackupRequest request,
        long startUnix,
        long endUnix,
        string outputDir,
        Stopwatch overallClock,
        Action<RemoteBackupOverallProgress>? onProgress,
        CancellationToken outerCt)
    {
        await using var client = _clientFactory(request.Endpoint.Protocol);
        if (client is not IDvrMultiChannelHighSpeedBackupClient mcClient)
            return null;

        // Fast probe: OmniTunnelStreamClientWrapper implements IDvrMultiChannelHighSpeedBackupClient
        // for transparency, so check protocol first (only iCatch HTTP & TUTK P2P multiplex multi-channel).
        if (request.Endpoint.Protocol is not (DvrProtocolType.ICatchHttp or DvrProtocolType.TutkP2p))
            return null;

        long targetDurationSec = Math.Max(1, endUnix - startUnix);
        long targetDurationMs = targetDurationSec * 1000L;
        int totalChannels = request.ChannelIndices.Count;

        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var stateLock = new Lock();
        var slots = new Dictionary<int, MultiChannelRecorderSlot>();
        foreach (var ch in request.ChannelIndices)
        {
            var outPath = BuildUniqueOutputPath(outputDir, request.Endpoint.DisplayLabel, ch, request.StartLocal, request.EndLocal);
            slots[ch] = new MultiChannelRecorderSlot
            {
                ChannelIndex = ch,
                OutputPath = outPath,
                Recorder = new Mp4RemuxRecorder(
                    outPath,
                    enableNoiseReduction: request.EnableAudioNoiseReduction,
                    includeAudio: request.IncludeAudio,
                    useFastStart: true)
            };
        }

        long lastPacketTicks = DateTime.UtcNow.Ticks;
        bool anyChannelStarted = false;
        string? latestStatus = $"⚡ 正在啟動 {totalChannels} 路並行高速下載...";

        try
        {
            void OnVideoFrame(EncodedVideoFrame frame)
            {
                if (frame.Payload.Length == 0 || batchCts.IsCancellationRequested)
                    return;

                lock (stateLock)
                {
                    if (batchCts.IsCancellationRequested || !slots.TryGetValue(frame.ChannelIndex, out var slot) || slot.Recorder is null || slot.ReachedTargetEnd)
                        return;

                    Volatile.Write(ref lastPacketTicks, DateTime.UtcNow.Ticks);

                    if (!slot.HasStarted)
                    {
                        if (!frame.IsKeyFrame)
                            return;

                        slot.HasStarted = true;
                        anyChannelStarted = true;
                        if (frame.Fps is >= 1 and <= 60)
                            slot.EstimatedFps = frame.Fps;

                        slot.FirstBlockUnix = frame.BlockTimestampUnix > 1_000_000_000 ? frame.BlockTimestampUnix : startUnix;
                        slot.LastBlockUnix = slot.FirstBlockUnix;
                        slot.FramesInCurrentSec = 1;
                        slot.CurrentSecBaseMs = 0;
                        slot.CurrentPtsMs = 0;
                        slot.Recorder.WriteVideoFrame(frame, overridePtsMs: 0);
                        return;
                    }

                    if (frame.Fps is >= 1 and <= 60)
                        slot.EstimatedFps = frame.Fps;

                    long blockUnix = frame.BlockTimestampUnix > 1_000_000_000 ? frame.BlockTimestampUnix : slot.LastBlockUnix;
                    bool clockAligned = slot.FirstBlockUnix >= startUnix - 3600 && slot.FirstBlockUnix <= endUnix + 3600;
                    if (clockAligned && blockUnix > endUnix + 1 && slot.Recorder.VideoFramesWritten >= 10)
                    {
                        slot.ReachedTargetEnd = true;
                        if (slots.Values.All(s => s.ReachedTargetEnd))
                        {
                            try { batchCts.Cancel(); } catch { }
                        }
                        return;
                    }

                    if (blockUnix > slot.LastBlockUnix)
                    {
                        if (frame.Fps <= 0 && slot.FramesInCurrentSec is >= 4 and <= 60)
                            slot.EstimatedFps = slot.EstimatedFps * 0.6 + slot.FramesInCurrentSec * 0.4;

                        long deltaSec = blockUnix - slot.LastBlockUnix;
                        if (deltaSec > 5)
                            slot.ContinuousGapOffsetSec += (deltaSec - 1);

                        slot.LastBlockUnix = blockUnix;
                        slot.FramesInCurrentSec = 1;

                        double nextSecBase = Math.Max(0.0, (blockUnix - slot.FirstBlockUnix - slot.ContinuousGapOffsetSec) * 1000.0);
                        slot.CurrentSecBaseMs = Math.Max(slot.CurrentSecBaseMs + 100.0, nextSecBase);
                        slot.CurrentPtsMs = Math.Max(slot.CurrentPtsMs + (1000.0 / Math.Clamp(slot.EstimatedFps, 5.0, 60.0)), slot.CurrentSecBaseMs);
                    }
                    else
                    {
                        slot.FramesInCurrentSec++;
                        double stepMs = 1000.0 / Math.Clamp(slot.EstimatedFps, 5.0, 60.0);
                        double nextPts = slot.CurrentPtsMs + stepMs;
                        if (slot.LastBlockUnix > slot.FirstBlockUnix)
                            nextPts = Math.Min(nextPts, slot.CurrentSecBaseMs + 995.0);
                        slot.CurrentPtsMs = Math.Max(slot.CurrentPtsMs + 1.0, nextPts);
                    }

                    long ptsToWrite = (long)Math.Round(slot.CurrentPtsMs);
                    slot.Recorder.WriteVideoFrame(frame, overridePtsMs: ptsToWrite);

                    long mediaSpanMs = Math.Max(
                        ptsToWrite,
                        slot.LastBlockUnix > slot.FirstBlockUnix ? (slot.LastBlockUnix - slot.FirstBlockUnix) * 1000L : 0L);

                    if (mediaSpanMs >= targetDurationMs + 500L)
                    {
                        slot.ReachedTargetEnd = true;
                        if (slots.Values.All(s => s.ReachedTargetEnd))
                        {
                            try { batchCts.Cancel(); } catch { }
                        }
                    }
                }
            }

            void OnAudioFrame(EncodedAudioFrame audio)
            {
                if (!request.IncludeAudio || batchCts.IsCancellationRequested)
                    return;

                lock (stateLock)
                {
                    if (!batchCts.IsCancellationRequested &&
                        slots.TryGetValue(audio.ChannelIndex, out var slot) &&
                        slot.Recorder is not null &&
                        slot.HasStarted &&
                        !slot.ReachedTargetEnd)
                    {
                        Volatile.Write(ref lastPacketTicks, DateTime.UtcNow.Ticks);
                        slot.Recorder.WriteAudioFrame(audio);
                    }
                }
            }

            void OnStatus(StreamStatusUpdate status)
            {
                latestStatus = status.Message;
            }

            var watchdogTask = Task.Run(async () =>
            {
                try
                {
                    while (!batchCts.IsCancellationRequested)
                    {
                        await Task.Delay(250, batchCts.Token).ConfigureAwait(false);

                        double idleSec = (DateTime.UtcNow - new DateTime(Volatile.Read(ref lastPacketTicks), DateTimeKind.Utc)).TotalSeconds;
                        List<(int Ch, double Pct, long Frames, long Bytes, long MediaUnix, bool Started, bool Done, string Path)> snap;
                        bool anyStarted;
                        lock (stateLock)
                        {
                            anyStarted = anyChannelStarted;
                            snap = slots.Values.Select(s =>
                            {
                                long pts = s.Recorder?.LastVideoPtsMs ?? 0;
                                long mUnix = s.LastBlockUnix > 0 ? s.LastBlockUnix : startUnix;
                                long spanMs = Math.Max(pts, mUnix > startUnix ? (mUnix - startUnix) * 1000L : 0L);
                                double pct = s.ReachedTargetEnd ? 100.0 : (s.HasStarted ? Math.Clamp(spanMs * 100.0 / targetDurationMs, 0, 99.5) : 0);
                                return (s.ChannelIndex, pct, s.Recorder?.VideoFramesWritten ?? 0, s.Recorder?.VideoBytesWritten ?? 0, mUnix, s.HasStarted, s.ReachedTargetEnd, s.OutputPath);
                            }).ToList();
                        }

                        if (!anyStarted && overallClock.Elapsed.TotalSeconds >= 16.0)
                        {
                            try { batchCts.Cancel(); } catch { }
                            break;
                        }

                        if (anyStarted && idleSec >= 6.0)
                        {
                            try { batchCts.Cancel(); } catch { }
                            break;
                        }

                        double overallPct = snap.Count > 0 ? snap.Average(x => x.Pct) : 0;
                        long sumBytes = snap.Sum(x => x.Bytes);
                        int doneCount = snap.Count(x => x.Done);
                        double effectiveSpeed = overallClock.Elapsed.TotalSeconds > 0.5 && overallPct > 0.5
                            ? ((overallPct / 100.0) * targetDurationSec * totalChannels) / overallClock.Elapsed.TotalSeconds
                            : 0.0;

                        TimeSpan? eta = null;
                        if (anyStarted && overallPct is >= 2.0 and < 99.9 && overallClock.Elapsed.TotalSeconds >= 1.5)
                        {
                            double remSec = overallClock.Elapsed.TotalSeconds * ((100.0 - overallPct) / overallPct);
                            if (double.IsFinite(remSec) && remSec is >= 0 and <= 86400 * 2)
                                eta = TimeSpan.FromSeconds(remSec);
                        }

                        foreach (var s in snap)
                        {
                            var mediaLocal = DateTimeOffset.FromUnixTimeSeconds(s.MediaUnix).LocalDateTime;
                            var mb = s.Bytes / (1024.0 * 1024.0);
                            var msg = s.Done
                                ? $"✅ 完成 · {mb:F1} MB"
                                : s.Started
                                    ? $"⚡ 並行高速下載 {s.Pct:F0}% · {mediaLocal:HH:mm:ss} · {mb:F1} MB"
                                    : (string.IsNullOrWhiteSpace(latestStatus) ? "等待關鍵幀..." : latestStatus);

                            var chProg = new RemoteBackupChannelProgress(
                                s.Ch,
                                s.Done ? RemoteBackupChannelState.Completed : RemoteBackupChannelState.Downloading,
                                s.Pct, s.Frames, s.Bytes, effectiveSpeed, s.MediaUnix, s.Path, msg);

                            onProgress?.Invoke(new RemoteBackupOverallProgress(
                                CompletedChannels: doneCount,
                                TotalChannels: totalChannels,
                                CurrentChannelIndex: s.Ch,
                                OverallPercent: Math.Clamp(overallPct, 0, 100),
                                IsIndeterminate: !anyStarted,
                                TotalBytesSoFar: sumBytes,
                                CurrentSpeedMultiplier: effectiveSpeed,
                                Elapsed: overallClock.Elapsed,
                                EstimatedRemaining: eta,
                                StatusMessage: $"⚡ 多路並行高速下載中（{totalChannels} 路同時 · {overallPct:F0}% · {sumBytes / (1024.0 * 1024.0):F1} MB）",
                                ChannelProgress: chProg));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            bool handled = false;
            try
            {
                handled = await mcClient.TryHighSpeedBackupMultiChannelAsync(
                    request.Endpoint,
                    request.ChannelIndices,
                    request.Quality,
                    startUnix,
                    endUnix,
                    request.IncludeAudio,
                    OnVideoFrame,
                    request.IncludeAudio ? OnAudioFrame : null,
                    OnStatus,
                    batchCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (batchCts.IsCancellationRequested)
            {
                handled = true;
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch
            {
                handled = anyChannelStarted;
            }

            try { batchCts.Cancel(); } catch { }
            await watchdogTask.ConfigureAwait(false);

            // If complete=1 was rejected before any channel received frames (and user didn't cancel),
            // clean up empty recorders and return null so caller falls back to standard per-channel mode.
            if (!handled && !anyChannelStarted && !outerCt.IsCancellationRequested)
            {
                lock (stateLock)
                {
                    foreach (var s in slots.Values)
                    {
                        s.Recorder?.Dispose();
                        s.Recorder = null;
                        TryDeleteFile(s.OutputPath);
                    }
                }
                return null;
            }

            int succeeded = 0, noData = 0;
            long totalBytes = 0;
            var savedFiles = new List<string>();
            bool wasCancelled = outerCt.IsCancellationRequested;

            lock (stateLock)
            {
                foreach (var s in slots.Values)
                {
                    long writtenFrames = s.Recorder?.VideoFramesWritten ?? 0;
                    s.Recorder?.Dispose();
                    s.Recorder = null;

                    long fileBytes = File.Exists(s.OutputPath) ? new FileInfo(s.OutputPath).Length : 0;
                    RemoteBackupChannelProgress finalProg;

                    if (wasCancelled)
                    {
                        if (writtenFrames > 0 && fileBytes >= 1024)
                        {
                            totalBytes += fileBytes;
                            savedFiles.Add(s.OutputPath);
                            finalProg = new RemoteBackupChannelProgress(
                                s.ChannelIndex, RemoteBackupChannelState.Cancelled, 100, writtenFrames, fileBytes, 0, s.LastBlockUnix, s.OutputPath,
                                $"已停止（保留已下載片段：{fileBytes / (1024.0 * 1024.0):F2} MB）");
                        }
                        else
                        {
                            TryDeleteFile(s.OutputPath);
                            finalProg = new RemoteBackupChannelProgress(
                                s.ChannelIndex, RemoteBackupChannelState.Cancelled, 0, 0, 0, 0, startUnix, string.Empty, "使用者已取消");
                        }
                    }
                    else if (writtenFrames == 0 || fileBytes < 1024)
                    {
                        noData++;
                        TryDeleteFile(s.OutputPath);
                        finalProg = new RemoteBackupChannelProgress(
                            s.ChannelIndex, RemoteBackupChannelState.NoRecording, 100, 0, 0, 0, startUnix, string.Empty,
                            "該時間區段無錄影資料");
                    }
                    else
                    {
                        succeeded++;
                        totalBytes += fileBytes;
                        savedFiles.Add(s.OutputPath);
                        finalProg = new RemoteBackupChannelProgress(
                            s.ChannelIndex, RemoteBackupChannelState.Completed, 100, writtenFrames, fileBytes, 0, s.LastBlockUnix, s.OutputPath,
                            $"✅ 完成 · {fileBytes / (1024.0 * 1024.0):F2} MB（{writtenFrames} 幀 · {Path.GetFileName(s.OutputPath)}）");
                    }

                    onProgress?.Invoke(new RemoteBackupOverallProgress(
                        CompletedChannels: totalChannels,
                        TotalChannels: totalChannels,
                        CurrentChannelIndex: s.ChannelIndex,
                        OverallPercent: wasCancelled ? 0 : 100,
                        IsIndeterminate: false,
                        TotalBytesSoFar: totalBytes,
                        CurrentSpeedMultiplier: 0,
                        Elapsed: overallClock.Elapsed,
                        EstimatedRemaining: TimeSpan.Zero,
                        StatusMessage: $"CH{s.ChannelIndex + 1:D2}：{finalProg.Message}",
                        ChannelProgress: finalProg));
                }
            }

            return new RemoteBackupSummary(succeeded, noData, 0, wasCancelled, totalBytes, savedFiles);
        }
        finally
        {
            lock (stateLock)
            {
                foreach (var s in slots.Values)
                {
                    s.Recorder?.Dispose();
                    s.Recorder = null;
                }
            }
        }
    }

    private static string BuildUniqueOutputPath(
        string outputDir,
        string siteName,
        int channelIndex,
        DateTime startLocal,
        DateTime endLocal)
    {
        var safeSite = SanitizeFileName(siteName);
        var rangeTag = startLocal.Date == endLocal.Date
            ? $"{startLocal:yyyyMMdd_HHmmss}-{endLocal:HHmmss}"
            : $"{startLocal:yyyyMMdd_HHmmss}-{endLocal:yyyyMMdd_HHmmss}";

        var baseName = $"{safeSite}_CH{channelIndex + 1:D2}_{rangeTag}";
        var candidate = Path.Combine(outputDir, baseName + ".mp4");
        int suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(outputDir, $"{baseName}_{suffix}.mp4");
            suffix++;
        }
        return candidate;
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "DVR";

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "DVR" : cleaned;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
