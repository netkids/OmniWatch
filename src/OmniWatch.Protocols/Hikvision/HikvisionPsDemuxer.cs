using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.Hikvision;

/// <summary>
/// Pure-C# stateful MPEG-PS (Program Stream) demuxer for Hikvision HCNetSDK callbacks
/// (NET_DVR_RealPlay_V40 and NET_DVR_PlayBackByTime_V40).
/// Extracts raw Annex-B H.264 / H.265 video access units and G.711 / AAC audio frames
/// so OmniWatch can decode with FFmpeg D3D11VA GPU acceleration without requiring Hikvision PlayCtrl.dll.
/// </summary>
internal sealed class HikvisionPsDemuxer
{
    private readonly string _endpointId;
    private readonly int _channelIndex;
    private readonly StreamQualityProfile _quality;
    private readonly long _playbackStartUnix;
    private readonly Action<EncodedVideoFrame> _onVideo;
    private readonly Action<EncodedAudioFrame>? _onAudio;

    private readonly List<byte> _streamBuf = new(131072);
    private readonly MemoryStream _currentVideoAu = new(65536);

    private VideoCodecType _videoCodec = VideoCodecType.H264;
    private AudioCodecType _audioCodec = AudioCodecType.G711Ulaw;
    private ulong _currentVideoPts;
    private ulong _firstVideoPts;
    private bool _hasFirstVideoPts;
    private readonly long _streamStartUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public HikvisionPsDemuxer(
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

        // Skip optional 40-byte Hikvision system header ("IMKH" / "4IMK") if passed in stream data
        if (_streamBuf.Count == 0 && chunk.Length >= 40 &&
            ((chunk[0] == 'I' && chunk[1] == 'M' && chunk[2] == 'K' && chunk[3] == 'H') ||
             (chunk[0] == '4' && chunk[1] == 'I' && chunk[2] == 'M' && chunk[3] == 'K')))
        {
            chunk = chunk[40..];
            if (chunk.Length == 0) return;
        }

        for (var i = 0; i < chunk.Length; i++)
            _streamBuf.Add(chunk[i]);

        ProcessBuffer();
    }

    public void Flush()
    {
        FlushCurrentVideoAu();
    }

    private void ProcessBuffer()
    {
        int pos = 0;
        int count = _streamBuf.Count;

        while (pos + 6 <= count)
        {
            // Find MPEG-PS start code: 00 00 01 XX
            if (!(_streamBuf[pos] == 0x00 && _streamBuf[pos + 1] == 0x00 && _streamBuf[pos + 2] == 0x01))
            {
                pos++;
                continue;
            }

            byte streamId = _streamBuf[pos + 3];

            if (streamId == 0xBA) // PS Pack Header (marks new access unit boundary)
            {
                if (pos + 14 > count) break;
                int stuffingLen = _streamBuf[pos + 13] & 0x07;
                int packHeaderLen = 14 + stuffingLen;
                if (pos + packHeaderLen > count) break;

                // Flush previous complete video frame before starting next PS pack
                FlushCurrentVideoAu();
                pos += packHeaderLen;
                continue;
            }

            if (streamId is 0xBB or 0xBC or 0xBD or 0xBE or 0xBF or (>= 0xC0 and <= 0xEF))
            {
                int pesLen = (_streamBuf[pos + 4] << 8) | _streamBuf[pos + 5];
                int packetTotalLen = 6 + pesLen;
                if (pesLen == 0)
                {
                    // Unbounded PES: skip start code and let next start code resync
                    pos += 4;
                    continue;
                }
                if (pos + packetTotalLen > count) break;

                if (streamId == 0xBC) // Program Stream Map (PSM) -> detect exact H.264 / H.265 & Audio codec
                {
                    ParsePsm(pos + 6, pesLen);
                }
                else if (streamId is >= 0xE0 and <= 0xEF) // Video PES
                {
                    ParseVideoPes(pos + 6, pesLen);
                }
                else if (streamId is >= 0xC0 and <= 0xDF && _onAudio is not null) // Audio PES
                {
                    ParseAudioPes(pos + 6, pesLen);
                }

                pos += packetTotalLen;
                continue;
            }

            // Unknown start code (or raw NAL inside payload) -> advance past prefix
            pos += 3;
        }

        if (pos > 0)
            _streamBuf.RemoveRange(0, pos);
        else if (_streamBuf.Count > 4 * 1024 * 1024)
            _streamBuf.Clear();
    }

    private void ParsePsm(int offset, int length)
    {
        if (length < 10) return;
        int end = offset + length;
        int psmInfoLen = (_streamBuf[offset + 2] << 8) | _streamBuf[offset + 3];
        int esMapPos = offset + 4 + psmInfoLen;
        if (esMapPos + 2 > end) return;

        int esMapLen = (_streamBuf[esMapPos] << 8) | _streamBuf[esMapPos + 1];
        int cursor = esMapPos + 2;
        int esMapEnd = Math.Min(end, cursor + esMapLen);

        while (cursor + 4 <= esMapEnd)
        {
            byte streamType = _streamBuf[cursor];
            byte esId = _streamBuf[cursor + 1];
            int esInfoLen = (_streamBuf[cursor + 2] << 8) | _streamBuf[cursor + 3];

            if (esId is >= 0xE0 and <= 0xEF)
            {
                _videoCodec = streamType switch
                {
                    0x24 => VideoCodecType.H265,
                    0x1B => VideoCodecType.H264,
                    _ => _videoCodec
                };
            }
            else if (esId is >= 0xC0 and <= 0xDF)
            {
                _audioCodec = streamType switch
                {
                    0x90 => AudioCodecType.G711Ulaw,
                    0x91 => AudioCodecType.G711Alaw,
                    0x0F => AudioCodecType.Aac,
                    0x92 or 0x93 => AudioCodecType.G711Ulaw,
                    _ => _audioCodec
                };
            }

            cursor += 4 + esInfoLen;
        }
    }

    private void ParseVideoPes(int offset, int length)
    {
        if (length < 3) return;
        byte flags2 = _streamBuf[offset + 1];
        int headerDataLen = _streamBuf[offset + 2];
        int payloadOffset = offset + 3 + headerDataLen;
        int payloadLen = (offset + length) - payloadOffset;
        if (payloadLen <= 0) return;

        if ((flags2 & 0x80) != 0 && headerDataLen >= 5 && offset + 8 <= offset + length)
        {
            ulong pts = ParsePts33(offset + 3);
            if (!_hasFirstVideoPts)
            {
                _firstVideoPts = pts;
                _hasFirstVideoPts = true;
            }
            _currentVideoPts = pts;
        }

        // Copy raw Annex-B chunk into current access unit accumulator
        var chunk = new byte[payloadLen];
        _streamBuf.CopyTo(payloadOffset, chunk, 0, payloadLen);
        _currentVideoAu.Write(chunk, 0, chunk.Length);
    }

    private void ParseAudioPes(int offset, int length)
    {
        if (length < 3 || _onAudio is null) return;
        int headerDataLen = _streamBuf[offset + 2];
        int payloadOffset = offset + 3 + headerDataLen;
        int payloadLen = (offset + length) - payloadOffset;
        if (payloadLen <= 0) return;

        var payload = new byte[payloadLen];
        _streamBuf.CopyTo(payloadOffset, payload, 0, payloadLen);

        _onAudio(new EncodedAudioFrame
        {
            EndpointId = _endpointId,
            ChannelIndex = _channelIndex,
            Codec = _audioCodec,
            RawCodecId = (int)_audioCodec,
            SampleRate = 8000,
            Pts = _currentVideoPts,
            Payload = payload
        });
    }

    private void FlushCurrentVideoAu()
    {
        if (_currentVideoAu.Length < 5)
        {
            _currentVideoAu.SetLength(0);
            return;
        }

        var payload = _currentVideoAu.ToArray();
        _currentVideoAu.SetLength(0);

        bool isKey = DetectKeyFrame(payload, _videoCodec);
        long blockUnix = 0;
        if (_playbackStartUnix > 0)
        {
            long elapsedSec = _hasFirstVideoPts && _currentVideoPts >= _firstVideoPts
                ? (long)((_currentVideoPts - _firstVideoPts) / 90000UL)
                : Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _streamStartUtc);
            blockUnix = _playbackStartUnix + elapsedSec;
        }

        _onVideo(new EncodedVideoFrame
        {
            EndpointId = _endpointId,
            ChannelIndex = _channelIndex,
            Codec = _videoCodec,
            IsKeyFrame = isKey,
            Width = 0,
            Height = 0,
            Fps = 0,
            Pts = _currentVideoPts,
            BlockTimestampUnix = blockUnix,
            Quality = _quality,
            Payload = payload
        });
    }

    private ulong ParsePts33(int idx)
    {
        ulong p0 = ((ulong)(_streamBuf[idx] & 0x0E)) << 29;
        ulong p1 = ((ulong)_streamBuf[idx + 1]) << 22;
        ulong p2 = ((ulong)(_streamBuf[idx + 2] & 0xFE)) << 14;
        ulong p3 = ((ulong)_streamBuf[idx + 3]) << 7;
        ulong p4 = ((ulong)(_streamBuf[idx + 4] >> 1));
        return p0 | p1 | p2 | p3 | p4;
    }

    private static bool DetectKeyFrame(ReadOnlySpan<byte> data, VideoCodecType codec)
    {
        for (var i = 0; i + 4 < data.Length; i++)
        {
            int nalOffset = -1;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
                nalOffset = i + 3;
            else if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
                nalOffset = i + 4;

            if (nalOffset < 0 || nalOffset >= data.Length)
                continue;

            byte hdr = data[nalOffset];
            if (codec == VideoCodecType.H265)
            {
                int nalType = (hdr >> 1) & 0x3F;
                if (nalType is 19 or 20 or 21 or 32) // IDR / CRA / VPS
                    return true;
            }
            else
            {
                int nalType = hdr & 0x1F;
                if (nalType is 5 or 7) // IDR or SPS
                    return true;
            }
        }
        return false;
    }
}
