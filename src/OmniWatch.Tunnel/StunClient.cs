using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace OmniWatch.Tunnel;

/// <summary>
/// Pure-C# RFC 5389 STUN Binding client + local LAN candidate gatherer.
/// Probes STUN on the caller's existing UdpClient so the NAT pinhole maps to the exact same local port.
/// </summary>
public static class StunClient
{
    private const uint StunMagicCookie = 0x2112A442;
    private const ushort MsgTypeBindingRequest = 0x0001;
    private const ushort MsgTypeBindingResponse = 0x0101;
    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrXorMappedAddress = 0x0020;

    public static readonly (string Host, int Port)[] DefaultStunServers =
    [
        ("stun.cloudflare.com", 3478),
        ("stun.l.google.com", 19302),
        ("stun1.l.google.com", 19302)
    ];

    /// <summary>
    /// Discovers local LAN candidates plus public reflexive IPv4:Port via STUN on the provided UdpClient.
    /// </summary>
    public static async Task<List<string>> GatherCandidatesAsync(
        UdpClient udp,
        CancellationToken ct,
        IReadOnlyList<(string Host, int Port)>? stunServers = null,
        int timeoutMs = 1800)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(IPEndPoint ep)
        {
            if (ep.AddressFamily != AddressFamily.InterNetwork || ep.Port <= 0)
                return;
            var s = $"{ep.Address}:{ep.Port}";
            if (seen.Add(s))
                results.Add(s);
        }

        // 1. Gather local IPv4 LAN candidates on the exact bound UDP port (enables instant <5ms LAN direct connect!)
        if (udp.Client.LocalEndPoint is IPEndPoint localEp && localEp.Port > 0)
        {
            foreach (var ip in GetLocalIPv4Addresses())
                Add(new IPEndPoint(ip, localEp.Port));
        }

        // 2. Send RFC 5389 STUN Binding Requests from this same UDP socket
        var servers = stunServers ?? DefaultStunServers;
        var txIds = new List<byte[]>();

        foreach (var (host, port) in servers)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
                if (addrs.Length == 0) continue;

                var txId = RandomNumberGenerator.GetBytes(12);
                txIds.Add(txId);
                var req = BuildBindingRequest(txId);
                await udp.SendAsync(req, new IPEndPoint(addrs[0], port), ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore unreachable STUN host; try remaining servers
            }
        }

        if (txIds.Count == 0)
            return results;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        int publicFound = 0;
        try
        {
            while (!timeoutCts.IsCancellationRequested && publicFound < 2)
            {
                var recv = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                if (TryParseBindingResponse(recv.Buffer, out var mappedEp))
                {
                    Add(mappedEp);
                    publicFound++;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }

        return results;
    }

    private static byte[] BuildBindingRequest(ReadOnlySpan<byte> transactionId)
    {
        var req = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), MsgTypeBindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0); // length = 0
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4, 4), StunMagicCookie);
        transactionId.CopyTo(req.AsSpan(8, 12));
        return req;
    }

    private static bool TryParseBindingResponse(ReadOnlySpan<byte> buf, out IPEndPoint endpoint)
    {
        endpoint = new IPEndPoint(IPAddress.None, 0);
        if (buf.Length < 20) return false;

        ushort msgType = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(0, 2));
        ushort msgLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(2, 2));
        uint cookie = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(4, 4));
        if (msgType != MsgTypeBindingResponse || cookie != StunMagicCookie || 20 + msgLen > buf.Length)
            return false;

        int pos = 20;
        int end = 20 + msgLen;
        while (pos + 4 <= end)
        {
            ushort attrType = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos, 2));
            ushort attrLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos + 2, 2));
            pos += 4;
            if (pos + attrLen > end) break;

            if (attrType == AttrXorMappedAddress && attrLen >= 8 && buf[pos + 1] == 0x01)
            {
                ushort xPort = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos + 2, 2));
                int port = xPort ^ (int)(StunMagicCookie >> 16);
                uint xAddr = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos + 4, 4));
                uint ipUint = xAddr ^ StunMagicCookie;
                Span<byte> ipBytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(ipBytes, ipUint);
                endpoint = new IPEndPoint(new IPAddress(ipBytes), port);
                return true;
            }
            if (attrType == AttrMappedAddress && attrLen >= 8 && buf[pos + 1] == 0x01)
            {
                int port = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos + 2, 2));
                endpoint = new IPEndPoint(new IPAddress(buf.Slice(pos + 4, 4)), port);
                return true;
            }

            pos += (attrLen + 3) & ~3; // 4-byte padding
        }

        return false;
    }

    private static IEnumerable<IPAddress> GetLocalIPv4Addresses()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(uni.Address))
                    {
                        yield return uni.Address;
                    }
                }
            }
        }
        finally
        {
        }
    }
}
