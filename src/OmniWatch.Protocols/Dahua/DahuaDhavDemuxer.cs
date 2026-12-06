using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.Dahua;

/// <summary>
/// Pure-C# stateful DHAV container demuxer for Dahua NetSDK (port 37777) raw stream callbacks.
/// Extracts raw Annex-B H.264 / H.265 video frames and G.711 / AAC audio frames so OmniWatch decodes
/// natively with FFmpeg D3D11VA GPU hardware acceleration without requiring dhplay.dll.
/// </summary>
internal sealed class DahuaDhavDemuxer
{
    private readonly string _endpointId;
    private readonly int _channelIndex;
    private readonly StreamQualityProfile _quality;
    private readonly long _playbackStartUnix;
    private readonly Action<EncodedVideoFrame> _onVideo;
    private readonly Action<EncodedAudioFrame>? _onAudio;

    private readonly List<byte> _buf = new(131072);
    private VideoCodecType _videoCodec = VideoCodecType.H264;
    private AudioCodecType _audioCodec = AudioCodecType.G711Alaw;
    private int _width;
    private int _height;
    private int _fps = 15;
    private int _audioSampleRate = 8000;
    private ulong _ptsCounter;
    private long _lastTimestampUnix;

    public DahuaDhavDemuxer(
        string endpointId,
        int channelIndex,
        StreamQualityProfile quality,
        long playbackStartUnix,
        Action<EncodedVideoFrame> onVideo,
        Action<EncodedAudioFrame>? onAudio)
    {
        _endpointId = endpointId;
        _channelIndex = channelIndex;
        _quality = quality;
        _playbackStartUnix = playbackStartUnix;
        _onVideo = onVideo;
        _onAudio = onAudio;
    }

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length == 0)
            return;

        for (var i = 0; i < chunk.Length; i++)
            _buf.Add(chunk[i]);

        ProcessBuffer();
    }

    private void ProcessBuffer()
    {
        int pos = 0;
        int total = _buf.Count;

        while (pos + 24 <= total)
        {
            // Sync to "DHAV" magic header (0x44 0x48 0x41 0x56)
            if (!(_buf[pos] == 0x44 && _buf[pos + 1] == 0x48 && _buf[pos + 2] == 0x41 && _buf[pos + 3] == 0x56))
            {
                pos++;
                continue;
            }

            byte frameType = _buf[pos + 4];
            uint frameLen = ReadUInt32Le(pos + 12);
            if (frameLen < 32 || frameLen > 4 * 1024 * 1024)
            {
                pos += 4;
                continue;
            }

            if (pos + frameLen > total)
                break; // Wait for remaining TCP bytes of this DHAV frame

            // Verify optional trailing "dhav" marker (last 8 bytes: 'd','h','a','v' + uint32 frameLen)
            int extLen = _buf[pos + 22];
            int headerLen = 24 + extLen;
            int tailLen = 8;
            int payloadLen = (int)frameLen - headerLen - tailLen;

            if (payloadLen > 0 && headerLen < (int)frameLen)
            {
                ParseExtendedHeaders(pos + 24, extLen);

                uint packedTs = ReadUInt32Le(pos + 16);
                long unixTs = DecodeDahuaTimestamp(packedTs);
                if (unixTs > 1_000_000_000)
                    _lastTimestampUnix = unixTs;

                if (frameType is 0xFD or 0xFC) // Video I-Frame (0xFD) or P-Frame (0xFC)
                {
                    var payload = CopyRange(pos + headerLen, payloadLen);
                    bool isKey = frameType == 0xFD;
                    var detectedCodec = DetectCodecFromPayload(payload, _videoCodec);
                    _videoCodec = detectedCodec;
                    _ptsCounter += (ulong)(1000 / Math.Max(1, _fps));

                    _onVideo(new EncodedVideoFrame
                    {
                        EndpointId = _endpointId,
                        ChannelIndex = _channelIndex,
                        Codec = _videoCodec,
                        IsKeyFrame = isKey,
                        Width = _width,
                        Height = _height,
                        Fps = _fps,
                        Pts = _ptsCounter,
                        BlockTimestampUnix = _lastTimestampUnix > 0 ? _lastTimestampUnix : _playbackStartUnix,
                        Quality = _quality,
                        Payload = payload
                    });
                }
                else if (frameType == 0xF0 && _onAudio is not null) // Audio Frame
                {
                    var payload = CopyRange(pos + headerLen, payloadLen);
                    _onAudio(new EncodedAudioFrame
                    {
                        EndpointId = _endpointId,
                        ChannelIndex = _channelIndex,
                        Codec = _audioCodec,
                        RawCodecId = (int)_audioCodec,
                        SampleRate = _audioSampleRate,
                        Pts = _ptsCounter,
                        Payload = payload
                    });
                }
            }

            pos += (int)frameLen;
        }

        if (pos > 0)
            _buf.RemoveRange(0, pos);
        else if (_buf.Count > 6 * 1024 * 1024)
            _buf.Clear();
    }

    private void ParseExtendedHeaders(int offset, int extLen)
    {
        int end = offset + extLen;
        int cur = offset;

        while (cur + 4 <= end)
        {
            byte extType = _buf[cur];
            switch (extType)
            {
                case 0x80: // Video resolution & codec: [0x80, codec, width/8, height/8]
                    if (cur + 4 <= end)
                    {
                        byte codec = _buf[cur + 1];
                        if (codec == 0x0C) _videoCodec = VideoCodecType.H265;
                        else if (codec == 0x02) _videoCodec = VideoCodecType.H264;
                        int w = _buf[cur + 2] * 8;
                        int h = _buf[cur + 3] * 8;
                        if (w > 0 && h > 0) { _width = w; _height = h; }
                    }
                    cur += 4;
                    break;

                case 0x81: // Video FPS: [0x81, reserved, fps, reserved]
                    if (cur + 4 <= end && _buf[cur + 2] is >= 1 and <= 60)
                        _fps = _buf[cur + 2];
                    cur += 4;
                    break;

                case 0x83: // Audio format: [0x83, channels, codec, sampleRateCode]
                    if (cur + 4 <= end)
                    {
                        _audioCodec = _buf[cur + 2] switch
                        {
                            0x0E => AudioCodecType.G711Alaw,
                            0x16 => AudioCodecType.G711Ulaw,
                            0x1A => AudioCodecType.Aac,
                            0x07 => AudioCodecType.Lpcm,
                            _ => _audioCodec
                        };
                        _audioSampleRate = _buf[cur + 3] switch
                        {
                            1 => 4000,
                            2 => 8000,
                            3 => 11025,
                            4 => 16000,
                            5 => 20000,
                            6 => 22050,
                            7 => 32000,
                            8 => 44100,
                            9 => 48000,
                            _ => 8000
                        };
                    }
                    cur += 4;
                    break;

                case 0x82:
                case 0x88:
                    cur += 8;
                    break;

                default:
                    cur += 4;
                    break;
            }
        }
    }

    private static VideoCodecType DetectCodecFromPayload(ReadOnlySpan<byte> payload, VideoCodecType current)
    {
        for (var i = 0; i + 4 < Math.Min(payload.Length, 128); i++)
        {
            int nalPos = -1;
            if (payload[i] == 0 && payload[i + 1] == 0 && payload[i + 2] == 0 && payload[i + 3] == 1)
                nalPos = i + 4;
            else if (payload[i] == 0 && payload[i + 1] == 0 && payload[i + 2] == 1)
                nalPos = i + 3;

            if (nalPos < 0 || nalPos >= payload.Length)
                continue;

            byte hdr = payload[nalPos];
            // H.265 base-layer VPS (0x40 0x01) / SPS (0x42 0x01) / PPS (0x44 0x01)
            if (hdr is 0x40 or 0x42 or 0x44 && nalPos + 1 < payload.Length && payload[nalPos + 1] == 0x01)
                return VideoCodecType.H265;

            int avcType = hdr & 0x1F;
            if (avcType is 7 or 8)
                return VideoCodecType.H264;
        }
        return current;
    }

    private uint ReadUInt32Le(int idx) =>
        (uint)(_buf[idx] | (_buf[idx + 1] << 8) | (_buf[idx + 2] << 16) | (_buf[idx + 3] << 24));

    private byte[] CopyRange(int start, int length)
    {
        var arr = new byte[length];
        _buf.CopyTo(start, arr, 0, length);
        return arr;
    }

    private static long DecodeDahuaTimestamp(uint packed)
    {
        int sec = (int)(packed & 0x3F);
        int min = (int)((packed >> 6) & 0x3F);
        int hour = (int)((packed >> 12) & 0x1F);
        int day = (int)((packed >> 17) & 0x1F);
        int month = (int)((packed >> 22) & 0x0F);
        int year = 2000 + (int)((packed >> 26) & 0x3F);

        try
        {
            if (year is >= 2010 and <= 2060 && month is >= 1 and <= 12 && day is >= 1 and <= 31 &&
                hour is >= 0 and <= 23 && min is >= 0 and <= 59 && sec is >= 0 and <= 59)
            {
                return new DateTimeOffset(new DateTime(year, month, day, hour, min, sec, DateTimeKind.Local)).ToUnixTimeSeconds();
            }
        }
        catch { }
        return 0;
    }
}
