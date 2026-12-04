using System.Diagnostics;
using System.Threading.Channels;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// Per-slot asynchronous decode pipeline with GOP-safe bounded queue and adaptive pacing.
/// Keeps the last displayed frame alive during Sub <-> Main stream transitions until
/// the first keyframe of the target stream is decoded (zero-flicker switching).
/// </summary>
public sealed class SlotDecodePipeline : IAsyncDisposable
{
    private const int QueueCapacity = 120;
    private readonly Channel<EncodedVideoFrame> _queue;
    private readonly HardwareVideoDecoder _decoder;
    private readonly Action<DecodedBgraFrame> _onFrameDecoded;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    private volatile StreamQualityProfile _expectedQuality = StreamQualityProfile.SubStream;

    public SlotDecodePipeline(bool preferHardware, Action<DecodedBgraFrame> onFrameDecoded)
    {
        _decoder = new HardwareVideoDecoder(preferHardware);
        _onFrameDecoded = onFrameDecoded;
        _queue = Channel.CreateBounded<EncodedVideoFrame>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _workerTask = Task.Run(WorkerLoopAsync);
    }

    public void SetExpectedQuality(StreamQualityProfile quality)
    {
        if (_expectedQuality != quality)
        {
            _expectedQuality = quality;
            DrainQueue();
            _decoder.RequestKeyFrameSync();
        }
    }

    public void Enqueue(EncodedVideoFrame frame)
    {
        if (frame.Quality != _expectedQuality)
            return;

        if (!_queue.Writer.TryWrite(frame))
        {
            // Queue is full (decoder falling behind): flush stale frames and resync on next keyframe
            DrainQueue();
            _decoder.RequestKeyFrameSync();
            if (frame.IsKeyFrame)
            {
                _queue.Writer.TryWrite(frame);
            }
        }
    }

    private void DrainQueue()
    {
        while (_queue.Reader.TryRead(out _)) { }
    }

    private async Task WorkerLoopAsync()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await foreach (var packet in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                sw.Restart();
                var decoded = _decoder.Decode(packet);
                if (decoded is not null)
                {
                    _onFrameDecoded(decoded);

                    // Adaptive GOP burst pacing: smooth playback when a whole GOP arrives at once,
                    // while speeding up automatically if queue depth grows to preserve low latency.
                    var pending = _queue.Reader.Count;
                    if (pending > 0 && pending < 35)
                    {
                        var fps = packet.Fps is >= 1 and <= 60 ? packet.Fps : 25;
                        var targetMs = (int)(1000.0 / fps);
                        if (pending > 20)
                            targetMs = Math.Max(8, targetMs / 2);

                        var delayMs = targetMs - (int)sw.ElapsedMilliseconds;
                        if (delayMs > 2)
                        {
                            await Task.Delay(delayMs, _cts.Token).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        try { await _workerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        _decoder.Dispose();
        _cts.Dispose();
    }
}
