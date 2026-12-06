using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace OmniWatch.Protocols.Onvif;

public sealed record DiscoveredOnvifDevice(
    string Host,
    int Port,
    string ServiceUrl,
    string Name,
    string Hardware,
    string DisplaySummary);

/// <summary>
/// Zero-dependency WS-Discovery (UDP multicast 239.255.255.250:3702) scanner
/// that discovers ONVIF IP cameras, NVRs, and DVRs on the local network.
/// Works identically for both international and Mainland China firmware devices with ONVIF enabled.
/// </summary>
public static class OnvifDiscoveryService
{
    private const string MulticastAddress = "239.255.255.250";
    private const int MulticastPort = 3702;

    public static async Task<List<DiscoveredOnvifDevice>> DiscoverAsync(
        int timeoutMs = 2200,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, DiscoveredOnvifDevice>(StringComparer.OrdinalIgnoreCase);

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.ReceiveTimeout = 500;

        var multicastEp = new IPEndPoint(IPAddress.Parse(MulticastAddress), MulticastPort);

        // Send two standard probes (NetworkVideoTransmitter + generic Device) to maximize compatibility
        var probes = new[]
        {
            BuildProbeXml("dn:NetworkVideoTransmitter"),
            BuildProbeXml("tds:Device")
        };

        foreach (var xml in probes)
        {
            var bytes = Encoding.UTF8.GetBytes(xml);
            try
            {
                await udp.SendAsync(bytes, bytes.Length, multicastEp).ConfigureAwait(false);
            }
            catch
            {
                // Ignore transient send errors on isolated interfaces
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 800, 8000));

        while (!timeoutCts.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                var payload = Encoding.UTF8.GetString(recv.Buffer);
                var device = TryParseProbeMatch(payload, recv.RemoteEndPoint.Address.ToString());
                if (device is not null)
                {
                    var key = $"{device.Host}:{device.Port}";
                    results.TryAdd(key, device);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed UDP packets
            }
        }

        return results.Values
            .OrderBy(d => d.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Port)
            .ToList();
    }

    private static string BuildProbeXml(string probeType)
    {
        var msgId = $"uuid:{Guid.NewGuid():D}";
        return
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope"
                        xmlns:w="http://schemas.xmlsoap.org/ws/2004/08/addressing"
                        xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery"
                        xmlns:dn="http://www.onvif.org/ver10/network/wsdl"
                        xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
              <e:Header>
                <w:MessageID>{msgId}</w:MessageID>
                <w:To e:mustUnderstand="true">urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>
                <w:Action a:mustUnderstand="true" xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing">http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action>
              </e:Header>
              <e:Body>
                <d:Probe>
                  <d:Types>{probeType}</d:Types>
                </d:Probe>
              </e:Body>
            </e:Envelope>
            """;
    }

    private static DiscoveredOnvifDevice? TryParseProbeMatch(string xml, string fallbackIp)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var xaddrsText = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "XAddrs")?.Value;
            if (string.IsNullOrWhiteSpace(xaddrsText))
                return null;

            var xaddrs = xaddrsText.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
            Uri? bestUri = null;
            foreach (var raw in xaddrs)
            {
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                    continue;
                if (uri.HostNameType == UriHostNameType.IPv4)
                {
                    bestUri = uri;
                    break;
                }
                bestUri ??= uri;
            }

            if (bestUri is null)
                return null;

            var host = string.IsNullOrWhiteSpace(bestUri.Host) ? fallbackIp : bestUri.Host;
            var port = bestUri.Port > 0 ? bestUri.Port : 80;

            var scopesText = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Scopes")?.Value ?? string.Empty;
            var scopes = scopesText.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);

            string name = string.Empty;
            string hardware = string.Empty;
            foreach (var s in scopes)
            {
                const string namePrefix = "onvif://www.onvif.org/name/";
                const string hwPrefix = "onvif://www.onvif.org/hardware/";
                if (string.IsNullOrEmpty(name) && s.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                    name = Uri.UnescapeDataString(s[namePrefix.Length..]).Replace('_', ' ').Trim();
                else if (string.IsNullOrEmpty(hardware) && s.StartsWith(hwPrefix, StringComparison.OrdinalIgnoreCase))
                    hardware = Uri.UnescapeDataString(s[hwPrefix.Length..]).Replace('_', ' ').Trim();
            }

            var displayName = !string.IsNullOrWhiteSpace(name) ? name
                : !string.IsNullOrWhiteSpace(hardware) ? hardware
                : $"ONVIF ({host})";

            var summary = !string.IsNullOrWhiteSpace(hardware) && !string.Equals(displayName, hardware, StringComparison.OrdinalIgnoreCase)
                ? $"{displayName} [{hardware}] — {host}:{port}"
                : $"{displayName} — {host}:{port}";

            return new DiscoveredOnvifDevice(host, port, bestUri.ToString(), displayName, hardware, summary);
        }
        catch
        {
            return null;
        }
    }
}
