using System.Buffers.Binary;
using System.Text;

namespace OmniWatch.Tunnel;

public enum TunnelStreamCommand : byte
{
    Open = 1,
    OpenOk = 2,
    OpenFail = 3,
    Data = 4,
    Close = 5
}

public readonly record struct TunnelStreamFrame(ushort StreamId, TunnelStreamCommand Command, byte[] Payload)
{
    public byte[] Serialize()
    {
        var buf = new byte[3 + Payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), StreamId);
        buf[2] = (byte)Command;
        if (Payload.Length > 0)
            Buffer.BlockCopy(Payload, 0, buf, 3, Payload.Length);
        return buf;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> data, out TunnelStreamFrame frame)
    {
        if (data.Length < 3)
        {
            frame = default;
            return false;
        }
        ushort streamId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var cmd = (TunnelStreamCommand)data[2];
        var payload = data.Length > 3 ? data.Slice(3).ToArray() : [];
        frame = new TunnelStreamFrame(streamId, cmd, payload);
        return true;
    }

    public static TunnelStreamFrame CreateOpen(ushort streamId, string host, int port) =>
        new(streamId, TunnelStreamCommand.Open, Encoding.UTF8.GetBytes($"{host}:{port}"));

    public static TunnelStreamFrame CreateOpenOk(ushort streamId) =>
        new(streamId, TunnelStreamCommand.OpenOk, []);

    public static TunnelStreamFrame CreateOpenFail(ushort streamId, string reason) =>
        new(streamId, TunnelStreamCommand.OpenFail, Encoding.UTF8.GetBytes(reason));

    public static TunnelStreamFrame CreateData(ushort streamId, byte[] data) =>
        new(streamId, TunnelStreamCommand.Data, data);

    public static TunnelStreamFrame CreateClose(ushort streamId) =>
        new(streamId, TunnelStreamCommand.Close, []);
}

/// <summary>
/// Transport abstraction implemented by both ReliableUdpP2pTransport (direct hole-punched UDP)
/// and WebSocketRelayTransport (automatic E2EE fallback via Cloudflare DO).
/// </summary>
public interface ITunnelMuxTransport : IAsyncDisposable
{
    bool IsDirectP2p { get; }
    string TransportSummary { get; }
    int MaxPayloadBytes { get; }

    event Action<TunnelStreamFrame>? FrameReceived;
    event Action<string>? Disconnected;

    Task SendFrameAsync(TunnelStreamFrame frame, CancellationToken ct);
}
