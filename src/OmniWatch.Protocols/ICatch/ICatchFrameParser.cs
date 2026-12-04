using System.Buffers.Binary;
using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.ICatch;

/// <summary>
/// Parses binary video & audio frame blocks delivered inside each multipart chunk from /cgi-bin/net_video.cgi.
/// </summary>
public static class ICatchFrameParser
{
    private const int BlockHeaderSize = 0x120; // 288 bytes
    private const int FrameHeaderSize = 0x2C;  // 44 bytes
    private static readonly byte[] HeaderTerminator = [0x0D, 0x0A, 0x0D, 0x0A];

    public static int ParseMultipartPart(
        ReadOnlySpan<byte> partBytes,
        string endpointId,
        StreamQualityProfile quality,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame = null)
    {
        var headerEnd = partBytes.IndexOf(HeaderTerminator);
        if (headerEnd < 0)
            return 0;

        var offset = headerEnd + HeaderTerminator.Length;
        if (offset + BlockHeaderSize > partBytes.Length)
            return 0;

        var blockHeader = partBytes.Slice(offset, BlockHeaderSize);
        var blockTimestamp = BinaryPrimitives.ReadUInt32LittleEndian(blockHeader.Slice(0x0C, 4));
        var frameCount = BinaryPrimitives.ReadInt32LittleEndian(blockHeader.Slice(0x1C, 4));
        if (frameCount <= 0 || frameCount > 4096)
            return 0;

        offset += BlockHeaderSize;
        var emitted = 0;

        for (var i = 0; i < frameCount; i++)
        {
            if (offset + FrameHeaderSize > partBytes.Length)
                break;

            var fh = partBytes.Slice(offset, FrameHeaderSize);
            var frameType = BinaryPrimitives.ReadUInt32LittleEndian(fh.Slice(0x00, 4));
            var channelIndex = BinaryPrimitives.ReadInt32LittleEndian(fh.Slice(0x04, 4));
            var width = BinaryPrimitives.ReadInt32LittleEndian(fh.Slice(0x08, 4));
            var height = BinaryPrimitives.ReadInt32LittleEndian(fh.Slice(0x0C, 4));
            var fpsOrAudioCodec = BinaryPrimitives.ReadInt32LittleEndian(fh.Slice(0x10, 4));
            var pts = BinaryPrimitives.ReadUInt64LittleEndian(fh.Slice(0x14, 8));
            var payloadSize = BinaryPrimitives.ReadInt32LittleEndian(fh.Slice(0x24, 4));
            var nextDelta = BinaryPrimitives.ReadInt32LittleEndian(fh.Slice(0x28, 4));

            offset += FrameHeaderSize;

            if (payloadSize < 0 || nextDelta < 0)
                break;

            var stride = nextDelta >= payloadSize ? nextDelta : payloadSize;
            if (offset + payloadSize > partBytes.Length)
                break;

            if (channelIndex is >= 0 and < 32 && payloadSize > 0)
            {
                if (TryClassifyVideoFrame(frameType, out var codec, out var isKeyFrame))
                {
                    var payload = partBytes.Slice(offset, payloadSize).ToArray();
                    onVideoFrame(new EncodedVideoFrame
                    {
                        EndpointId = endpointId,
                        ChannelIndex = channelIndex,
                        Codec = codec,
                        IsKeyFrame = isKeyFrame,
                        Width = width,
                        Height = height,
                        Fps = fpsOrAudioCodec,
                        Pts = pts,
                        BlockTimestampUnix = blockTimestamp,
                        Quality = quality,
                        Payload = payload
                    });
                    emitted++;
                }
                else if (frameType == 2 && onAudioFrame is not null)
                {
                    var audioCodec = fpsOrAudioCodec switch
                    {
                        0 => AudioCodecType.HisiliconImaAdpcm,
                        1 => AudioCodecType.Aac,
                        2 => AudioCodecType.Lpcm,
                        _ => AudioCodecType.Unknown
                    };

                    var payload = partBytes.Slice(offset, payloadSize).ToArray();
                    onAudioFrame(new EncodedAudioFrame
                    {
                        EndpointId = endpointId,
                        ChannelIndex = channelIndex,
                        Codec = audioCodec,
                        RawCodecId = fpsOrAudioCodec,
                        SampleRate = 8000,
                        Pts = pts,
                        Payload = payload
                    });
                }
            }

            if (offset + stride > partBytes.Length)
                break;

            offset += stride;
        }

        return emitted;
    }

    private static bool TryClassifyVideoFrame(uint frameType, out VideoCodecType codec, out bool isKeyFrame)
    {
        switch (frameType)
        {
            case 0:
                codec = VideoCodecType.H264;
                isKeyFrame = true;
                return true;

            case 1 or 15 or 16 or 17 or 21:
                codec = VideoCodecType.H264;
                isKeyFrame = false;
                return true;

            case 11:
                codec = VideoCodecType.H265;
                isKeyFrame = true;
                return true;

            case 12 or 18 or 19 or 20 or 22:
                codec = VideoCodecType.H265;
                isKeyFrame = false;
                return true;

            default:
                codec = VideoCodecType.Unknown;
                isKeyFrame = false;
                return false;
        }
    }
}
