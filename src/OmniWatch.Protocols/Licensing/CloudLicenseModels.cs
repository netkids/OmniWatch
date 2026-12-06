using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace OmniWatch.Protocols.Licensing;

public sealed class CloudLicenseRequest
{
    [JsonPropertyName("appId")]
    public string AppId { get; set; } = "OmniWatch";

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = "1.0.0";

    [JsonPropertyName("machineId")]
    public string MachineId { get; set; } = string.Empty;

    [JsonPropertyName("machineName")]
    public string MachineName { get; set; } = string.Empty;

    [JsonPropertyName("activationCode")]
    public string ActivationCode { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }

    [JsonPropertyName("nonce")]
    public string Nonce { get; set; } = string.Empty;
}

public sealed class CloudLicenseEncryptedResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>Base64-encoded 12-byte AES-256-GCM nonce/IV.</summary>
    [JsonPropertyName("iv")]
    public string? Iv { get; set; }

    /// <summary>Base64-encoded 16-byte AES-256-GCM authentication tag.</summary>
    [JsonPropertyName("tag")]
    public string? Tag { get; set; }

    /// <summary>Base64-encoded AES-256-GCM ciphertext of CloudLicensePayload JSON.</summary>
    [JsonPropertyName("ciphertext")]
    public string? Ciphertext { get; set; }
}

/// <summary>
/// Decrypted authorization payload issued dynamically by the official cloud license server.
/// </summary>
public sealed class CloudLicensePayload
{
    [JsonPropertyName("licenseId")]
    public string LicenseId { get; set; } = string.Empty;

    [JsonPropertyName("plan")]
    public string Plan { get; set; } = "Standard";

    [JsonPropertyName("customer")]
    public string? Customer { get; set; }

    [JsonPropertyName("machineId")]
    public string MachineId { get; set; } = string.Empty;

    /// <summary>Official TUTK Kalay License Key provisioned dynamically (never stored in plaintext on disk).</summary>
    [JsonPropertyName("tutkLicenseKey")]
    public string? TutkLicenseKey { get; set; }

    /// <summary>Optional Hikvision EZVIZ / Hik-Connect OAuth AccessToken provisioned dynamically (auto-refreshed in memory).</summary>
    [JsonPropertyName("ezvizAccessToken")]
    public string? EzvizAccessToken { get; set; }

    /// <summary>Optional Hikvision EZVIZ / Hik-Connect API host (defaults to open.ys7.com).</summary>
    [JsonPropertyName("ezvizServerAddress")]
    public string? EzvizServerAddress { get; set; }

    /// <summary>Optional Hikvision EZVIZ / Hik-Connect developer AppID / AppKey.</summary>
    [JsonPropertyName("ezvizAppId")]
    public string? EzvizAppId { get; set; }

    [JsonPropertyName("allowP2p")]
    public bool AllowP2p { get; set; } = true;

    [JsonPropertyName("allowAi")]
    public bool AllowAi { get; set; } = true;

    [JsonPropertyName("maxChannels")]
    public int MaxChannels { get; set; } = 36;

    [JsonPropertyName("issuedAtUnix")]
    public long IssuedAtUnix { get; set; }

    /// <summary>Unix timestamp (seconds) when this license expires. 0 means perpetual.</summary>
    [JsonPropertyName("expiresAtUnix")]
    public long ExpiresAtUnix { get; set; }

    /// <summary>How many hours the client may keep using a DPAPI-encrypted cached lease when offline.</summary>
    [JsonPropertyName("offlineGraceHours")]
    public int OfflineGraceHours { get; set; } = 24;

    /// <summary>Recommended periodic online refresh interval in seconds (default 6 hours).</summary>
    [JsonPropertyName("refreshAfterSec")]
    public int RefreshAfterSec { get; set; } = 21600;

    [JsonIgnore]
    public bool IsExpired =>
        ExpiresAtUnix > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() > ExpiresAtUnix;

    [JsonIgnore]
    public string ExpiresDisplayText =>
        ExpiresAtUnix <= 0
            ? "永久有效"
            : DateTimeOffset.FromUnixTimeSeconds(ExpiresAtUnix).LocalDateTime.ToString("yyyy/MM/dd HH:mm");
}

public sealed record CloudLicenseFetchResult(
    bool Success,
    bool FromOfflineCache,
    string StatusCode,
    string Message,
    CloudLicensePayload? Payload);

/// <summary>
/// Generates a stable, privacy-preserving SHA-256 hardware machine fingerprint for license binding.
/// </summary>
public static class MachineIdProvider
{
    private static string? _cached;

    public static string GetMachineId()
    {
        if (!string.IsNullOrEmpty(_cached))
            return _cached;

        var parts = new List<string>(4);

        // 1. Windows MachineGuid via Win32 advapi32 RegGetValueW (zero extra NuGet dependency)
        if (OperatingSystem.IsWindows())
        {
            var guid = TryReadWindowsMachineGuid();
            if (!string.IsNullOrWhiteSpace(guid))
                parts.Add($"WG:{guid.Trim()}");
        }

        // 2. Stable physical NIC MAC address (first non-loopback / non-virtual Ethernet or Wi-Fi adapter)
        try
        {
            var mac = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Select(n => n.GetPhysicalAddress().ToString())
                .Where(a => !string.IsNullOrWhiteSpace(a) && a.Length >= 12)
                .OrderBy(a => a, StringComparer.Ordinal)
                .FirstOrDefault();

            if (!string.IsNullOrEmpty(mac))
                parts.Add($"MAC:{mac}");
        }
        catch
        {
        }

        // 3. Fallback host name + processor count
        if (parts.Count == 0)
            parts.Add($"HOST:{Environment.MachineName}:{Environment.ProcessorCount}");

        var raw = string.Join("|", parts);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"OmniWatch.MachineId.v1|{raw}"));
        var hex = Convert.ToHexString(hash)[..24];
        // Format cleanly as XXXX-XXXX-XXXX-XXXX-XXXX-XXXX for easy customer support reading
        _cached = $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..24]}";
        return _cached;
    }

    private static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x80000002));
    private const uint RrfRtRegSz = 0x00000002;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(
        IntPtr hkey,
        string lpSubKey,
        string lpValue,
        uint dwFlags,
        out uint pdwType,
        StringBuilder? pvData,
        ref uint pcbData);

    private static string? TryReadWindowsMachineGuid()
    {
        try
        {
            uint size = 256;
            var sb = new StringBuilder(128);
            int res = RegGetValueW(HkeyLocalMachine, @"SOFTWARE\Microsoft\Cryptography", "MachineGuid", RrfRtRegSz, out _, sb, ref size);
            return res == 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }
}
