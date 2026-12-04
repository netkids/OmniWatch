using System.Diagnostics;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

public sealed record AutoRecordingCompletedEventArgs(
    string EndpointId,
    int ChannelIndex,
    long StartUnix,
    long EndUnix,
    string OutputPath);

/// <summary>
/// Per-channel 10-second circular pre-buffer &amp; AI event-triggered MP4 recorder.
/// Continuously caches raw encoded H.264/H.265 + audio packets in RAM (zero CPU overhead).
/// When an AI event (person / vehicle / license plate) triggers, flushes from the earliest
/// buffered keyframe (~5-10 seconds BEFORE the event) into an MP4 file with noise-reduced AAC audio,
/// continues recording while events persist, and automatically finalizes 10 seconds after the last trigger.
/// </summary>
public sealed class PreBufferEventRecorder : IDisposable
{
    private readonly record struct BufferedVideo(EncodedVideoFrame Frame, long ArrivalMs);
    private readonly record struct BufferedAudio(EncodedAudioFrame Frame, long ArrivalMs);

    private readonly Lock _lock = new();
    private readonly Queue<BufferedVideo> _videoRing = new(256);
    private readonly Queue<BufferedAudio> _audioRing = new(512);
    private readonly double _preBufferSeconds;
    private readonly double _postRecordSeconds;
    private readonly int _maxBufferBytes;

    private int _currentBufferBytes;
    private Mp4RemuxRecorder? _activeRecorder;
    private long _recordingOriginMs;
    private long _recordingStartUnix;
    private long _recordingDeadlineMs;
    private string _activeEndpointId = string.Empty;
    private int _activeChannelIndex;
    private bool _disposed;

    public bool IsAutoRecording
    {
        get
        {
            lock (_lock)
                return _activeRecorder is not null;
        }
    }

    public string? ActiveOutputPath
    {
        get
        {
            lock (_lock)
                return _activeRecorder?.OutputPath;
        }
    }

    /// <summary>Raised when an auto-recorded event clip finishes and is safely flushed to disk.</summary>
    public event Action<AutoRecordingCompletedEventArgs>? RecordingCompleted;

    /// <summary>Raised when auto-recording state starts or stops (for UI "AI REC" indicator).</summary>
    public event Action<bool>? RecordingStateChanged;

    public PreBufferEventRecorder(
        double preBufferSeconds = 10.0,
        double postRecordSeconds = 10.0,
        int maxBufferBytes = 12 * 1024 * 1024)
    {
        _preBufferSeconds = Math.Clamp(preBufferSeconds, 3.0, 20.0);
        _postRecordSeconds = Math.Clamp(postRecordSeconds, 4.0, 60.0);
        _maxBufferBytes = Math.Max(2 * 1024 * 1024, maxBufferBytes);
    }

    private static long NowMs() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    /// <summary>
    /// Feeds every live video packet into the pre-buffer ring (and active MP4 recorder if triggered).
    /// </summary>
    public void PushVideoFrame(EncodedVideoFrame frame, bool keepPreBuffer)
    {
        if (_disposed || frame.Payload.Length == 0)
            return;

        AutoRecordingCompletedEventArgs? completed = null;
        bool stateChangedToFalse = false;
        long nowMs = NowMs();

        lock (_lock)
        {
            if (_disposed) return;

            if (keepPreBuffer)
            {
                _videoRing.Enqueue(new BufferedVideo(frame, nowMs));
                _currentBufferBytes += frame.Payload.Length;
                TrimBuffersLocked(nowMs);
            }
            else if (_videoRing.Count > 0 || _audioRing.Count > 0)
            {
                ClearBuffersLocked();
            }

            if (_activeRecorder is not null)
            {
                long ptsMs = Math.Max(0, nowMs - _recordingOriginMs);
                _activeRecorder.WriteVideoFrame(frame, ptsMs);

                if (nowMs >= _recordingDeadlineMs)
                {
                    completed = FinalizeRecorderLocked();
                    stateChangedToFalse = true;
                }
            }
        }

        if (stateChangedToFalse)
            RecordingStateChanged?.Invoke(false);
        if (completed is not null)
            RecordingCompleted?.Invoke(completed);
    }

    /// <summary>
    /// Feeds every live audio packet into the pre-buffer ring (and active MP4 recorder if triggered).
    /// </summary>
    public void PushAudioFrame(EncodedAudioFrame frame, bool keepPreBuffer)
    {
        if (_disposed || frame.Payload.Length == 0)
            return;

        long nowMs = NowMs();
        lock (_lock)
        {
            if (_disposed) return;

            if (keepPreBuffer)
            {
                _audioRing.Enqueue(new BufferedAudio(frame, nowMs));
                _currentBufferBytes += frame.Payload.Length;
                TrimBuffersLocked(nowMs);
            }

            if (_activeRecorder is not null)
            {
                _activeRecorder.WriteAudioFrame(frame);
            }
        }
    }

    /// <summary>
    /// Triggers (or extends) an AI event MP4 recording starting from the earliest buffered keyframe.
    /// </summary>
    public void TriggerEventRecording(
        string endpointId,
        int channelIndex,
        string outputDirectory,
        string filePrefix,
        bool enableNoiseReduction)
    {
        if (_disposed || !FFmpegBootstrap.IsInitialized)
            return;

        bool startedNow = false;
        long nowMs = NowMs();
        long newDeadlineMs = nowMs + (long)(_postRecordSeconds * 1000);

        lock (_lock)
        {
            if (_disposed) return;

            if (_activeRecorder is not null)
            {
                // Extend existing recording window
                _recordingDeadlineMs = Math.Max(_recordingDeadlineMs, newDeadlineMs);
                _activeRecorder.NoiseReductionEnabled = enableNoiseReduction;
                return;
            }

            var safePrefix = SanitizeFileName(filePrefix);
            var dayDir = Path.Combine(outputDirectory, DateTime.Now.ToString("yyyyMMdd"));
            Directory.CreateDirectory(dayDir);
            var filePath = Path.Combine(dayDir, $"{safePrefix}_{DateTime.Now:HHmmss}_AI.mp4");

            var recorder = new Mp4RemuxRecorder(filePath, enableNoiseReduction);
            _activeRecorder = recorder;
            _activeEndpointId = endpointId;
            _activeChannelIndex = channelIndex;
            _recordingDeadlineMs = newDeadlineMs;

            // Flush pre-buffered video from the earliest buffered keyframe (up to ~10s before the event)
            var bufferedVideos = _videoRing.ToArray();
            int firstKeyIdx = -1;
            for (int i = 0; i < bufferedVideos.Length; i++)
            {
                if (bufferedVideos[i].Frame.IsKeyFrame)
                {
                    firstKeyIdx = i;
                    break;
                }
            }

            if (firstKeyIdx >= 0)
            {
                _recordingOriginMs = bufferedVideos[firstKeyIdx].ArrivalMs;
                long preSeconds = Math.Max(0, (nowMs - _recordingOriginMs) / 1000);
                _recordingStartUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - preSeconds;

                // Interleave buffered video and audio in chronological arrival order
                var bufferedAudios = _audioRing.Where(a => a.ArrivalMs >= _recordingOriginMs).ToArray();
                int vIdx = firstKeyIdx;
                int aIdx = 0;

                while (vIdx < bufferedVideos.Length || aIdx < bufferedAudios.Length)
                {
                    bool writeVideo = aIdx >= bufferedAudios.Length ||
                        (vIdx < bufferedVideos.Length && bufferedVideos[vIdx].ArrivalMs <= bufferedAudios[aIdx].ArrivalMs);

                    if (writeVideo)
                    {
                        var bv = bufferedVideos[vIdx++];
                        long ptsMs = Math.Max(0, bv.ArrivalMs - _recordingOriginMs);
                        recorder.WriteVideoFrame(bv.Frame, ptsMs);
                    }
                    else
                    {
                        var ba = bufferedAudios[aIdx++];
                        recorder.WriteAudioFrame(ba.Frame);
                    }
                }
            }
            else
            {
                _recordingOriginMs = nowMs;
                _recordingStartUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }

            startedNow = true;
        }

        if (startedNow)
            RecordingStateChanged?.Invoke(true);
    }

    public void StopActiveRecording()
    {
        AutoRecordingCompletedEventArgs? completed = null;
        bool wasRecording = false;

        lock (_lock)
        {
            if (_activeRecorder is not null)
            {
                completed = FinalizeRecorderLocked();
                wasRecording = true;
            }
        }

        if (wasRecording)
            RecordingStateChanged?.Invoke(false);
        if (completed is not null)
            RecordingCompleted?.Invoke(completed);
    }

    public void ClearBuffers()
    {
        lock (_lock)
            ClearBuffersLocked();
    }

    private AutoRecordingCompletedEventArgs? FinalizeRecorderLocked()
    {
        if (_activeRecorder is null) return null;

        var path = _activeRecorder.OutputPath;
        var epId = _activeEndpointId;
        var ch = _activeChannelIndex;
        var startUnix = _recordingStartUnix;
        var endUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try { _activeRecorder.Dispose(); } catch { }
        _activeRecorder = null;

        if (File.Exists(path) && new FileInfo(path).Length > 1024)
            return new AutoRecordingCompletedEventArgs(epId, ch, startUnix, endUnix, path);

        // Clean up empty stub if no keyframe ever arrived
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        return null;
    }

    private void TrimBuffersLocked(long nowMs)
    {
        long cutoffMs = nowMs - (long)(_preBufferSeconds * 1000);

        while (_videoRing.Count > 0 && (_videoRing.Peek().ArrivalMs < cutoffMs || _currentBufferBytes > _maxBufferBytes))
        {
            var dropped = _videoRing.Dequeue();
            _currentBufferBytes -= dropped.Frame.Payload.Length;
        }

        while (_audioRing.Count > 0 && (_audioRing.Peek().ArrivalMs < cutoffMs || _currentBufferBytes > _maxBufferBytes))
        {
            var dropped = _audioRing.Dequeue();
            _currentBufferBytes -= dropped.Frame.Payload.Length;
        }

        if (_currentBufferBytes < 0) _currentBufferBytes = 0;
    }

    private void ClearBuffersLocked()
    {
        _videoRing.Clear();
        _audioRing.Clear();
        _currentBufferBytes = 0;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return sb.Length == 0 ? "CAM" : sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopActiveRecording();
        ClearBuffers();
    }
}
