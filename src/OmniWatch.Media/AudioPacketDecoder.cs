using System.Buffers.Binary;
using FFmpeg.AutoGen;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// Shared audio packet decoder (Hisilicon HI_VOICE 0x23 IMA-ADPCM/DVI4, AAC, LPCM, G.711 A-law)
/// with soft-limiting digital gain so quiet DVR microphones sound loud and clear without clipping.
/// </summary>
public sealed unsafe class AudioPacketDecoder : IDisposable
{
    public const float DefaultGain = 3.5f;

    private static readonly int[] ImaIndexTable =
    [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    ];

    private static readonly int[] ImaStepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
        724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
        3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    private readonly VoiceNoiseReducer _noiseReducer = new();
    private AVCodecContext* _aacCtx;
    private AVFrame* _aacFrame;
    private AVPacket* _aacPkt;
    private bool _disposed;

    public float Gain { get; set; } = DefaultGain;
    public bool NoiseReductionEnabled
    {
        get => _noiseReducer.Enabled;
        set => _noiseReducer.Enabled = value;
    }

    public byte[] DecodeToPcm16Mono(EncodedAudioFrame frame, out int sampleRate)
    {
        sampleRate = frame.SampleRate > 0 ? frame.SampleRate : 8000;
        if (_disposed || frame.Payload.Length == 0)
            return [];

        byte[] pcm = frame.Codec switch
        {
            AudioCodecType.HisiliconImaAdpcm => DecodeHisiliconAdpcmDvi4(frame.Payload),
            AudioCodecType.Lpcm => DecodeLpcm(frame.Payload),
            AudioCodecType.Aac => DecodeAacToPcm16(frame.Payload, ref sampleRate),
            AudioCodecType.G711Alaw => DecodeG711Alaw(StripOptionalHisiliconHeader(frame.Payload)),
            AudioCodecType.G711Ulaw => DecodeG711Ulaw(frame.Payload),
            _ => DecodeG711Alaw(StripOptionalHisiliconHeader(frame.Payload))
        };

        if (pcm.Length > 0)
        {
            _noiseReducer.ProcessInPlace(pcm, sampleRate, Gain);
        }

        return pcm;
    }

    public void Reset()
    {
        _noiseReducer.Reset();
        ReleaseAac();
    }

    public static void ApplySoftGainInPlace(byte[] pcm16Bytes, float gain)
    {
        var span = pcm16Bytes.AsSpan();
        var count = span.Length / 2;
        for (var i = 0; i < count; i++)
        {
            var raw = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2));
            var normalized = (raw / 32768.0) * gain;
            // Smooth tanh soft-limiter prevents harsh digital clipping while boosting quiet speech
            var limited = Math.Tanh(normalized);
            var boosted = (short)Math.Clamp((int)Math.Round(limited * 32767.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i * 2, 2), boosted);
        }
    }

    private static bool HasHisiliconAudioHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0x00 && data[1] == 0x01 && data[3] == 0x00;

    private static ReadOnlySpan<byte> StripOptionalHisiliconHeader(ReadOnlySpan<byte> data) =>
        HasHisiliconAudioHeader(data) ? data[4..] : data;

    private static byte[] DecodeLpcm(ReadOnlySpan<byte> data)
    {
        var body = StripOptionalHisiliconHeader(data);
        return body.Length > 0 ? body.ToArray() : [];
    }

    private static byte[] DecodeHisiliconAdpcmDvi4(ReadOnlySpan<byte> data)
    {
        var offset = HasHisiliconAudioHeader(data) ? 4 : 0;
        if (data.Length - offset < 5)
            return [];

        int predictor = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, 2));
        int index = Math.Clamp((int)data[offset + 2], 0, 88);
        offset += 4;

        var adpcmBytes = data.Length - offset;
        var outPcm = new byte[(adpcmBytes * 2 + 1) * 2];
        var outPos = 0;

        BinaryPrimitives.WriteInt16LittleEndian(outPcm.AsSpan(outPos, 2), (short)predictor);
        outPos += 2;

        for (var i = 0; i < adpcmBytes; i++)
        {
            var b = data[offset + i];
            for (var n = 0; n < 2; n++)
            {
                var nibble = n == 0 ? ((b >> 4) & 0x0F) : (b & 0x0F);
                var step = ImaStepTable[index];
                var diff = step >> 3;
                if ((nibble & 1) != 0) diff += step >> 2;
                if ((nibble & 2) != 0) diff += step >> 1;
                if ((nibble & 4) != 0) diff += step;
                if ((nibble & 8) != 0) predictor -= diff;
                else predictor += diff;

                predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
                index = Math.Clamp(index + ImaIndexTable[nibble], 0, 88);

                BinaryPrimitives.WriteInt16LittleEndian(outPcm.AsSpan(outPos, 2), (short)predictor);
                outPos += 2;
            }
        }

        return outPcm;
    }

    private static byte[] DecodeG711Alaw(ReadOnlySpan<byte> data)
    {
        var pcm = new byte[data.Length * 2];
        for (var i = 0; i < data.Length; i++)
        {
            var a = (byte)(data[i] ^ 0x55);
            var t = (a & 0x0F) << 4;
            var seg = (a & 0x70) >> 4;
            t = seg switch
            {
                0 => t + 8,
                1 => t + 0x108,
                _ => (t + 0x108) << (seg - 1)
            };
            var sample = (short)((a & 0x80) != 0 ? t : -t);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), sample);
        }
        return pcm;
    }

    private byte[] DecodeAacToPcm16(byte[] payload, ref int sampleRate)
    {
        if (!FFmpegBootstrap.IsInitialized)
            return [];

        if (_aacCtx == null)
        {
            var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_AAC);
            if (codec == null) return [];
            _aacCtx = ffmpeg.avcodec_alloc_context3(codec);
            if (_aacCtx == null) return [];
            if (ffmpeg.avcodec_open2(_aacCtx, codec, null) < 0)
            {
                ReleaseAac();
                return [];
            }
            _aacFrame = ffmpeg.av_frame_alloc();
            _aacPkt = ffmpeg.av_packet_alloc();
        }

        fixed (byte* ptr = payload)
        {
            ffmpeg.av_packet_unref(_aacPkt);
            _aacPkt->data = ptr;
            _aacPkt->size = payload.Length;
            var send = ffmpeg.avcodec_send_packet(_aacCtx, _aacPkt);
            _aacPkt->data = null;
            _aacPkt->size = 0;
            if (send < 0) return [];
        }

        using var ms = new MemoryStream();
        while (ffmpeg.avcodec_receive_frame(_aacCtx, _aacFrame) >= 0)
        {
            var samples = _aacFrame->nb_samples;
            if (_aacFrame->sample_rate > 0)
                sampleRate = _aacFrame->sample_rate;
            var fmt = (AVSampleFormat)_aacFrame->format;

            if (samples > 0 && _aacFrame->data[0] != null)
            {
                var pcm = new byte[samples * 2];
                if (fmt is AVSampleFormat.AV_SAMPLE_FMT_FLTP or AVSampleFormat.AV_SAMPLE_FMT_FLT)
                {
                    var fptr = (float*)_aacFrame->data[0];
                    var step = fmt == AVSampleFormat.AV_SAMPLE_FMT_FLT ? Math.Max(1, _aacFrame->ch_layout.nb_channels) : 1;
                    for (var i = 0; i < samples; i++)
                    {
                        var val = Math.Clamp(fptr[i * step], -1.0f, 1.0f);
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), (short)(val * short.MaxValue));
                    }
                    ms.Write(pcm);
                }
                else if (fmt is AVSampleFormat.AV_SAMPLE_FMT_S16P or AVSampleFormat.AV_SAMPLE_FMT_S16)
                {
                    var sptr = (short*)_aacFrame->data[0];
                    var step = fmt == AVSampleFormat.AV_SAMPLE_FMT_S16 ? Math.Max(1, _aacFrame->ch_layout.nb_channels) : 1;
                    for (var i = 0; i < samples; i++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), sptr[i * step]);
                    }
                    ms.Write(pcm);
                }
            }

            ffmpeg.av_frame_unref(_aacFrame);
        }

        return ms.ToArray();
    }

    private static byte[] DecodeG711Ulaw(ReadOnlySpan<byte> ulaw)
    {
        var pcm = new byte[ulaw.Length * 2];
        for (var i = 0; i < ulaw.Length; i++)
        {
            int u = ~ulaw[i] & 0xFF;
            int sign = u & 0x80;
            int exponent = (u >> 4) & 0x07;
            int mantissa = u & 0x0F;
            int sample = ((mantissa << 3) + 0x84) << exponent;
            sample -= 0x84;
            short s = (short)(sign != 0 ? -sample : sample);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
        }
        return pcm;
    }

    private void ReleaseAac()
    {
        if (_aacPkt != null) { var p = _aacPkt; ffmpeg.av_packet_free(&p); _aacPkt = null; }
        if (_aacFrame != null) { var f = _aacFrame; ffmpeg.av_frame_free(&f); _aacFrame = null; }
        if (_aacCtx != null) { var c = _aacCtx; ffmpeg.avcodec_free_context(&c); _aacCtx = null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAac();
    }
}
