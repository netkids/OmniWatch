using System.Net;
using System.Net.Sockets;

namespace OmniWatch.Tunnel;

/// <summary>
/// Performs authenticated UDP hole-punching across LAN + STUN public candidates.
/// Uses AES-256-GCM encrypted PUNCH / PUNCH_ACK packets derived from the per-session key
/// so stray internet scanners cannot spoof or hijack the UDP peer lock.
/// </summary>
public static class UdpHolePuncher
{
    private const byte MagicPunch = 0x50;    // 'P'
    private const byte MagicPunchAck = 0x51; // 'Q'

    public static async Task<IPEndPoint?> PunchAsync(
        UdpClient udp,
        IReadOnlyList<string> remoteCandidates,
        byte[] sessionKey,
        byte sendDirection,
        byte recvDirection,
        int timeoutMs,
        CancellationToken ct)
    {
        var endpoints = ParseCandidates(remoteCandidates);
        if (endpoints.Count == 0)
            return null;

        ulong txCounter = 1;
        IPEndPoint? confirmedRemote = null;
        bool receivedPeerAck = false;
        bool receivedPeerPunch = false;

        using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        punchCts.CancelAfter(timeoutMs);
        var token = punchCts.Token;

        // Background receiver waiting for valid decrypted PUNCH / PUNCH_ACK
        var recvTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(token).ConfigureAwait(false);
                    if (!TunnelCrypto.TryDecrypt(sessionKey, recvDirection, res.Buffer, out var plain) || plain.Length < 1)
                        continue;

                    byte kind = plain[0];
                    if (kind == MagicPunch)
                    {
                        receivedPeerPunch = true;
                        confirmedRemote = res.RemoteEndPoint;
                        // Reply immediately with authenticated PUNCH_ACK to the observed source IP:Port
                        var ack = TunnelCrypto.Encrypt(sessionKey, sendDirection, Interlocked.Increment(ref txCounter), [MagicPunchAck]);
                        await udp.SendAsync(ack, res.RemoteEndPoint, token).ConfigureAwait(false);
                    }
                    else if (kind == MagicPunchAck)
                    {
                        receivedPeerAck = true;
                        confirmedRemote = res.RemoteEndPoint;
                        if (receivedPeerPunch)
                            return;
                    }

                    if (receivedPeerPunch && receivedPeerAck && confirmedRemote is not null)
                        return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SocketException)
                {
                    // Ignore ICMP Port Unreachable while punching closed NAT mappings
                }
            }
        }, CancellationToken.None);

        // Fire PUNCH bursts to all remote candidates (and confirmedRemote once seen) every 110ms
        try
        {
            while (!token.IsCancellationRequested && !(receivedPeerPunch && receivedPeerAck))
            {
                var punchPkt = TunnelCrypto.Encrypt(sessionKey, sendDirection, Interlocked.Increment(ref txCounter), [MagicPunch]);
                foreach (var ep in endpoints)
                {
                    try { await udp.SendAsync(punchPkt, ep, token).ConfigureAwait(false); } catch { }
                }

                if (confirmedRemote is not null)
                {
                    var ackPkt = TunnelCrypto.Encrypt(sessionKey, sendDirection, Interlocked.Increment(ref txCounter), [MagicPunchAck]);
                    try { await udp.SendAsync(ackPkt, confirmedRemote, token).ConfigureAwait(false); } catch { }
                }

                await Task.Delay(110, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        // Send a final ACK pair so the remote side also completes cleanly if it was waiting on our ACK
        if (confirmedRemote is not null && !ct.IsCancellationRequested)
        {
            try
            {
                var finalAck = TunnelCrypto.Encrypt(sessionKey, sendDirection, Interlocked.Increment(ref txCounter), [MagicPunchAck]);
                await udp.SendAsync(finalAck, confirmedRemote, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        punchCts.Cancel();
        try { await recvTask.ConfigureAwait(false); } catch { }

        return (confirmedRemote is not null && (receivedPeerAck || receivedPeerPunch))
            ? confirmedRemote
            : null;
    }

    private static List<IPEndPoint> ParseCandidates(IReadOnlyList<string> candidates)
    {
        var list = new List<IPEndPoint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw) || !seen.Add(raw.Trim()))
                continue;
            var idx = raw.LastIndexOf(':');
            if (idx <= 0) continue;
            if (IPAddress.TryParse(raw[..idx].Trim(), out var ip) &&
                int.TryParse(raw[(idx + 1)..].Trim(), out var port) &&
                ip.AddressFamily == AddressFamily.InterNetwork &&
                port is > 0 and <= 65535)
            {
                list.Add(new IPEndPoint(ip, port));
            }
        }
        return list;
    }
}
