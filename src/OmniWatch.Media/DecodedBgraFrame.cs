using OmniWatch.Core.Models;

namespace OmniWatch.Media;

public sealed class DecodedBgraFrame
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Stride { get; init; }
    public required byte[] BgraData { get; init; }
    public required VideoCodecType Codec { get; init; }
    public required StreamQualityProfile Quality { get; init; }
    public required bool IsHardwareDecoded { get; init; }
    public required string DecoderLabel { get; init; }
    public long BlockTimestampUnix { get; init; }
}
