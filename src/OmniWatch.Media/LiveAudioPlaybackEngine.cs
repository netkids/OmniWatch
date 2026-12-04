using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// Decodes DVR live/playback audio packets and plays them through WinMmAudioPlayer
/// with digital gain + soft-limiting for clear loudness.
/// </summary>
public sealed class LiveAudioPlaybackEngine : IDisposable
{
    private readonly WinMmAudioPlayer _player = new();
    private readonly AudioPacketDecoder _decoder = new() { Gain = AudioPacketDecoder.DefaultGain };
    private readonly Lock _decodeLock = new();

    private bool _reportedFirstPacket;
    private bool _disposed;

    public string? ActiveEndpointId { get; private set; }
    public int ActiveChannelIndex { get; private set; } = -1;

    public bool NoiseReductionEnabled
    {
        get => _decoder.NoiseReductionEnabled;
        set
        {
            lock (_decodeLock)
                _decoder.NoiseReductionEnabled = value;
        }
    }

    public event Action<string>? DiagnosticStatusChanged;

    public LiveAudioPlaybackEngine()
    {
        _player.ErrorOccurred += err => DiagnosticStatusChanged?.Invoke($"🔇 音效裝置錯誤：{err}");
    }

    public void SetActiveChannel(string? endpointId, int channelIndex)
    {
        lock (_decodeLock)
        {
            if (ActiveEndpointId == endpointId && ActiveChannelIndex == channelIndex)
                return;

            ActiveEndpointId = endpointId;
            ActiveChannelIndex = channelIndex;
            _reportedFirstPacket = false;
            _player.Stop();
            _decoder.Reset();
        }
    }

    public void HandleAudioFrame(EncodedAudioFrame frame)
    {
        if (_disposed || frame.Payload.Length == 0)
            return;

        lock (_decodeLock)
        {
            if (_disposed || ActiveEndpointId != frame.EndpointId || ActiveChannelIndex != frame.ChannelIndex)
                return;

            var pcm = _decoder.DecodeToPcm16Mono(frame, out var sampleRate);
            if (!_reportedFirstPacket)
            {
                _reportedFirstPacket = true;
                DiagnosticStatusChanged?.Invoke(
                    $"🔊 音訊播放中：{frame.Codec} ({sampleRate}Hz, 增益 {AudioPacketDecoder.DefaultGain:F1}x)");
            }

            if (pcm.Length > 0)
            {
                _player.SubmitPcm16(pcm, sampleRate, 1);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_decodeLock)
        {
            _decoder.Dispose();
            _player.Dispose();
        }
    }
}
