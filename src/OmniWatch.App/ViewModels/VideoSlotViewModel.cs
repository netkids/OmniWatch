using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OmniWatch.AI.Models;
using OmniWatch.AI.Services;
using OmniWatch.Core.Models;
using OmniWatch.Media;

namespace OmniWatch.App.ViewModels;

public sealed partial class VideoSlotViewModel : ObservableObject, IAsyncDisposable
{
    private sealed record BufferedSharpFrame(byte[] BgraData, int Width, int Height, long TimestampUnix, double Sharpness);

    private readonly bool _preferHardware;
    private readonly PreBufferEventRecorder _preBufferRecorder = new();
    private readonly Lock _sharpBufferLock = new();
    private readonly Queue<BufferedSharpFrame> _recentSharpFrames = new(12);
    private SlotDecodePipeline? _pipeline;
    private Mp4RemuxRecorder? _recorder;
    private DecodedBgraFrame? _pendingFrame;
    private int _renderScheduled;
    private WriteableBitmap? _bitmap;
    private string _endpointDisplayName = string.Empty;
    private IReadOnlyList<DetectedBox> _aiDetectedBoxes = [];
    private DateTime _aiBoxesUpdatedUtc = DateTime.MinValue;
    private long _lastObservedTimestampUnix;

    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
    private int _frameCounter;

    public int SlotIndex { get; }
    public bool KeepPreBuffer { get; set; }

    public Func<string, int, bool>? ShouldSampleForAi { get; set; }
    public Action<string, string, int, byte[], int, int, long>? SubmitFrameForAi { get; set; }

    public event Action? FrameSurfaceUpdated;
    public event Action<long>? PlaybackTimestampObserved;
    public event Action<IReadOnlyList<DetectedBox>, Stretch, PixelSize>? AiOverlayUpdated;
    public event Action<AutoRecordingCompletedEventArgs>? AutoRecordingCompleted;

    [ObservableProperty] private string? _endpointId;
    [ObservableProperty] private int _channelIndex = -1;
    [ObservableProperty] private string _title = "空白視窗";
    [ObservableProperty] private string _statusText = "點擊左側通道或雙擊站點快速開啟";
    [ObservableProperty] private bool _isAssigned;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private bool _showOverlayInfo = true;
    [ObservableProperty] private bool _isDragOverTarget;
    [ObservableProperty] private bool _isAudioEnabled;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _isAiAutoRecording;
    [ObservableProperty] private bool _isSnapshotFlash;
    [ObservableProperty] private bool _isSingleViewFocused;
    [ObservableProperty] private bool _isRoiMarkingMode;
    [ObservableProperty] private bool _isFrameFrozen;
    [ObservableProperty] private double _digitalZoomScale = 1.0;
    [ObservableProperty] private string _recordingText = string.Empty;
    [ObservableProperty] private StreamQualityProfile _quality = StreamQualityProfile.SubStream;
    [ObservableProperty] private StreamQualityProfile? _manualQualityOverride;
    [ObservableProperty] private WriteableBitmap? _frameBitmap;
    [ObservableProperty] private Stretch _imageStretch = Stretch.Fill;
    [ObservableProperty] private string _resolutionText = string.Empty;
    [ObservableProperty] private string _decoderText = string.Empty;
    [ObservableProperty] private string _fpsText = string.Empty;

    public bool ShowTopOverlay => IsAssigned && ShowOverlayInfo;
    public string QualityBadgeText => Quality == StreamQualityProfile.MainStream ? "主碼流 HQ" : "子碼流 SUB";
    public string AudioButtonText => IsAudioEnabled ? "🔊" : "🔇";
    public string RecordButtonText => IsRecording ? "⏹" : "⏺";

    public IBrush AudioButtonBackground => IsAudioEnabled
        ? new SolidColorBrush(Color.Parse("#E6059669"))
        : new SolidColorBrush(Color.Parse("#CC162032"));
    public IBrush AudioButtonBorder => IsAudioEnabled
        ? new SolidColorBrush(Color.Parse("#34D399"))
        : new SolidColorBrush(Color.Parse("#334155"));

    public IBrush RecordButtonBackground => IsRecording
        ? new SolidColorBrush(Color.Parse("#E6DC2626"))
        : new SolidColorBrush(Color.Parse("#CC162032"));
    public IBrush RecordButtonBorder => IsRecording
        ? new SolidColorBrush(Color.Parse("#FCA5A5"))
        : new SolidColorBrush(Color.Parse("#334155"));

    public IBrush SnapshotButtonBackground => IsSnapshotFlash
        ? new SolidColorBrush(Color.Parse("#E60284C7"))
        : new SolidColorBrush(Color.Parse("#CC162032"));
    public IBrush SnapshotButtonBorder => IsSnapshotFlash
        ? new SolidColorBrush(Color.Parse("#38BDF8"))
        : new SolidColorBrush(Color.Parse("#334155"));

    public bool ShowSingleViewTools => IsAssigned && IsSingleViewFocused;
    public bool ShowRoiHintBanner => IsAssigned && IsSingleViewFocused && IsRoiMarkingMode;
    public string DigitalZoomText => $"{DigitalZoomScale:F1}x";
    public string RoiButtonText => IsRoiMarkingMode ? "🎯 框選中..." : "🎯 框選增強";

    public IBrush RoiButtonBackground => IsRoiMarkingMode
        ? new SolidColorBrush(Color.Parse("#E67C3AED"))
        : new SolidColorBrush(Color.Parse("#CC162032"));
    public IBrush RoiButtonBorder => IsRoiMarkingMode
        ? new SolidColorBrush(Color.Parse("#C4B5FD"))
        : new SolidColorBrush(Color.Parse("#334155"));

    public string EndpointDisplayName => _endpointDisplayName;
    public long LastObservedTimestampUnix => _lastObservedTimestampUnix > 1_000_000_000
        ? _lastObservedTimestampUnix
        : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public IBrush QualityBadgeBrush => Quality == StreamQualityProfile.MainStream
        ? new SolidColorBrush(Color.Parse("#059669"))
        : new SolidColorBrush(Color.Parse("#0284C7"));

    public IBrush BorderHighlightBrush => IsDragOverTarget
        ? new SolidColorBrush(Color.Parse("#F59E0B"))
        : IsSelected
            ? new SolidColorBrush(Color.Parse("#38BDF8"))
            : new SolidColorBrush(Color.Parse("#1E293B"));

    public VideoSlotViewModel(int slotIndex, bool preferHardware, Stretch initialStretch = Stretch.Fill, bool showOverlayInfo = true)
    {
        SlotIndex = slotIndex;
        _preferHardware = preferHardware;
        _imageStretch = initialStretch;
        _showOverlayInfo = showOverlayInfo;
        _title = $"視窗 #{slotIndex + 1}";

        _preBufferRecorder.RecordingStateChanged += active =>
            Dispatcher.UIThread.Post(() => IsAiAutoRecording = active);
        _preBufferRecorder.RecordingCompleted += args =>
            AutoRecordingCompleted?.Invoke(args);
    }

    partial void OnQualityChanged(StreamQualityProfile value)
    {
        _pipeline?.SetExpectedQuality(value);
        OnPropertyChanged(nameof(QualityBadgeText));
        OnPropertyChanged(nameof(QualityBadgeBrush));
    }

    partial void OnIsAssignedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTopOverlay));
        OnPropertyChanged(nameof(ShowSingleViewTools));
        OnPropertyChanged(nameof(ShowRoiHintBanner));
    }

    partial void OnIsSingleViewFocusedChanged(bool value)
    {
        if (!value)
        {
            IsRoiMarkingMode = false;
            IsFrameFrozen = false;
            DigitalZoomScale = 1.0;
            ClearSharpFrameBuffer();
        }
        OnPropertyChanged(nameof(ShowSingleViewTools));
        OnPropertyChanged(nameof(ShowRoiHintBanner));
    }

    partial void OnIsRoiMarkingModeChanged(bool value)
    {
        if (value)
        {
            FreezeOnSharpestFrame();
        }
        else if (IsFrameFrozen && !_keepFrozenForForensicWindow)
        {
            IsFrameFrozen = false;
        }
        OnPropertyChanged(nameof(RoiButtonText));
        OnPropertyChanged(nameof(RoiButtonBackground));
        OnPropertyChanged(nameof(RoiButtonBorder));
        OnPropertyChanged(nameof(ShowRoiHintBanner));
    }

    private bool _keepFrozenForForensicWindow;

    /// <summary>
    /// Selects the sharpest (highest Laplacian gradient energy) frame from the recent ring buffer,
    /// displays it immediately, and freezes live updates so moving vehicles/people stay crystal clear for ROI selection.
    /// </summary>
    public bool FreezeOnSharpestFrame()
    {
        BufferedSharpFrame? best = null;
        lock (_sharpBufferLock)
        {
            foreach (var f in _recentSharpFrames)
            {
                if (best is null || f.Sharpness > best.Sharpness)
                    best = f;
            }
        }

        IsFrameFrozen = true;
        if (best is null)
            return false;

        _lastObservedTimestampUnix = best.TimestampUnix;
        Dispatcher.UIThread.Post(() =>
        {
            BlitBgraToBitmapOnUiThread(best.BgraData, best.Width, best.Height, best.Width * 4);
            FrameSurfaceUpdated?.Invoke();
        }, DispatcherPriority.Render);
        return true;
    }

    public void HoldFrozenForForensicWindow(bool hold)
    {
        _keepFrozenForForensicWindow = hold;
        if (!hold && !IsRoiMarkingMode)
            IsFrameFrozen = false;
    }

    private void ClearSharpFrameBuffer()
    {
        lock (_sharpBufferLock)
            _recentSharpFrames.Clear();
    }

    partial void OnDigitalZoomScaleChanged(double value)
    {
        OnPropertyChanged(nameof(DigitalZoomText));
    }
    partial void OnShowOverlayInfoChanged(bool value) => OnPropertyChanged(nameof(ShowTopOverlay));
    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(BorderHighlightBrush));
    partial void OnIsDragOverTargetChanged(bool value) => OnPropertyChanged(nameof(BorderHighlightBrush));
    partial void OnIsAudioEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(AudioButtonText));
        OnPropertyChanged(nameof(AudioButtonBackground));
        OnPropertyChanged(nameof(AudioButtonBorder));
    }

    partial void OnIsRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(RecordButtonText));
        OnPropertyChanged(nameof(RecordButtonBackground));
        OnPropertyChanged(nameof(RecordButtonBorder));
    }

    partial void OnIsSnapshotFlashChanged(bool value)
    {
        OnPropertyChanged(nameof(SnapshotButtonBackground));
        OnPropertyChanged(nameof(SnapshotButtonBorder));
    }

    public void Assign(DvrEndpoint endpoint, int channelIndex, StreamQualityProfile quality)
    {
        StopRecordingInternal();
        _preBufferRecorder.StopActiveRecording();
        _preBufferRecorder.ClearBuffers();
        ClearAiDetections();

        EndpointId = endpoint.Id;
        _endpointDisplayName = endpoint.DisplayLabel;
        ChannelIndex = channelIndex;
        Title = $"{endpoint.DisplayLabel} · CH{channelIndex + 1:D2}";
        IsAssigned = true;
        ManualQualityOverride = null;
        Quality = quality;
        StatusText = "連線緩衝中...";
        ResolutionText = string.Empty;
        DecoderText = string.Empty;
        FpsText = string.Empty;
        EnsurePipeline();
        _pipeline?.SetExpectedQuality(quality);
    }

    public async Task ClearAsync()
    {
        StopRecordingInternal();
        _preBufferRecorder.StopActiveRecording();
        _preBufferRecorder.ClearBuffers();
        ClearAiDetections();
        IsFrameFrozen = false;
        _keepFrozenForForensicWindow = false;
        ClearSharpFrameBuffer();

        EndpointId = null;
        _endpointDisplayName = string.Empty;
        ChannelIndex = -1;
        Title = $"視窗 #{SlotIndex + 1}";
        StatusText = "點擊左側通道或雙擊站點快速開啟";
        IsAssigned = false;
        IsStreaming = false;
        IsAudioEnabled = false;
        ManualQualityOverride = null;
        ResolutionText = string.Empty;
        DecoderText = string.Empty;
        FpsText = string.Empty;
        FrameBitmap = null;

        if (_pipeline is not null)
        {
            var old = _pipeline;
            _pipeline = null;
            await old.DisposeAsync().ConfigureAwait(false);
        }

        _bitmap?.Dispose();
        _bitmap = null;
    }

    public void EnqueueEncodedFrame(EncodedVideoFrame frame)
    {
        if (!IsAssigned || EndpointId != frame.EndpointId || ChannelIndex != frame.ChannelIndex)
            return;

        // Zero-CPU MP4 remux recording directly from raw H.264/H.265 stream
        if (frame.Quality == Quality)
        {
            var rec = _recorder;
            rec?.WriteVideoFrame(frame);
            _preBufferRecorder.PushVideoFrame(frame, KeepPreBuffer);
        }

        EnsurePipeline();
        _pipeline?.Enqueue(frame);
    }

    public void EnqueueEncodedAudioFrame(EncodedAudioFrame frame)
    {
        if (!IsAssigned || EndpointId != frame.EndpointId || ChannelIndex != frame.ChannelIndex)
            return;

        var rec = _recorder;
        rec?.WriteAudioFrame(frame);
        _preBufferRecorder.PushAudioFrame(frame, KeepPreBuffer);
    }

    public void TriggerAiAutoRecord(string outputDirectory, bool enableNoiseReduction)
    {
        if (!IsAssigned || string.IsNullOrWhiteSpace(EndpointId) || ChannelIndex < 0)
            return;

        _preBufferRecorder.TriggerEventRecording(
            EndpointId,
            ChannelIndex,
            outputDirectory,
            Title,
            enableNoiseReduction);
    }

    public void StopAiAutoRecord()
    {
        _preBufferRecorder.StopActiveRecording();
        if (!KeepPreBuffer)
            _preBufferRecorder.ClearBuffers();
    }

    public void UpdateAiDetections(IReadOnlyList<DetectedBox> boxes)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _aiDetectedBoxes = boxes;
            _aiBoxesUpdatedUtc = DateTime.UtcNow;
            AiOverlayUpdated?.Invoke(_aiDetectedBoxes, ImageStretch, _bitmap?.PixelSize ?? default);
        }, DispatcherPriority.Render);
    }

    public void ClearAiDetections()
    {
        _aiDetectedBoxes = [];
        _aiBoxesUpdatedUtc = DateTime.MinValue;
        Dispatcher.UIThread.Post(() =>
            AiOverlayUpdated?.Invoke(_aiDetectedBoxes, ImageStretch, _bitmap?.PixelSize ?? default));
    }

    public string? CaptureSnapshot(string targetDirectory)
    {
        if (_bitmap is null || !IsAssigned)
            return null;

        Directory.CreateDirectory(targetDirectory);
        var safeTitle = SanitizeFileName(Title);
        var fileName = $"{safeTitle}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
        var fullPath = Path.Combine(targetDirectory, fileName);
        _bitmap.Save(fullPath);
        TriggerSnapshotFlash();
        return fullPath;
    }

    /// <summary>
    /// Extracts the current highest-resolution BGRA frame buffer from the active WriteableBitmap on the UI thread
    /// for forensic region enhancement and deep re-recognition.
    /// </summary>
    public bool TryCopyLatestFrameBgra(out byte[] bgra, out int width, out int height)
    {
        bgra = [];
        width = 0;
        height = 0;
        if (_bitmap is null || !IsAssigned)
            return false;

        width = _bitmap.PixelSize.Width;
        height = _bitmap.PixelSize.Height;
        if (width <= 0 || height <= 0)
            return false;

        int dstStride = width * 4;
        bgra = new byte[dstStride * height];

        using var fb = _bitmap.Lock();
        if (fb.RowBytes == dstStride)
        {
            Marshal.Copy(fb.Address, bgra, 0, bgra.Length);
        }
        else
        {
            int copyBytes = Math.Min(fb.RowBytes, dstStride);
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(fb.Address + y * fb.RowBytes, bgra, y * dstStride, copyBytes);
            }
        }

        return true;
    }

    private async void TriggerSnapshotFlash()
    {
        IsSnapshotFlash = true;
        await Task.Delay(350);
        IsSnapshotFlash = false;
    }

    public (bool Started, string Path) ToggleRecording(string targetDirectory, bool enableNoiseReduction = true)
    {
        if (IsRecording)
        {
            var path = _recorder?.OutputPath ?? string.Empty;
            StopRecordingInternal();
            return (false, path);
        }

        Directory.CreateDirectory(targetDirectory);
        var safeTitle = SanitizeFileName(Title);
        var fileName = $"{safeTitle}_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
        var fullPath = Path.Combine(targetDirectory, fileName);

        _recorder = new Mp4RemuxRecorder(fullPath, enableNoiseReduction);
        IsRecording = true;
        RecordingText = "REC 00:00";
        return (true, fullPath);
    }

    public void UpdateRecorderNoiseReduction(bool enabled)
    {
        var rec = _recorder;
        if (rec is not null)
            rec.NoiseReductionEnabled = enabled;
    }

    private void StopRecordingInternal()
    {
        var rec = Interlocked.Exchange(ref _recorder, null);
        if (rec is not null)
        {
            rec.Dispose();
        }
        IsRecording = false;
        RecordingText = string.Empty;
    }

    public void UpdateConnectionState(string message, bool isError = false)
    {
        if (!IsAssigned) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsStreaming || isError)
                StatusText = message;
        }, DispatcherPriority.Background);
    }

    private void EnsurePipeline()
    {
        if (_pipeline is not null)
            return;

        _pipeline = new SlotDecodePipeline(_preferHardware, OnFrameDecoded);
        _pipeline.SetExpectedQuality(Quality);
    }

    private void OnFrameDecoded(DecodedBgraFrame decoded)
    {
        if (IsFrameFrozen)
            return;

        if (decoded.BlockTimestampUnix > 1_000_000_000)
            _lastObservedTimestampUnix = decoded.BlockTimestampUnix;

        // In single-view focus mode, keep a lightweight ring buffer of the latest 10 frames with sharpness score
        // so entering ROI marking instantly freezes the sharpest non-blurred frame!
        if (IsSingleViewFocused && decoded.Width > 0 && decoded.Height > 0)
        {
            int tightStride = decoded.Width * 4;
            byte[] copy = new byte[tightStride * decoded.Height];
            if (decoded.Stride == tightStride)
            {
                Buffer.BlockCopy(decoded.BgraData, 0, copy, 0, copy.Length);
            }
            else
            {
                for (int y = 0; y < decoded.Height; y++)
                    Buffer.BlockCopy(decoded.BgraData, y * decoded.Stride, copy, y * tightStride, tightStride);
            }

            double sharpness = ForensicImageEnhancer.ComputeSharpnessScore(copy, decoded.Width, decoded.Height);
            long ts = _lastObservedTimestampUnix > 1_000_000_000
                ? _lastObservedTimestampUnix
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            lock (_sharpBufferLock)
            {
                _recentSharpFrames.Enqueue(new BufferedSharpFrame(copy, decoded.Width, decoded.Height, ts, sharpness));
                while (_recentSharpFrames.Count > 10)
                    _recentSharpFrames.Dequeue();
            }
        }

        // Non-blocking throttled sampling to background AI engine (copies only when interval elapses)
        var epId = EndpointId;
        var ch = ChannelIndex;
        if (epId is not null && ch >= 0 &&
            ShouldSampleForAi is not null &&
            SubmitFrameForAi is not null &&
            ShouldSampleForAi(epId, ch))
        {
            var copy = new byte[decoded.BgraData.Length];
            Buffer.BlockCopy(decoded.BgraData, 0, copy, 0, copy.Length);
            var ts = _lastObservedTimestampUnix > 1_000_000_000
                ? _lastObservedTimestampUnix
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SubmitFrameForAi(epId, _endpointDisplayName, ch, copy, decoded.Width, decoded.Height, ts);
        }

        Interlocked.Exchange(ref _pendingFrame, decoded);
        if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(RenderLatestFrameOnUiThread, DispatcherPriority.Render);
        }
    }

    private void RenderLatestFrameOnUiThread()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);
        var frame = Interlocked.Exchange(ref _pendingFrame, null);
        if (frame is null || !IsAssigned || IsFrameFrozen)
            return;

        BlitBgraToBitmapOnUiThread(frame.BgraData, frame.Width, frame.Height, frame.Stride);

        FrameSurfaceUpdated?.Invoke();

        // Auto-expire stale AI boxes after 2.5s of no detections so overlays never linger
        if (_aiDetectedBoxes.Count > 0 && (DateTime.UtcNow - _aiBoxesUpdatedUtc).TotalSeconds > 2.5)
        {
            _aiDetectedBoxes = [];
            AiOverlayUpdated?.Invoke(_aiDetectedBoxes, ImageStretch, _bitmap!.PixelSize);
        }

        IsStreaming = true;
        ResolutionText = $"{frame.Width}×{frame.Height}";
        DecoderText = frame.DecoderLabel;

        if (frame.BlockTimestampUnix > 1_000_000_000)
        {
            PlaybackTimestampObserved?.Invoke(frame.BlockTimestampUnix);
        }

        var rec = _recorder;
        if (rec is not null && IsRecording)
        {
            var elapsed = rec.Elapsed;
            RecordingText = $"REC {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        }

        _frameCounter++;
        if (_fpsWatch.ElapsedMilliseconds >= 1000)
        {
            var fps = _frameCounter * 1000.0 / _fpsWatch.ElapsedMilliseconds;
            FpsText = $"{fps:F1} fps";
            _frameCounter = 0;
            _fpsWatch.Restart();
        }
    }

    private void BlitBgraToBitmapOnUiThread(byte[] bgraData, int width, int height, int stride)
    {
        if (_bitmap is null || _bitmap.PixelSize.Width != width || _bitmap.PixelSize.Height != height)
        {
            var old = _bitmap;
            _bitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
            FrameBitmap = _bitmap;
            old?.Dispose();
        }

        using var fb = _bitmap.Lock();
        if (fb.RowBytes == stride)
        {
            Marshal.Copy(bgraData, 0, fb.Address, bgraData.Length);
        }
        else
        {
            var copyBytes = Math.Min(fb.RowBytes, stride);
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(bgraData, y * stride, fb.Address + y * fb.RowBytes, copyBytes);
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray();
        return new string(chars);
    }

    public async ValueTask DisposeAsync()
    {
        _preBufferRecorder.Dispose();
        await ClearAsync().ConfigureAwait(false);
    }
}
