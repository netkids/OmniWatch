using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OmniWatch.Media;

/// <summary>
/// Lightweight Windows WaveOut PCM audio player (MIT-clean).
/// Automatically upsamples narrowband 8kHz/16kHz mono DVR audio to universal 48kHz 16-bit stereo
/// so HDMI, USB DAC, Bluetooth, and onboard sound devices always play cleanly.
/// </summary>
public sealed class WinMmAudioPlayer : IDisposable
{
    private const int WaveMapper = -1;
    private const ushort WaveFormatPcm = 1;
    private const uint WhdrDone = 0x00000001;
    private const int OutputSampleRate = 48000;
    private const int OutputChannels = 2;

    private readonly Lock _lock = new();
    private readonly ConcurrentQueue<QueuedBuffer> _inFlight = new();
    private nint _hWaveOut;
    private short _lastSample;
    private bool _disposed;

    public string LastStatus { get; private set; } = "未啟動";
    public event Action<string>? ErrorOccurred;

    public void SubmitPcm16(byte[] pcmBytes, int sourceSampleRate = 8000, int sourceChannels = 1)
    {
        if (_disposed || !OperatingSystem.IsWindows() || pcmBytes.Length < 2)
            return;

        lock (_lock)
        {
            if (_disposed) return;

            ReclaimCompletedBuffers();

            if (_hWaveOut == 0)
            {
                if (!OpenDeviceLocked())
                    return;
            }

            if (_inFlight.Count > 16)
                return;

            var stereo48k = ResampleToStereo48k(pcmBytes, sourceSampleRate, sourceChannels);
            if (stereo48k.Length == 0)
                return;

            var handle = GCHandle.Alloc(stereo48k, GCHandleType.Pinned);
            var hdrSize = Marshal.SizeOf<WaveHdr>();
            var hdrPtr = Marshal.AllocHGlobal(hdrSize);
            var hdr = new WaveHdr
            {
                lpData = handle.AddrOfPinnedObject(),
                dwBufferLength = (uint)stereo48k.Length,
                dwFlags = 0
            };
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            var prep = waveOutPrepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
            if (prep != 0)
            {
                Marshal.FreeHGlobal(hdrPtr);
                handle.Free();
                ReportError($"waveOutPrepareHeader 失敗 (code={prep})");
                return;
            }

            var wr = waveOutWrite(_hWaveOut, hdrPtr, (uint)hdrSize);
            if (wr != 0)
            {
                waveOutUnprepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
                Marshal.FreeHGlobal(hdrPtr);
                handle.Free();
                ReportError($"waveOutWrite 失敗 (code={wr})");
                return;
            }

            LastStatus = $"WaveOut OK ({OutputSampleRate}Hz Stereo)";
            _inFlight.Enqueue(new QueuedBuffer(hdrPtr, handle));
        }
    }

    private byte[] ResampleToStereo48k(byte[] srcPcm, int srcRate, int srcChannels)
    {
        if (srcRate <= 0) srcRate = 8000;
        if (srcChannels <= 0) srcChannels = 1;

        var srcSampleCount = srcPcm.Length / (2 * srcChannels);
        if (srcSampleCount <= 0) return [];

        var ratio = (double)OutputSampleRate / srcRate;
        var outSampleCount = (int)Math.Round(srcSampleCount * ratio);
        if (outSampleCount <= 0) return [];

        var outBytes = new byte[outSampleCount * OutputChannels * 2];
        var srcSpan = srcPcm.AsSpan();

        for (var i = 0; i < outSampleCount; i++)
        {
            var srcPos = i / ratio;
            var idx0 = (int)srcPos;
            var frac = srcPos - idx0;

            short s0 = idx0 == 0 && srcPos < 0.001
                ? ReadMonoSample(srcSpan, 0, srcChannels)
                : ReadMonoSample(srcSpan, Math.Min(idx0, srcSampleCount - 1), srcChannels);
            short s1 = idx0 + 1 < srcSampleCount
                ? ReadMonoSample(srcSpan, idx0 + 1, srcChannels)
                : s0;

            var interp = (short)Math.Clamp((int)(s0 + (s1 - s0) * frac), short.MinValue, short.MaxValue);
            var outOff = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(outBytes.AsSpan(outOff, 2), interp);
            BinaryPrimitives.WriteInt16LittleEndian(outBytes.AsSpan(outOff + 2, 2), interp);
        }

        _lastSample = ReadMonoSample(srcSpan, srcSampleCount - 1, srcChannels);
        return outBytes;
    }

    private static short ReadMonoSample(ReadOnlySpan<byte> src, int sampleIndex, int channels)
    {
        var byteOff = sampleIndex * channels * 2;
        if (byteOff + 2 > src.Length) return 0;
        return BinaryPrimitives.ReadInt16LittleEndian(src.Slice(byteOff, 2));
    }

    public void Stop()
    {
        lock (_lock)
        {
            CloseDeviceLocked();
            _lastSample = 0;
        }
    }

    private bool OpenDeviceLocked()
    {
        var fmt = new WaveFormatEx
        {
            wFormatTag = WaveFormatPcm,
            nChannels = OutputChannels,
            nSamplesPerSec = OutputSampleRate,
            wBitsPerSample = 16,
            nBlockAlign = OutputChannels * 2,
            nAvgBytesPerSec = OutputSampleRate * OutputChannels * 2,
            cbSize = 0
        };

        var res = waveOutOpen(out var handle, WaveMapper, ref fmt, 0, 0, 0);
        if (res != 0)
        {
            ReportError($"waveOutOpen 失敗 (code={res})");
            return false;
        }

        _hWaveOut = handle;
        waveOutSetVolume(_hWaveOut, 0xFFFFFFFFu);
        LastStatus = $"WaveOut 已開啟 ({OutputSampleRate}Hz Stereo)";
        return true;
    }

    private void ReportError(string msg)
    {
        LastStatus = msg;
        ErrorOccurred?.Invoke(msg);
    }

    private void ReclaimCompletedBuffers()
    {
        var hdrSize = (uint)Marshal.SizeOf<WaveHdr>();
        while (_inFlight.TryPeek(out var item))
        {
            var hdr = Marshal.PtrToStructure<WaveHdr>(item.HeaderPtr);
            if ((hdr.dwFlags & WhdrDone) == 0)
                break;

            _inFlight.TryDequeue(out _);
            if (_hWaveOut != 0)
                waveOutUnprepareHeader(_hWaveOut, item.HeaderPtr, hdrSize);
            Marshal.FreeHGlobal(item.HeaderPtr);
            item.PinnedData.Free();
        }
    }

    private void CloseDeviceLocked()
    {
        if (_hWaveOut != 0)
        {
            var hdrSize = (uint)Marshal.SizeOf<WaveHdr>();
            waveOutReset(_hWaveOut);
            while (_inFlight.TryDequeue(out var item))
            {
                waveOutUnprepareHeader(_hWaveOut, item.HeaderPtr, hdrSize);
                Marshal.FreeHGlobal(item.HeaderPtr);
                item.PinnedData.Free();
            }
            waveOutClose(_hWaveOut);
            _hWaveOut = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            CloseDeviceLocked();
        }
    }

    private sealed record QueuedBuffer(nint HeaderPtr, GCHandle PinnedData);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveHdr
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out nint hWaveOut, int uDeviceID, ref WaveFormatEx lpFormat, nint dwCallback, nint dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutSetVolume(nint hWaveOut, uint dwVolume);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(nint hWaveOut, nint lpWaveOutHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(nint hWaveOut, nint lpWaveOutHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(nint hWaveOut, nint lpWaveOutHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(nint hWaveOut);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(nint hWaveOut);
}
