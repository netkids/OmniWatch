using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// Dual-track MP4 recorder using FFmpeg libavformat + native LGPL AAC encoder:
///   - Video track: zero-reencode remux of raw H.264/H.265 stream (near-zero CPU)
///   - Audio track: decodes DVR audio (Hisilicon ADPCM / LPCM / AAC / G.711) with gain boost
///                  and encodes via FFmpeg's built-in LGPL AAC encoder so every MP4 has clear audio.
/// </summary>
public sealed unsafe class Mp4RemuxRecorder : IDisposable
{
    private const int AudioTargetSampleRate = 16000; // Widely compatible AAC sample rate (2x 8kHz)
    private readonly Lock _lock = new();
    private readonly Stopwatch _clock = new();
    private readonly AudioPacketDecoder _audioDecoder = new() { Gain = AudioPacketDecoder.DefaultGain };
    private readonly List<float> _audioSampleBuffer = new(4096);

    private AVFormatContext* _fmtCtx;
    private AVStream* _videoStream;
    private AVStream* _audioStream;
    private AVCodecContext* _aacEncCtx;
    private AVFrame* _aacEncFrame;
    private AVPacket* _videoPkt;
    private AVPacket* _audioPkt;

    private bool _headerWritten;
    private bool _disposed;
    private readonly bool _includeAudio;
    private readonly bool _useFastStart;
    private long _lastVideoPtsMs = -1;
    private long _audioSamplesWritten;
    private long _videoFramesWritten;
    private long _audioFramesWritten;
    private long _videoBytesWritten;
    private int _aacFrameSize = 1024;

    public string OutputPath { get; }
    public bool IsRecording => !_disposed;
    public bool HasWrittenHeader => _headerWritten;
    public long VideoFramesWritten => Interlocked.Read(ref _videoFramesWritten);
    public long AudioFramesWritten => Interlocked.Read(ref _audioFramesWritten);
    public long VideoBytesWritten => Interlocked.Read(ref _videoBytesWritten);
    public long LastVideoPtsMs => Interlocked.Read(ref _lastVideoPtsMs);
    public TimeSpan Elapsed => _clock.Elapsed;

    public Mp4RemuxRecorder(
        string outputPath,
        bool enableNoiseReduction = true,
        bool includeAudio = true,
        bool useFastStart = false)
    {
        OutputPath = outputPath;
        _includeAudio = includeAudio;
        _useFastStart = useFastStart;
        _audioDecoder.NoiseReductionEnabled = enableNoiseReduction;
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
    }

    public bool NoiseReductionEnabled
    {
        get => _audioDecoder.NoiseReductionEnabled;
        set
        {
            lock (_lock)
                _audioDecoder.NoiseReductionEnabled = value;
        }
    }

    public void WriteVideoFrame(EncodedVideoFrame frame, long? overridePtsMs = null)
    {
        if (_disposed || !FFmpegBootstrap.IsInitialized || frame.Payload.Length == 0)
            return;

        lock (_lock)
        {
            if (_disposed) return;

            if (!_headerWritten)
            {
                if (!frame.IsKeyFrame)
                    return;

                if (!InitializeMuxerLocked(frame))
                    return;

                _clock.Restart();
                _headerWritten = true;
            }

            var ptsMs = overridePtsMs ?? _clock.ElapsedMilliseconds;
            if (ptsMs <= _lastVideoPtsMs)
                ptsMs = _lastVideoPtsMs + 1;
            _lastVideoPtsMs = ptsMs;

            fixed (byte* ptr = frame.Payload)
            {
                ffmpeg.av_packet_unref(_videoPkt);
                _videoPkt->data = ptr;
                _videoPkt->size = frame.Payload.Length;
                _videoPkt->stream_index = _videoStream->index;
                _videoPkt->pts = ptsMs;
                _videoPkt->dts = ptsMs;
                _videoPkt->flags = frame.IsKeyFrame ? ffmpeg.AV_PKT_FLAG_KEY : 0;

                var tbIn = new AVRational { num = 1, den = 1000 };
                ffmpeg.av_packet_rescale_ts(_videoPkt, tbIn, _videoStream->time_base);

                ffmpeg.av_interleaved_write_frame(_fmtCtx, _videoPkt);
                Interlocked.Increment(ref _videoFramesWritten);
                Interlocked.Add(ref _videoBytesWritten, frame.Payload.Length);

                _videoPkt->data = null;
                _videoPkt->size = 0;
            }
        }
    }

    public void WriteAudioFrame(EncodedAudioFrame frame)
    {
        if (!_includeAudio || _disposed || !FFmpegBootstrap.IsInitialized || frame.Payload.Length == 0)
            return;

        lock (_lock)
        {
            if (_disposed || !_headerWritten || _aacEncCtx == null || _audioStream == null)
                return;

            var pcm16 = _audioDecoder.DecodeToPcm16Mono(frame, out var srcRate);
            if (pcm16.Length < 2)
                return;

            Interlocked.Increment(ref _audioFramesWritten);

            // Resample PCM16 mono -> float32 mono at AudioTargetSampleRate (16kHz)
            AppendResampledFloatSamples(pcm16, srcRate);

            // Encode full AAC frames (1024 samples each)
            while (_audioSampleBuffer.Count >= _aacFrameSize)
            {
                EncodeAndWriteAacFrameLocked(_aacFrameSize);
                _audioSampleBuffer.RemoveRange(0, _aacFrameSize);
            }
        }
    }

    private void AppendResampledFloatSamples(byte[] pcm16, int srcRate)
    {
        if (srcRate <= 0) srcRate = 8000;
        var srcCount = pcm16.Length / 2;
        if (srcCount <= 0) return;

        var span = pcm16.AsSpan();
        var ratio = (double)AudioTargetSampleRate / srcRate;
        var dstCount = (int)Math.Round(srcCount * ratio);

        for (var i = 0; i < dstCount; i++)
        {
            var srcPos = i / ratio;
            var idx0 = Math.Min((int)srcPos, srcCount - 1);
            var idx1 = Math.Min(idx0 + 1, srcCount - 1);
            var frac = srcPos - idx0;

            var s0 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(idx0 * 2, 2)) / 32768.0f;
            var s1 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(idx1 * 2, 2)) / 32768.0f;
            _audioSampleBuffer.Add((float)(s0 + (s1 - s0) * frac));
        }
    }

    private void EncodeAndWriteAacFrameLocked(int sampleCount)
    {
        if (ffmpeg.av_frame_make_writable(_aacEncFrame) < 0)
            return;

        _aacEncFrame->nb_samples = sampleCount;
        var dst = (float*)_aacEncFrame->data[0];
        for (var i = 0; i < sampleCount; i++)
        {
            dst[i] = _audioSampleBuffer[i];
        }

        _aacEncFrame->pts = _audioSamplesWritten;
        _audioSamplesWritten += sampleCount;

        if (ffmpeg.avcodec_send_frame(_aacEncCtx, _aacEncFrame) < 0)
            return;

        DrainEncodedAudioPacketsLocked();
    }

    private void DrainEncodedAudioPacketsLocked()
    {
        while (true)
        {
            ffmpeg.av_packet_unref(_audioPkt);
            var ret = ffmpeg.avcodec_receive_packet(_aacEncCtx, _audioPkt);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF || ret < 0)
                break;

            _audioPkt->stream_index = _audioStream->index;
            ffmpeg.av_packet_rescale_ts(_audioPkt, _aacEncCtx->time_base, _audioStream->time_base);
            ffmpeg.av_interleaved_write_frame(_fmtCtx, _audioPkt);
        }
    }

    private bool InitializeMuxerLocked(EncodedVideoFrame keyFrame)
    {
        var codecId = keyFrame.Codec switch
        {
            VideoCodecType.H264 => AVCodecID.AV_CODEC_ID_H264,
            VideoCodecType.H265 => AVCodecID.AV_CODEC_ID_HEVC,
            _ => AVCodecID.AV_CODEC_ID_NONE
        };
        if (codecId == AVCodecID.AV_CODEC_ID_NONE)
            return false;

        AVFormatContext* ctx = null;
        if (ffmpeg.avformat_alloc_output_context2(&ctx, null, "mp4", OutputPath) < 0 || ctx == null)
            return false;

        _fmtCtx = ctx;

        // 1. Video stream (zero-reencode remux)
        _videoStream = ffmpeg.avformat_new_stream(_fmtCtx, null);
        if (_videoStream == null)
        {
            CleanupLocked(writeTrailer: false);
            return false;
        }

        var par = _videoStream->codecpar;
        par->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
        par->codec_id = codecId;
        par->width = keyFrame.Width > 0 ? keyFrame.Width : 1280;
        par->height = keyFrame.Height > 0 ? keyFrame.Height : 720;
        // Use standard "hvc1" FourCC for H.265 in MP4 so Apple/QuickTime/Windows players & browsers decode natively
        par->codec_tag = codecId == AVCodecID.AV_CODEC_ID_HEVC
            ? (uint)('h' | ('v' << 8) | ('c' << 16) | ('1' << 24))
            : 0u;

        var paramSets = ExtractParameterSets(keyFrame.Payload, keyFrame.Codec);
        if (paramSets.Length > 0)
        {
            var extra = (byte*)ffmpeg.av_mallocz((ulong)(paramSets.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
            if (extra != null)
            {
                Marshal.Copy(paramSets, 0, (nint)extra, paramSets.Length);
                par->extradata = extra;
                par->extradata_size = paramSets.Length;
            }
        }
        _videoStream->time_base = new AVRational { num = 1, den = 1000 };

        // 2. Audio stream (native built-in LGPL AAC encoder)
        if (_includeAudio)
            TryInitAudioTrackLocked();

        if ((_fmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
        {
            if (ffmpeg.avio_open(&_fmtCtx->pb, OutputPath, ffmpeg.AVIO_FLAG_WRITE) < 0)
            {
                CleanupLocked(writeTrailer: false);
                return false;
            }
        }

        AVDictionary* opts = null;
        ffmpeg.av_dict_set(&opts, "movflags", _useFastStart ? "+faststart" : "frag_keyframe+empty_moov+default_base_moof", 0);
        var ret = ffmpeg.avformat_write_header(_fmtCtx, &opts);
        if (opts != null) ffmpeg.av_dict_free(&opts);

        if (ret < 0)
        {
            CleanupLocked(writeTrailer: false);
            return false;
        }

        _videoPkt = ffmpeg.av_packet_alloc();
        _audioPkt = ffmpeg.av_packet_alloc();
        return true;
    }

    private void TryInitAudioTrackLocked()
    {
        var aac = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        if (aac == null) return;

        var enc = ffmpeg.avcodec_alloc_context3(aac);
        if (enc == null) return;

        enc->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        enc->sample_rate = AudioTargetSampleRate;
        enc->bit_rate = 64000;
        enc->time_base = new AVRational { num = 1, den = AudioTargetSampleRate };
        ffmpeg.av_channel_layout_default(&enc->ch_layout, 1);

        if ((_fmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            enc->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

        if (ffmpeg.avcodec_open2(enc, aac, null) < 0)
        {
            ffmpeg.avcodec_free_context(&enc);
            return;
        }

        var ast = ffmpeg.avformat_new_stream(_fmtCtx, null);
        if (ast == null)
        {
            ffmpeg.avcodec_free_context(&enc);
            return;
        }

        if (ffmpeg.avcodec_parameters_from_context(ast->codecpar, enc) < 0)
        {
            ffmpeg.avcodec_free_context(&enc);
            return;
        }

        ast->time_base = enc->time_base;

        var frame = ffmpeg.av_frame_alloc();
        _aacFrameSize = enc->frame_size > 0 ? enc->frame_size : 1024;
        frame->nb_samples = _aacFrameSize;
        frame->format = (int)enc->sample_fmt;
        frame->sample_rate = enc->sample_rate;
        ffmpeg.av_channel_layout_copy(&frame->ch_layout, &enc->ch_layout);

        if (ffmpeg.av_frame_get_buffer(frame, 0) < 0)
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&enc);
            return;
        }

        _aacEncCtx = enc;
        _aacEncFrame = frame;
        _audioStream = ast;
    }

    private static byte[] ExtractParameterSets(byte[] annexB, VideoCodecType codec)
    {
        using var ms = new MemoryStream();
        var i = 0;
        while (i < annexB.Length - 4)
        {
            var scLen = MatchStartCode(annexB, i);
            if (scLen == 0) { i++; continue; }

            var nalStart = i + scLen;
            var next = nalStart;
            while (next < annexB.Length - 3 && MatchStartCode(annexB, next) == 0)
                next++;
            if (next >= annexB.Length - 3)
                next = annexB.Length;

            if (nalStart < annexB.Length)
            {
                var isParam = codec == VideoCodecType.H264
                    ? (annexB[nalStart] & 0x1F) is 7 or 8
                    : ((annexB[nalStart] >> 1) & 0x3F) is 32 or 33 or 34;

                if (isParam)
                    ms.Write(annexB, i, next - i);
            }
            i = next;
        }
        return ms.ToArray();
    }

    private static int MatchStartCode(byte[] buf, int idx)
    {
        if (idx + 3 < buf.Length && buf[idx] == 0 && buf[idx + 1] == 0 && buf[idx + 2] == 0 && buf[idx + 3] == 1)
            return 4;
        if (idx + 2 < buf.Length && buf[idx] == 0 && buf[idx + 1] == 0 && buf[idx + 2] == 1)
            return 3;
        return 0;
    }

    private void CleanupLocked(bool writeTrailer)
    {
        if (writeTrailer && _headerWritten && _aacEncCtx != null && _audioStream != null && _audioPkt != null)
        {
            try
            {
                // Flush remaining buffered audio samples
                ffmpeg.avcodec_send_frame(_aacEncCtx, null);
                DrainEncodedAudioPacketsLocked();
            }
            catch { }
        }

        if (_fmtCtx != null)
        {
            if (writeTrailer && _headerWritten)
            {
                try { ffmpeg.av_write_trailer(_fmtCtx); } catch { }
            }
            if ((_fmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0 && _fmtCtx->pb != null)
            {
                ffmpeg.avio_closep(&_fmtCtx->pb);
            }
            ffmpeg.avformat_free_context(_fmtCtx);
            _fmtCtx = null;
            _videoStream = null;
            _audioStream = null;
        }

        if (_aacEncFrame != null) { var f = _aacEncFrame; ffmpeg.av_frame_free(&f); _aacEncFrame = null; }
        if (_aacEncCtx != null) { var c = _aacEncCtx; ffmpeg.avcodec_free_context(&c); _aacEncCtx = null; }
        if (_videoPkt != null) { var p = _videoPkt; ffmpeg.av_packet_free(&p); _videoPkt = null; }
        if (_audioPkt != null) { var p = _audioPkt; ffmpeg.av_packet_free(&p); _audioPkt = null; }

        _audioDecoder.Dispose();
        _clock.Stop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            CleanupLocked(writeTrailer: true);
        }
    }
}
