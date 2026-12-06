using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using OmniWatch.Core.Models;
using OmniWatch.Protocols.Onvif;

namespace OmniWatch.Protocols.Discovery;

public sealed record DiscoveredLanDevice(
    DvrProtocolType Protocol,
    string BrandTag,
    string Host,
    int Port,
    int? RtspPort,
    string Name,
    string? Model,
    string? Mac,
    int? SuggestedChannels,
    string? OnvifServiceUrl,
    string DisplaySummary);

/// <summary>
/// Multi-protocol parallel LAN radar scanner that simultaneously discovers:
/// 1. ONVIF devices (WS-Discovery UDP 239.255.255.250:3702)
/// 2. Hikvision devices (SADP UDP 239.255.255.250:37020)
/// 3. Dahua devices (DHIP / ConfigTool UDP 239.255.255.251:37810)
/// 4. XMeye / iCSee devices (DVRIP Search UDP 255.255.255.255:34569)
/// 5. UPnP / SSDP surveillance devices (UDP 239.255.255.250:1900)
/// Deduplicates devices by IP and prioritizes native brand protocols (which support richer playback) over generic ONVIF/UPnP.
/// </summary>
public static class LanDeviceScannerService
{
    public static async Task<List<DiscoveredLanDevice>> ScanAllAsync(
        int timeoutMs = 2400,
        CancellationToken ct = default)
    {
        var tasks = new[]
        {
            SafeScanAsync(() => ScanOnvifAsync(timeoutMs, ct)),
            SafeScanAsync(() => ScanHikvisionSadpAsync(timeoutMs, ct)),
            SafeScanAsync(() => ScanDahuaDhipAsync(timeoutMs, ct)),
            SafeScanAsync(() => ScanXMeyeDvripAsync(timeoutMs, ct)),
            SafeScanAsync(() => ScanSsdpSurveillanceAsync(timeoutMs, ct))
        };

        var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
        var mergedByHost = new Dictionary<string, DiscoveredLanDevice>(StringComparer.OrdinalIgnoreCase);

        foreach (var batch in batches)
        {
            foreach (var dev in batch)
            {
                if (string.IsNullOrWhiteSpace(dev.Host))
                    continue;

                if (!mergedByHost.TryGetValue(dev.Host, out var existing))
                {
                    mergedByHost[dev.Host] = dev;
                    continue;
                }

                // Prefer native vendor protocol (Hikvision/Dahua/XMeye) over generic ONVIF/UPnP while retaining metadata
                int existingRank = GetProtocolPriority(existing.Protocol);
                int newRank = GetProtocolPriority(dev.Protocol);
                if (newRank > existingRank)
                {
                    mergedByHost[dev.Host] = dev with
                    {
                        OnvifServiceUrl = dev.OnvifServiceUrl ?? existing.OnvifServiceUrl,
                        Mac = dev.Mac ?? existing.Mac,
                        SuggestedChannels = dev.SuggestedChannels ?? existing.SuggestedChannels
                    };
                }
                else
                {
                    mergedByHost[dev.Host] = existing with
                    {
                        OnvifServiceUrl = existing.OnvifServiceUrl ?? dev.OnvifServiceUrl,
                        Mac = existing.Mac ?? dev.Mac,
                        SuggestedChannels = existing.SuggestedChannels ?? dev.SuggestedChannels
                    };
                }
            }
        }

        return mergedByHost.Values
            .OrderByDescending(d => GetProtocolPriority(d.Protocol))
            .ThenBy(d => d.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int GetProtocolPriority(DvrProtocolType proto) => proto switch
    {
        DvrProtocolType.Hikvision => 50,
        DvrProtocolType.Dahua => 50,
        DvrProtocolType.XMeye => 45,
        DvrProtocolType.Uniview => 45,
        DvrProtocolType.Onvif => 30,
        _ => 10
    };

    private static async Task<List<DiscoveredLanDevice>> SafeScanAsync(Func<Task<List<DiscoveredLanDevice>>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch
        {
            return [];
        }
    }

    // 1. ONVIF WS-Discovery (UDP 3702)
    private static async Task<List<DiscoveredLanDevice>> ScanOnvifAsync(int timeoutMs, CancellationToken ct)
    {
        var raw = await OnvifDiscoveryService.DiscoverAsync(timeoutMs, ct).ConfigureAwait(false);
        return raw.Select(d =>
        {
            var summary = !string.IsNullOrWhiteSpace(d.Hardware) && !string.Equals(d.Name, d.Hardware, StringComparison.OrdinalIgnoreCase)
                ? $"[ONVIF] {d.Name} ({d.Hardware}) — {d.Host}:{d.Port}"
                : $"[ONVIF] {d.Name} — {d.Host}:{d.Port}";
            return new DiscoveredLanDevice(
                DvrProtocolType.Onvif,
                "ONVIF",
                d.Host,
                d.Port,
                null,
                d.Name,
                string.IsNullOrWhiteSpace(d.Hardware) ? null : d.Hardware,
                null,
                null,
                d.ServiceUrl,
                summary);
        }).ToList();
    }

    // 2. Hikvision SADP (UDP Multicast 239.255.255.250:37020)
    private static async Task<List<DiscoveredLanDevice>> ScanHikvisionSadpAsync(int timeoutMs, CancellationToken ct)
    {
        var results = new Dictionary<string, DiscoveredLanDevice>(StringComparer.OrdinalIgnoreCase);
        using var udp = CreateMulticastUdpClient(37020, "239.255.255.250");

        var probeXml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><Probe><Uuid>{Guid.NewGuid():D}</Uuid><Types>inquiry</Types></Probe>";
        var bytes = Encoding.UTF8.GetBytes(probeXml);
        var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 37020);
        await udp.SendAsync(bytes, bytes.Length, target).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var xmlText = Encoding.UTF8.GetString(recv.Buffer).Trim('\0', ' ', '\r', '\n');
                if (!xmlText.Contains("ProbeMatch", StringComparison.OrdinalIgnoreCase))
                    continue;

                var doc = XDocument.Parse(xmlText);
                string? GetElem(string name) =>
                    doc.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

                var ip = GetElem("IPv4Address");
                if (string.IsNullOrWhiteSpace(ip))
                    ip = recv.RemoteEndPoint.Address.ToString();

                var model = GetElem("DeviceDescription") ?? "Hikvision Device";
                var mac = GetElem("MAC");
                int.TryParse(GetElem("HttpPort"), out var httpPort);
                int.TryParse(GetElem("AnalogChannelNum"), out var analogCh);
                int.TryParse(GetElem("DigitalChannelNum"), out var digitalCh);
                int totalCh = analogCh + digitalCh;
                int? channels = totalCh is >= 1 and <= 36 ? totalCh : null;

                var chTag = channels.HasValue ? $" ({channels.Value} 路)" : string.Empty;
                var summary = $"[Hikvision 海康] {model}{chTag} — {ip}:554";
                results[ip] = new DiscoveredLanDevice(
                    DvrProtocolType.Hikvision,
                    "Hikvision",
                    ip,
                    httpPort > 0 ? httpPort : 554,
                    554,
                    model,
                    model,
                    mac,
                    channels,
                    null,
                    summary);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }

        return results.Values.ToList();
    }

    // 3. Dahua DHIP / ConfigTool (UDP Multicast 239.255.255.251:37810)
    private static async Task<List<DiscoveredLanDevice>> ScanDahuaDhipAsync(int timeoutMs, CancellationToken ct)
    {
        var results = new Dictionary<string, DiscoveredLanDevice>(StringComparer.OrdinalIgnoreCase);
        using var udp = CreateMulticastUdpClient(37810, "239.255.255.251");

        const string body = "{\"method\":\"DHDiscover.search\",\"params\":{\"mac\":\"\",\"uni\":1}}\n";
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var packet = new byte[32 + bodyBytes.Length];
        packet[0] = 0x20;
        packet[4] = (byte)'D';
        packet[5] = (byte)'H';
        packet[6] = (byte)'I';
        packet[7] = (byte)'P';
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16, 4), (uint)bodyBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24, 4), (uint)bodyBytes.Length);
        Buffer.BlockCopy(bodyBytes, 0, packet, 32, bodyBytes.Length);

        var target = new IPEndPoint(IPAddress.Parse("239.255.255.251"), 37810);
        await udp.SendAsync(packet, packet.Length, target).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (recv.Buffer.Length <= 32)
                    continue;

                var jsonText = Encoding.UTF8.GetString(recv.Buffer, 32, recv.Buffer.Length - 32).Trim('\0', ' ', '\r', '\n');
                if (!jsonText.Contains("DHDiscover", StringComparison.OrdinalIgnoreCase) &&
                    !jsonText.Contains("deviceInfo", StringComparison.OrdinalIgnoreCase))
                    continue;

                using var doc = JsonDocument.Parse(jsonText);
                if (!doc.RootElement.TryGetProperty("params", out var paramsEl) ||
                    !paramsEl.TryGetProperty("deviceInfo", out var info))
                    continue;

                string? ip = null;
                if (info.TryGetProperty("IPv4Address", out var ipv4El) &&
                    ipv4El.TryGetProperty("IPAddress", out var addrEl))
                {
                    ip = addrEl.GetString();
                }
                if (string.IsNullOrWhiteSpace(ip))
                    ip = recv.RemoteEndPoint.Address.ToString();

                var model = info.TryGetProperty("DeviceType", out var dt) ? dt.GetString() : null;
                var name = info.TryGetProperty("MachineName", out var mn) && !string.IsNullOrWhiteSpace(mn.GetString())
                    ? mn.GetString()!
                    : (!string.IsNullOrWhiteSpace(model) ? model : "Dahua Device");
                var mac = paramsEl.TryGetProperty("mac", out var macEl) ? macEl.GetString() : null;

                int httpPort = info.TryGetProperty("HttpPort", out var hp) && hp.TryGetInt32(out var hpVal) ? hpVal : 80;
                int? channels = info.TryGetProperty("VideoInputChannels", out var vc) && vc.TryGetInt32(out var vcVal) && vcVal is >= 1 and <= 36
                    ? vcVal
                    : null;

                var chTag = channels.HasValue ? $" ({channels.Value} 路)" : string.Empty;
                var summary = $"[Dahua 大華] {name}{chTag} — {ip}:554";
                results[ip] = new DiscoveredLanDevice(
                    DvrProtocolType.Dahua,
                    "Dahua",
                    ip,
                    httpPort > 0 ? httpPort : 554,
                    554,
                    name,
                    model,
                    mac,
                    channels,
                    null,
                    summary);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }

        return results.Values.ToList();
    }

    // 4. XMeye / iCSee DVRIP Broadcast Discovery (UDP 255.255.255.255:34569)
    private static async Task<List<DiscoveredLanDevice>> ScanXMeyeDvripAsync(int timeoutMs, CancellationToken ct)
    {
        var results = new Dictionary<string, DiscoveredLanDevice>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { udp.Client.Bind(new IPEndPoint(IPAddress.Any, 34569)); } catch { }

        // 20-byte DVRIP IPSEARCH_REQ header (MsgId = 1530 / 0x05FA)
        var probe = new byte[20];
        probe[0] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(probe.AsSpan(14, 2), 1530);

        await udp.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, 34569)).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (recv.Buffer.Length <= 20 || recv.Buffer[0] != 0xFF)
                    continue;

                var msgId = BinaryPrimitives.ReadUInt16LittleEndian(recv.Buffer.AsSpan(14, 2));
                if (msgId != 1531) // IPSEARCH_RSP
                    continue;

                var jsonText = Encoding.UTF8.GetString(recv.Buffer, 20, recv.Buffer.Length - 20).Trim('\0', ' ', '\r', '\n');
                using var doc = JsonDocument.Parse(jsonText);
                if (!doc.RootElement.TryGetProperty("NetWork.NetCommon", out var net))
                    continue;

                var ip = TryParseHexLittleEndianIp(net.TryGetProperty("HostIP", out var hip) ? hip.GetString() : null)
                    ?? recv.RemoteEndPoint.Address.ToString();
                var hostName = net.TryGetProperty("HostName", out var hn) && !string.IsNullOrWhiteSpace(hn.GetString())
                    ? hn.GetString()!
                    : $"XMeye ({ip})";
                var mac = net.TryGetProperty("MAC", out var macEl) ? macEl.GetString() : null;
                int tcpPort = net.TryGetProperty("TCPPort", out var tp) && tp.TryGetInt32(out var tpVal) && tpVal > 0 ? tpVal : 34567;
                int? channels = net.TryGetProperty("ChannelNum", out var cn) && cn.TryGetInt32(out var cnVal) && cnVal is >= 1 and <= 36
                    ? cnVal
                    : null;

                var chTag = channels.HasValue ? $" ({channels.Value} 路)" : string.Empty;
                var summary = $"[XMeye 雄邁] {hostName}{chTag} — {ip}:{tcpPort}";
                results[ip] = new DiscoveredLanDevice(
                    DvrProtocolType.XMeye,
                    "XMeye",
                    ip,
                    tcpPort,
                    554,
                    hostName,
                    hostName,
                    mac,
                    channels,
                    null,
                    summary);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }

        return results.Values.ToList();
    }

    // 5. SSDP / UPnP Surveillance Device Discovery (UDP 239.255.255.250:1900)
    private static async Task<List<DiscoveredLanDevice>> ScanSsdpSurveillanceAsync(int timeoutMs, CancellationToken ct)
    {
        var results = new Dictionary<string, DiscoveredLanDevice>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;

        const string mSearch =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 2\r\n" +
            "ST: ssdp:all\r\n\r\n";

        var bytes = Encoding.ASCII.GetBytes(mSearch);
        await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900)).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(recv.Buffer);
                if (!LooksLikeSurveillanceSsdp(text))
                    continue;

                var ip = recv.RemoteEndPoint.Address.ToString();
                var server = ExtractHeaderValue(text, "SERVER") ?? "UPnP Camera";
                var location = ExtractHeaderValue(text, "LOCATION");
                int port = 80;
                if (!string.IsNullOrWhiteSpace(location) && Uri.TryCreate(location, UriKind.Absolute, out var locUri) && locUri.Port > 0)
                    port = locUri.Port;

                var inferredProto = InferProtocolFromBanner(text);
                var brandTag = ProtocolPresets.GetProtocolDisplayTag(inferredProto);
                var shortName = server.Length > 34 ? server[..34] : server;
                var summary = $"[{brandTag} · UPnP] {shortName} — {ip}:{port}";

                results.TryAdd(ip, new DiscoveredLanDevice(
                    inferredProto,
                    brandTag,
                    ip,
                    port,
                    inferredProto == DvrProtocolType.Onvif ? null : 554,
                    shortName,
                    shortName,
                    null,
                    null,
                    null,
                    summary));
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }

        return results.Values.ToList();
    }

    private static UdpClient CreateMulticastUdpClient(int multicastPort, string multicastGroup)
    {
        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try
        {
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, multicastPort));
            udp.JoinMulticastGroup(IPAddress.Parse(multicastGroup));
        }
        catch
        {
            // If another vendor tool holds the exact port, fall back to ephemeral port (unicast replies still arrive)
        }
        return udp;
    }

    private static string? TryParseHexLittleEndianIp(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var clean = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        if (!uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw))
            return null;
        var b0 = raw & 0xFF;
        var b1 = (raw >> 8) & 0xFF;
        var b2 = (raw >> 16) & 0xFF;
        var b3 = (raw >> 24) & 0xFF;
        return $"{b0}.{b1}.{b2}.{b3}";
    }

    private static bool LooksLikeSurveillanceSsdp(string response)
    {
        var keywords = new[]
        {
            "hikvision", "dahua", "uniview", "unv", "vivotek", "axis", "reolink",
            "ipcam", "nvr", "dvr", "onvif", "camera", "lilin", "hanwha", "tapo", "vigi", "vacron", "hisharp"
        };
        foreach (var k in keywords)
        {
            if (response.Contains(k, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static DvrProtocolType InferProtocolFromBanner(string text)
    {
        if (text.Contains("hikvision", StringComparison.OrdinalIgnoreCase)) return DvrProtocolType.Hikvision;
        if (text.Contains("dahua", StringComparison.OrdinalIgnoreCase)) return DvrProtocolType.Dahua;
        if (text.Contains("uniview", StringComparison.OrdinalIgnoreCase) || text.Contains("unv", StringComparison.OrdinalIgnoreCase)) return DvrProtocolType.Uniview;
        return DvrProtocolType.Onvif;
    }

    private static string? ExtractHeaderValue(string httpHeaders, string headerName)
    {
        foreach (var rawLine in httpHeaders.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith(headerName + ":", StringComparison.OrdinalIgnoreCase))
                return line[(headerName.Length + 1)..].Trim();
        }
        return null;
    }
}
