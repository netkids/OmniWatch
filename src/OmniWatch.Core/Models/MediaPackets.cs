namespace OmniWatch.Core.Models;

public enum VideoCodecType
{
    Unknown = 0,
    H264 = 1,
    H265 = 2
}

public enum AudioCodecType
{
    Unknown = -1,
    HisiliconImaAdpcm = 0,
    Aac = 1,
    Lpcm = 2,
    G711Alaw = 3,
    G711Ulaw = 4
}

public sealed class EncodedVideoFrame
{
    public required string EndpointId { get; init; }
    public required int ChannelIndex { get; init; }
    public required VideoCodecType Codec { get; init; }
    public required bool IsKeyFrame { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Fps { get; init; }
    public required ulong Pts { get; init; }
    public long BlockTimestampUnix { get; init; }
    public required StreamQualityProfile Quality { get; init; }
    public required byte[] Payload { get; init; }
}

public sealed class EncodedAudioFrame
{
    public required string EndpointId { get; init; }
    public required int ChannelIndex { get; init; }
    public required AudioCodecType Codec { get; init; }
    public int RawCodecId { get; init; }
    public required int SampleRate { get; init; }
    public required ulong Pts { get; init; }
    public required byte[] Payload { get; init; }
}

public readonly record struct StreamStatusUpdate(
    string EndpointId,
    StreamQualityProfile Quality,
    StreamConnectionState State,
    string Message);

public enum StreamConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Streaming = 2,
    Reconnecting = 3,
    Error = 4
}
