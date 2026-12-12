using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using OmniWatch.Core.Models;

namespace OmniWatch.Core.Services;

/// <summary>
/// Represents one detected external surveillance client configuration source on this PC.
/// </summary>
public sealed record DetectedExternalConfig(
    string BrandId,
    string BrandDisplayName,
    string SourceDescription,
    string SourcePathOrKey,
    List<DvrEndpoint> Endpoints,
    bool HasEncryptedPasswords = false)
{
    public string PreviewSummary
    {
        get
        {
            var sample = string.Join("、", Endpoints.Take(2).Select(e =>
                string.IsNullOrWhiteSpace(e.Alias) || string.Equals(e.Alias, e.Host, StringComparison.OrdinalIgnoreCase)
                    ? $"{e.Host}:{e.Port}"
                    : $"{e.Alias} ({e.Host}:{e.Port})"));
            if (Endpoints.Count > 2)
                sample += $" 等 {Endpoints.Count} 筆";
            return sample;
        }
    }
}

/// <summary>
/// Multi-brand read-only detector and importer for legacy PC DVR/NVR client software configurations:
/// - iWatchDVR / iCatch (official + OEM AppData XML)
/// - HME 環名 DVRRemoteAP (HKCU\Software\DVRRemoteAP registry, P2Pinfo.ini, exported CSV)
/// - HME 環名 hCMS (DVRSetting.ini / DvrExport.ini)
/// - Dahua SmartPSS / SmartPSS Lite (DeviceList.xml / devices.xml / CSV)
/// - Hikvision iVMS-4200 / SADP (XML / CSV)
/// - Generic multi-brand XML / INI / CSV site lists
/// Never modifies external software files or registry entries.
/// </summary>
public static partial class MultiBrandConfigImporter
{
    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x80000001));
    private const int KeyRead = 0x20019;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;
    private const uint RegDword = 4;

    /// <summary>
    /// Scans this machine (read-only) for all supported surveillance software configurations.
    /// </summary>
    public static List<DetectedExternalConfig> DetectAllInstalledConfigs()
    {
        var results = new List<DetectedExternalConfig>();

        // 1. iWatchDVR / iCatch (official GUID + all OEM sibling directories under %APPDATA%)
        DetectIWatchDvrConfigs(results);

        // 2. HME 環名 DVRRemoteAP (Windows Registry + P2Pinfo.ini)
        DetectHmeDvrRemoteApConfigs(results);

        // 3. HME 環名 hCMS (DVRSetting.ini / DvrExport.ini)
        DetectHmeHcmsConfigs(results);

        // 4. Dahua SmartPSS / SmartPSS Lite
        DetectDahuaSmartPssConfigs(results);

        // 5. Hikvision iVMS-4200 / Guarding Vision
        DetectHikvisionIvmsConfigs(results);

        return results;
    }

    /// <summary>
    /// Parses an arbitrary external config file (.xml, .ini, .csv) and auto-detects the brand format.
    /// </summary>
    public static (string BrandLabel, List<DvrEndpoint> Endpoints, bool HasEncryptedPasswords) ImportExternalFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (string.Empty, [], false);

        var ext = Path.GetExtension(filePath);
        if (string.Equals(ext, ".xml", StringComparison.OrdinalIgnoreCase))
            return ImportXmlFile(filePath);

        if (string.Equals(ext, ".ini", StringComparison.OrdinalIgnoreCase))
            return ImportIniFile(filePath);

        if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
            return ImportCsvFile(filePath);

        return (string.Empty, [], false);
    }

    // =========================================================================
    // 1. iWatchDVR / iCatch
    // =========================================================================

    private static void DetectIWatchDvrConfigs(List<DetectedExternalConfig> results)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddXml(string path, string desc)
        {
            if (!File.Exists(path) || !seen.Add(Path.GetFullPath(path)))
                return;
            try
            {
                var eps = AppConfigStore.ImportFromIWatchDvrXml(path);
                if (eps.Count > 0)
                {
                    results.Add(new DetectedExternalConfig(
                        BrandId: "iWatchDVR",
                        BrandDisplayName: "iWatchDVR / iCatch (小可取)",
                        SourceDescription: desc,
                        SourcePathOrKey: path,
                        Endpoints: eps));
                }
            }
            catch
            {
                // Skip malformed XML
            }
        }

        TryAddXml(AppConfigStore.GetDefaultIWatchDvrXmlPath(), "原廠設定檔 (iWatchDVR.xml)");

        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (Directory.Exists(appData))
            {
                foreach (var dir in Directory.EnumerateDirectories(appData))
                {
                    var candidate = Path.Combine(dir, "preference", "iWatchDVR.xml");
                    if (File.Exists(candidate))
                        TryAddXml(candidate, $"OEM 貼牌設定檔 ({Path.GetFileName(dir)}\\iWatchDVR.xml)");
                }
            }
        }
        catch
        {
            // Ignore inaccessible AppData folders
        }
    }

    // =========================================================================
    // 2. HME 環名 DVRRemoteAP (Registry + P2Pinfo.ini)
    // =========================================================================

    private static void DetectHmeDvrRemoteApConfigs(List<DetectedExternalConfig> results)
    {
        // 2A. Windows Registry: HKCU\Software\DVRRemoteAP
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var (eps, hasEncryptedPw) = ReadHmeDvrRemoteApRegistry();
                if (eps.Count > 0)
                {
                    results.Add(new DetectedExternalConfig(
                        BrandId: "HmeDvrRemoteAp",
                        BrandDisplayName: "環名 HME — DVRRemoteAP",
                        SourceDescription: @"Windows 登錄檔 (HKCU\Software\DVRRemoteAP)",
                        SourcePathOrKey: @"HKCU\Software\DVRRemoteAP",
                        Endpoints: eps,
                        HasEncryptedPasswords: hasEncryptedPw));
                }
            }
            catch
            {
                // Ignore registry read failures
            }
        }

        // 2B. P2Pinfo.ini (Note: HME's official folder spelling omits 'e' -> "DVRRemotAP\P2Pinfo.ini")
        var iniDirs = new[]
        {
            Path.Combine(Path.GetTempPath(), "DVRRemotAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DVRRemotAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DVRRemotAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DVRRemotAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DVRRemotAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DVRRemoteAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DVRRemoteAP"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DVRRemoteAP"),
        };

        var seenIni = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in iniDirs)
        {
            var iniPath = Path.Combine(dir, "P2Pinfo.ini");
            if (!File.Exists(iniPath) || !seenIni.Add(Path.GetFullPath(iniPath)))
                continue;

            try
            {
                var (_, eps, hasEnc) = ImportIniFile(iniPath);
                if (eps.Count > 0)
                {
                    results.Add(new DetectedExternalConfig(
                        BrandId: "HmeDvrRemoteApIni",
                        BrandDisplayName: "環名 HME — DVRRemoteAP (P2P)",
                        SourceDescription: "設定檔 (P2Pinfo.ini)",
                        SourcePathOrKey: iniPath,
                        Endpoints: eps,
                        HasEncryptedPasswords: hasEnc));
                }
            }
            catch
            {
                // Skip unreadable INI
            }
        }
    }

    private static (List<DvrEndpoint> Endpoints, bool HasEncryptedPasswords) ReadHmeDvrRemoteApRegistry()
    {
        var list = new List<DvrEndpoint>();
        bool hasUndecryptedPassword = false;

        if (RegOpenKeyExW(HkeyCurrentUser, @"Software\DVRRemoteAP", 0, KeyRead, out var hKey) != 0 || hKey == IntPtr.Zero)
            return (list, false);

        IntPtr hKeyAnsi = IntPtr.Zero;
        RegOpenKeyExA(HkeyCurrentUser, @"Software\DVRRemoteAP", 0, KeyRead, out hKeyAnsi);

        try
        {
            int count = ReadRegDword(hKey, "Count") ?? 0;
            if (count <= 0)
            {
                // Fallback: probe sequential Address0..Address63 when Count is absent
                for (int probe = 0; probe < 64; probe++)
                {
                    if (!string.IsNullOrWhiteSpace(ReadRegString(hKey, $"Address{probe}")))
                        count = probe + 1;
                    else if (probe > 0)
                        break;
                }
            }

            if (count <= 0)
                return (list, false);

            // Optional clean-room CryptoAPI decryption using the user's existing Windows "HME" key container
            var infoLen = ReadRegDword(hKey, "Len") ?? 0;
            var infoRaw = hKeyAnsi != IntPtr.Zero ? ReadRegAnsiBytes(hKeyAnsi, "Info") : null;
            using var decryptor = TryCreateHmeWindowsKeyContainerDecryptor(infoRaw, infoLen);

            int maxCount = Math.Min(count, 256);
            for (int i = 0; i < maxCount; i++)
            {
                var rawAddr = ReadRegString(hKey, $"Address{i}")?.Trim();
                if (string.IsNullOrWhiteSpace(rawAddr))
                    continue;

                var port = ReadRegDword(hKey, $"Port{i}") ?? 80;
                if (port <= 0 || port > 65535) port = 80;

                var user = ReadRegString(hKey, $"User{i}")?.Trim();
                if (string.IsNullOrWhiteSpace(user)) user = "admin";

                var remark = ReadRegString(hKey, $"Remark{i}")?.Trim();

                string password = string.Empty;
                int pwLen = ReadRegDword(hKey, $"PWLEN{i}") ?? 0;
                var pwRaw = hKeyAnsi != IntPtr.Zero ? ReadRegAnsiBytes(hKeyAnsi, $"PW{i}") : null;
                if (pwRaw is { Length: > 0 } && pwLen > 0)
                {
                    if (decryptor is not null && decryptor.TryDecrypt(pwRaw, pwLen, out var plainPw))
                        password = plainPw;
                    else
                        hasUndecryptedPassword = true;
                }

                list.Add(BuildHmeEndpoint(rawAddr, port, user, password, remark, channelCount: null));
            }
        }
        finally
        {
            if (hKeyAnsi != IntPtr.Zero) RegCloseKey(hKeyAnsi);
            RegCloseKey(hKey);
        }

        return (list, hasUndecryptedPassword);
    }

    // =========================================================================
    // 3. HME 環名 hCMS (DVRSetting.ini / DvrExport.ini)
    // =========================================================================

    private static void DetectHmeHcmsConfigs(List<DetectedExternalConfig> results)
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VirtualStore", "Program Files", "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VirtualStore", "Program Files (x86)", "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "hCMS", "DVRSetting.ini"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "hCMS", "DVRSetting.ini"),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            if (!File.Exists(path) || !seen.Add(Path.GetFullPath(path)))
                continue;

            try
            {
                var (_, eps, hasEnc) = ImportIniFile(path);
                if (eps.Count > 0)
                {
                    results.Add(new DetectedExternalConfig(
                        BrandId: "HmeHcms",
                        BrandDisplayName: "環名 HME — hCMS",
                        SourceDescription: $"設定檔 ({Path.GetFileName(path)})",
                        SourcePathOrKey: path,
                        Endpoints: eps,
                        HasEncryptedPasswords: hasEnc));
                }
            }
            catch
            {
                // Ignore unreadable INI
            }
        }
    }

    // =========================================================================
    // 4. Dahua SmartPSS / SmartPSS Lite
    // =========================================================================

    private static void DetectDahuaSmartPssConfigs(List<DetectedExternalConfig> results)
    {
        var rootDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            @"C:\Users\Public"
        };

        var xmlNames = new[] { "DeviceList.xml", "devices.xml", "device.xml" };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in rootDirs)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (!name.Contains("SmartPSS", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("SmartPss", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("Dahua", StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (var xmlName in xmlNames)
                    {
                        foreach (var sub in new[] { dir, Path.Combine(dir, "Config"), Path.Combine(dir, "config"), Path.Combine(dir, "SmartPSS") })
                        {
                            var file = Path.Combine(sub, xmlName);
                            if (!File.Exists(file) || !seen.Add(Path.GetFullPath(file)))
                                continue;

                            try
                            {
                                var (_, eps, hasEnc) = ImportXmlFile(file, preferredProtocol: DvrProtocolType.Dahua);
                                if (eps.Count > 0)
                                {
                                    results.Add(new DetectedExternalConfig(
                                        BrandId: "DahuaSmartPss",
                                        BrandDisplayName: "大華 Dahua — SmartPSS",
                                        SourceDescription: $"設定檔 ({Path.GetFileName(file)})",
                                        SourcePathOrKey: file,
                                        Endpoints: eps,
                                        HasEncryptedPasswords: hasEnc));
                                }
                            }
                            catch
                            {
                                // Skip incompatible XML
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore inaccessible dirs
            }
        }
    }

    // =========================================================================
    // 5. Hikvision iVMS-4200 / Guarding Vision
    // =========================================================================

    private static void DetectHikvisionIvmsConfigs(List<DetectedExternalConfig> results)
    {
        var searchDirs = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iVMS-4200"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iVMS-4200"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "iVMS-4200"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iVMS-4200"),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in searchDirs)
        {
            if (!Directory.Exists(dir))
                continue;

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.xml", SearchOption.TopDirectoryOnly)
                    .Concat(Directory.EnumerateFiles(dir, "*.csv", SearchOption.TopDirectoryOnly)))
                {
                    if (!seen.Add(Path.GetFullPath(file)))
                        continue;

                    try
                    {
                        var (_, eps, hasEnc) = ImportExternalFile(file);
                        if (eps.Count > 0)
                        {
                            foreach (var ep in eps)
                            {
                                if (ep.Protocol == DvrProtocolType.Onvif && ep.Port == 8000)
                                    ep.Protocol = DvrProtocolType.Hikvision;
                            }
                            results.Add(new DetectedExternalConfig(
                                BrandId: "HikvisionIvms",
                                BrandDisplayName: "海康威視 — iVMS-4200",
                                SourceDescription: $"設定檔 ({Path.GetFileName(file)})",
                                SourcePathOrKey: file,
                                Endpoints: eps,
                                HasEncryptedPasswords: hasEnc));
                        }
                    }
                    catch
                    {
                        // Skip non-device files
                    }
                }
            }
            catch
            {
                // Ignore inaccessible dirs
            }
        }
    }

    // =========================================================================
    // Multi-Format File Parsers (.xml / .ini / .csv)
    // =========================================================================

    private static (string BrandLabel, List<DvrEndpoint> Endpoints, bool HasEncryptedPasswords) ImportXmlFile(
        string filePath,
        DvrProtocolType? preferredProtocol = null)
    {
        var doc = XDocument.Load(filePath);
        if (doc.Root is null)
            return ("XML", [], false);

        // 1. iWatchDVR.xml (<Connections><Connection .../></Connections>)
        if (doc.Root.Element("Connections")?.Elements("Connection").Any() == true)
        {
            return ("iWatchDVR / iCatch", AppConfigStore.ImportFromIWatchDvrXml(filePath), false);
        }

        // 2. Dahua SmartPSS / Hikvision iVMS / Generic CMS XML (<Device>, <Camera>, <Server>, <DVR>, <Item>)
        var list = new List<DvrEndpoint>();
        bool hasEnc = false;

        var candidateElements = doc.Descendants().Where(e =>
            e.Name.LocalName.Equals("Device", StringComparison.OrdinalIgnoreCase) ||
            e.Name.LocalName.Equals("Camera", StringComparison.OrdinalIgnoreCase) ||
            e.Name.LocalName.Equals("Server", StringComparison.OrdinalIgnoreCase) ||
            e.Name.LocalName.Equals("DVR", StringComparison.OrdinalIgnoreCase) ||
            e.Name.LocalName.Equals("Connection", StringComparison.OrdinalIgnoreCase));

        foreach (var el in candidateElements)
        {
            var host = ReadXmlField(el, "ip", "host", "address", "addr", "serverip", "dvrip", "domain", "sn", "uid");
            if (string.IsNullOrWhiteSpace(host))
                continue;

            var portStr = ReadXmlField(el, "port", "tcpport", "serviceport", "httpport", "mediaport", "rtspport");
            var user = ReadXmlField(el, "user", "username", "account", "loginname") ?? "admin";
            var pass = ReadXmlField(el, "password", "pass", "pwd", "passwd") ?? string.Empty;
            var name = ReadXmlField(el, "name", "title", "alias", "remark", "devicename", "label") ?? host;
            var chStr = ReadXmlField(el, "channelcount", "channels", "channel", "chnum", "ch");
            var protoStr = ReadXmlField(el, "protocol", "type", "vendor", "brand", "manufacturer");

            // Avoid importing hashed/encrypted blobs from SmartPSS/iVMS as bogus plaintext passwords
            if (LooksLikeEncryptedBlob(pass))
            {
                pass = string.Empty;
                hasEnc = true;
            }

            var proto = preferredProtocol ?? InferProtocol(host, portStr, protoStr, filePath);
            int port = int.TryParse(portStr, out var p) && p is >= 1 and <= 65535
                ? p
                : ProtocolPresets.GetDefaultPort(proto);
            int channels = int.TryParse(chStr, out var ch) && ch is >= 1 and <= 64
                ? Math.Clamp(ch, 1, 36)
                : InferChannelCount(name);

            list.Add(new DvrEndpoint
            {
                Name = name.Trim(),
                Alias = string.Equals(name.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase) ? null : name.Trim(),
                Host = host.Trim(),
                Port = port,
                Username = user.Trim(),
                Password = pass,
                Protocol = proto,
                ChannelCount = channels
            });
        }

        var label = preferredProtocol == DvrProtocolType.Dahua
            ? "大華 SmartPSS"
            : preferredProtocol == DvrProtocolType.Hikvision
                ? "海康 iVMS-4200"
                : "XML 監控設定檔";
        return (label, list, hasEnc);
    }

    private static (string BrandLabel, List<DvrEndpoint> Endpoints, bool HasEncryptedPasswords) ImportIniFile(string filePath)
    {
        var sections = ParseIniSections(filePath);
        if (sections.Count == 0)
            return ("INI", [], false);

        var list = new List<DvrEndpoint>();
        bool hasEnc = false;

        // Format A: HME 環名 DVRRemoteAP P2Pinfo.ini -> [P2PInfo] BCount / Address0..N / Port0..N / User0..N / Remark0..N
        if (TryGetSection(sections, "P2PInfo", out var p2pSec))
        {
            int count = TryGetInt(p2pSec, "BCount") ?? TryGetInt(p2pSec, "Count") ?? 0;
            if (count <= 0)
            {
                for (int probe = 0; probe < 128; probe++)
                {
                    if (p2pSec.ContainsKey($"Address{probe}")) count = probe + 1;
                    else if (probe > 0) break;
                }
            }

            for (int i = 0; i < Math.Min(count, 256); i++)
            {
                var addr = TryGetStr(p2pSec, $"Address{i}");
                if (string.IsNullOrWhiteSpace(addr))
                    continue;

                int port = TryGetInt(p2pSec, $"Port{i}") ?? 80;
                if (port <= 0 || port > 65535) port = 80;
                var user = TryGetStr(p2pSec, $"User{i}") ?? "admin";
                var remark = TryGetStr(p2pSec, $"Remark{i}");
                var pw = TryGetStr(p2pSec, $"PW{i}") ?? TryGetStr(p2pSec, $"Password{i}") ?? string.Empty;
                if (LooksLikeEncryptedBlob(pw))
                {
                    pw = string.Empty;
                    hasEnc = true;
                }

                list.Add(BuildHmeEndpoint(addr, port, user, pw, remark, channelCount: null));
            }

            if (list.Count > 0)
                return ("環名 HME — DVRRemoteAP (P2Pinfo.ini)", list, hasEnc);
        }

        // Format B: HME 環名 hCMS (DVRSetting.ini / DvrExport.ini) & generic section-per-device INIs ([DVR0], [Device1], [Site1]...)
        bool looksLikeHcms =
            Path.GetFileName(filePath).Contains("DVRSetting", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(filePath).Contains("DvrExport", StringComparison.OrdinalIgnoreCase) ||
            sections.Keys.Any(k => Regex.IsMatch(k, @"^DVR\d+$", RegexOptions.IgnoreCase));

        foreach (var (secName, kv) in sections)
        {
            // Skip metadata-only sections
            if (secName.Equals("Account", StringComparison.OrdinalIgnoreCase) ||
                secName.Equals("LANGUAGE", StringComparison.OrdinalIgnoreCase) ||
                secName.Equals("General", StringComparison.OrdinalIgnoreCase) ||
                secName.Equals("System", StringComparison.OrdinalIgnoreCase))
                continue;

            var host = TryGetStr(kv, "IP", "Host", "Address", "Addr", "DVRIP", "ServerIP", "URL", "UID", "P2P");
            if (string.IsNullOrWhiteSpace(host))
                continue;

            var portVal = TryGetInt(kv, "Port", "WebPort", "HttpPort", "ServicePort", "TcpPort");
            var rtspPortVal = TryGetInt(kv, "RtspPort", "MediaPort");
            var user = TryGetStr(kv, "Username", "User", "Account", "Login") ?? "admin";
            var pass = TryGetStr(kv, "Password", "Pass", "Pwd", "PW") ?? string.Empty;
            var name = TryGetStr(kv, "Name", "Alias", "Remark", "Description", "DVRName", "DeviceName") ?? secName;
            var chVal = TryGetInt(kv, "Channel", "Channels", "ChannelCount", "ChNum");

            if (LooksLikeEncryptedBlob(pass))
            {
                pass = string.Empty;
                hasEnc = true;
            }

            if (looksLikeHcms)
            {
                var ep = BuildHmeEndpoint(host, portVal ?? 80, user, pass, name, chVal);
                if (rtspPortVal is >= 1 and <= 65535)
                    ep.RtspPort = rtspPortVal;
                list.Add(ep);
            }
            else
            {
                var proto = InferProtocol(host, portVal?.ToString(), TryGetStr(kv, "Protocol", "Type", "Brand"), filePath);
                var ep = new DvrEndpoint
                {
                    Name = name.Trim(),
                    Alias = string.Equals(name.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase) ? null : name.Trim(),
                    Host = host.Trim(),
                    Port = portVal is >= 1 and <= 65535 ? portVal.Value : ProtocolPresets.GetDefaultPort(proto),
                    RtspPort = rtspPortVal is >= 1 and <= 65535 ? rtspPortVal : null,
                    Username = user.Trim(),
                    Password = pass,
                    Protocol = proto,
                    ChannelCount = chVal is >= 1 and <= 64 ? Math.Clamp(chVal.Value, 1, 36) : InferChannelCount(name)
                };
                list.Add(ep);
            }
        }

        return (looksLikeHcms ? "環名 HME — hCMS (INI)" : "INI 監控設定檔", list, hasEnc);
    }

    private static (string BrandLabel, List<DvrEndpoint> Endpoints, bool HasEncryptedPasswords) ImportCsvFile(string filePath)
    {
        var lines = ReadAllLinesAutoEncoding(filePath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        if (lines.Count == 0)
            return ("CSV", [], false);

        var rows = lines.Select(ParseCsvLine).Where(r => r.Count >= 2).ToList();
        if (rows.Count == 0)
            return ("CSV", [], false);

        var list = new List<DvrEndpoint>();
        bool hasEnc = false;

        // Check whether row 0 is a header row (supports English + Traditional/Simplified Chinese headers)
        var first = rows[0];
        int colHost = FindHeaderCol(first, "ip", "host", "address", "addr", "ip address", "ip/domain", "domain", "server", "uid", "主機", "位址", "網址", "設備ip", "ip位址", "ip地址");
        int colPort = FindHeaderCol(first, "port", "tcp port", "service port", "http port", "埠", "連接埠", "端口", "埠號");
        int colRtspPort = FindHeaderCol(first, "rtsp", "rtsp port", "rtsp埠", "串流埠");
        int colUser = FindHeaderCol(first, "user", "username", "user name", "account", "帳號", "用戶名", "使用者");
        int colPass = FindHeaderCol(first, "password", "pass", "pwd", "密碼");
        int colName = FindHeaderCol(first, "name", "device name", "alias", "remark", "note", "label", "名稱", "別名", "備註", "設備名稱", "站點");
        int colProto = FindHeaderCol(first, "protocol", "type", "brand", "vendor", "協定", "類型", "品牌");
        int colCh = FindHeaderCol(first, "channel", "channels", "channel count", "ch", "通道", "通道數", "路數");

        bool hasHeader = colHost >= 0 || colPort >= 0 || colUser >= 0 || colName >= 0;
        int startRow = hasHeader ? 1 : 0;

        for (int r = startRow; r < rows.Count; r++)
        {
            var cols = rows[r];
            string host;
            string? portStr = null;
            string? rtspStr = null;
            string? user = null;
            string? pass = null;
            string? name = null;
            string? protoStr = null;
            string? chStr = null;

            if (hasHeader && colHost >= 0)
            {
                host = GetCol(cols, colHost);
                portStr = GetCol(cols, colPort);
                rtspStr = GetCol(cols, colRtspPort);
                user = GetCol(cols, colUser);
                pass = GetCol(cols, colPass);
                name = GetCol(cols, colName);
                protoStr = GetCol(cols, colProto);
                chStr = GetCol(cols, colCh);
            }
            else
            {
                // Headerless CSV (e.g. HME DVRRemoteAP export: Address,Port,User,Password,Remark OR Remark,Address,Port,User,Password)
                int guessedHostIdx = GuessHostColumnIndex(cols);
                if (guessedHostIdx < 0)
                    continue;

                host = cols[guessedHostIdx].Trim();
                if (guessedHostIdx == 0)
                {
                    // Address, Port, User, [Password], [Remark]
                    portStr = GetCol(cols, 1);
                    user = GetCol(cols, 2);
                    if (cols.Count >= 5)
                    {
                        pass = GetCol(cols, 3);
                        name = GetCol(cols, 4);
                    }
                    else if (cols.Count == 4)
                    {
                        name = GetCol(cols, 3);
                    }
                }
                else
                {
                    // Name/Remark, Address, Port, User, [Password]
                    name = GetCol(cols, 0);
                    portStr = GetCol(cols, guessedHostIdx + 1);
                    user = GetCol(cols, guessedHostIdx + 2);
                    pass = GetCol(cols, guessedHostIdx + 3);
                }
            }

            host = host.Trim();
            if (string.IsNullOrWhiteSpace(host))
                continue;

            if (LooksLikeEncryptedBlob(pass ?? string.Empty))
            {
                pass = string.Empty;
                hasEnc = true;
            }

            var proto = InferProtocol(host, portStr, protoStr, filePath);
            int port = int.TryParse(portStr, out var p) && p is >= 1 and <= 65535
                ? p
                : ProtocolPresets.GetDefaultPort(proto);
            int? rtspPort = int.TryParse(rtspStr, out var rp) && rp is >= 1 and <= 65535 ? rp : null;
            int channels = int.TryParse(chStr, out var ch) && ch is >= 1 and <= 64
                ? Math.Clamp(ch, 1, 36)
                : InferChannelCount(name);

            var cleanName = string.IsNullOrWhiteSpace(name) ? host : name.Trim();
            list.Add(new DvrEndpoint
            {
                Name = cleanName,
                Alias = string.Equals(cleanName, host, StringComparison.OrdinalIgnoreCase) ? null : cleanName,
                Host = host,
                Port = port,
                RtspPort = rtspPort,
                Username = string.IsNullOrWhiteSpace(user) ? "admin" : user.Trim(),
                Password = pass ?? string.Empty,
                Protocol = proto,
                ChannelCount = channels
            });
        }

        var label = Path.GetFileName(filePath).Contains("DVRRemote", StringComparison.OrdinalIgnoreCase)
            ? "環名 HME — DVRRemoteAP (CSV)"
            : Path.GetFileName(filePath).Contains("iVMS", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(filePath).Contains("SADP", StringComparison.OrdinalIgnoreCase)
                ? "海康威視 (CSV)"
                : "CSV 站點清單";
        return (label, list, hasEnc);
    }

    // =========================================================================
    // Endpoint Builders & Protocol Inference Helpers
    // =========================================================================

    private static DvrEndpoint BuildHmeEndpoint(
        string rawAddress,
        int port,
        string user,
        string password,
        string? remark,
        int? channelCount)
    {
        var addr = rawAddress.Trim();
        var proto = DvrProtocolType.Onvif;

        if (addr.StartsWith("P2P:", StringComparison.OrdinalIgnoreCase))
        {
            addr = addr[4..].Trim();
            proto = DvrProtocolType.TutkP2p;
        }
        else if (addr.StartsWith("Onvif:", StringComparison.OrdinalIgnoreCase))
        {
            addr = addr[6..].Trim();
            proto = DvrProtocolType.Onvif;
        }
        else if (addr.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
        {
            proto = DvrProtocolType.Rtsp;
            if (Uri.TryCreate(addr, UriKind.Absolute, out var rtspUri))
            {
                addr = rtspUri.Host;
                if (rtspUri.Port > 0) port = rtspUri.Port;
            }
        }
        else if (IsLikelyTutkUid(addr))
        {
            proto = DvrProtocolType.TutkP2p;
        }

        // Strip trailing :port if embedded in address
        if (proto != DvrProtocolType.TutkP2p && addr.Contains(':') && !addr.Contains("://"))
        {
            var idx = addr.LastIndexOf(':');
            if (idx > 0 && int.TryParse(addr[(idx + 1)..], out var embeddedPort) && embeddedPort is >= 1 and <= 65535)
            {
                port = embeddedPort;
                addr = addr[..idx];
            }
        }

        var displayName = string.IsNullOrWhiteSpace(remark) ? addr : remark.Trim();
        int ch = channelCount is >= 1 and <= 64
            ? Math.Clamp(channelCount.Value, 1, 36)
            : InferChannelCount(displayName);

        return new DvrEndpoint
        {
            Name = displayName,
            Alias = string.Equals(displayName, addr, StringComparison.OrdinalIgnoreCase) ? null : displayName,
            Host = addr,
            Port = port is >= 1 and <= 65535 ? port : ProtocolPresets.GetDefaultPort(proto),
            Username = string.IsNullOrWhiteSpace(user) ? "admin" : user.Trim(),
            Password = password,
            Protocol = proto,
            ChannelCount = ch
        };
    }

    private static DvrProtocolType InferProtocol(string host, string? portStr, string? protoHint, string filePath)
    {
        if (IsLikelyTutkUid(host))
            return DvrProtocolType.TutkP2p;

        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return DvrProtocolType.HlsHttp;

        if (host.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
            return DvrProtocolType.Rtsp;

        var explicitHint = (protoHint ?? string.Empty).ToUpperInvariant();
        if (TryMatchProtocolHint(explicitHint, out var matchedExplicit))
            return matchedExplicit;

        if (int.TryParse(portStr, out var port))
        {
            if (port == 8000) return DvrProtocolType.Hikvision;
            if (port == 37777) return DvrProtocolType.Dahua;
            if (port == 34567) return DvrProtocolType.XMeye;
            if (port == 554) return DvrProtocolType.Rtsp;
        }

        var fileHint = Path.GetFileName(filePath).ToUpperInvariant();
        if (TryMatchProtocolHint(fileHint, out var matchedFromFile))
            return matchedFromFile;

        return DvrProtocolType.Onvif;
    }

    private static bool TryMatchProtocolHint(string hint, out DvrProtocolType protocol)
    {
        if (hint.Contains("HIK") || hint.Contains("IVMS") || hint.Contains("SADP") || hint.Contains("海康"))
        { protocol = DvrProtocolType.Hikvision; return true; }
        if (hint.Contains("DAHUA") || hint.Contains("SMARTPSS") || hint.Contains("IMOU") || hint.Contains("大華"))
        { protocol = DvrProtocolType.Dahua; return true; }
        if (hint.Contains("XMEYE") || hint.Contains("ICSEE") || hint.Contains("雄邁"))
        { protocol = DvrProtocolType.XMeye; return true; }
        if (hint.Contains("UNIVIEW") || hint.Contains("UNV") || hint.Contains("宇視"))
        { protocol = DvrProtocolType.Uniview; return true; }
        if (hint.Contains("ICATCH") || hint.Contains("IWATCH"))
        { protocol = DvrProtocolType.ICatchHttp; return true; }
        if (hint.Contains("TUTK") || hint.Contains("KALAY") || hint.Contains("P2P"))
        { protocol = DvrProtocolType.TutkP2p; return true; }
        if (hint.Contains("RTSP"))
        { protocol = DvrProtocolType.Rtsp; return true; }
        if (hint.Contains("ONVIF") || hint.Contains("HME") || hint.Contains("DVRREMOTE") || hint.Contains("HCMS"))
        { protocol = DvrProtocolType.Onvif; return true; }

        protocol = DvrProtocolType.Onvif;
        return false;
    }

    private static bool IsLikelyTutkUid(string value)
    {
        var s = value.Trim();
        if (s.Length != 20)
            return false;
        foreach (char c in s)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }
        return true;
    }

    private static int InferChannelCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 16;
        var upper = text.ToUpperInvariant();
        if (upper.Contains("32CH")) return 32;
        if (upper.Contains("16CH")) return 16;
        if (upper.Contains("8CH")) return 8;
        if (upper.Contains("4CH")) return 4;
        return 16;
    }

    private static bool LooksLikeEncryptedBlob(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        // Control chars (e.g. escaped binary CryptoAPI blobs) or long hex/base64 hashes
        if (value.Any(c => c < 0x20 && c != '\t')) return true;
        if (value.Length >= 32 && value.All(c => Uri.IsHexDigit(c))) return true;
        return false;
    }

    // =========================================================================
    // Low-Level XML / INI / CSV Parsing Helpers
    // =========================================================================

    private static string? ReadXmlField(XElement el, params string[] names)
    {
        foreach (var n in names)
        {
            var attr = el.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (attr is not null && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value.Trim();

            var child = el.Elements().FirstOrDefault(c => c.Name.LocalName.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (child is not null && !string.IsNullOrWhiteSpace(child.Value))
                return child.Value.Trim();
        }
        return null;
    }

    private static Dictionary<string, Dictionary<string, string>> ParseIniSections(string filePath)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        result[string.Empty] = current;

        foreach (var rawLine in ReadAllLinesAutoEncoding(filePath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                var secName = line[1..^1].Trim();
                if (!result.TryGetValue(secName, out current!))
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    result[secName] = current;
                }
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq > 0)
            {
                var k = line[..eq].Trim();
                var v = line[(eq + 1)..].Trim();
                if (!string.IsNullOrEmpty(k))
                    current[k] = v;
            }
        }

        return result;
    }

    private static bool TryGetSection(
        Dictionary<string, Dictionary<string, string>> sections,
        string name,
        out Dictionary<string, string> section) =>
        sections.TryGetValue(name, out section!);

    private static string? TryGetStr(Dictionary<string, string> kv, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (kv.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }
        return null;
    }

    private static int? TryGetInt(Dictionary<string, string> kv, params string[] keys)
    {
        var s = TryGetStr(kv, keys);
        return int.TryParse(s, out var v) ? v : null;
    }

    private static string[] ReadAllLinesAutoEncoding(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);

        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8Strict.GetString(bytes).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        }
        catch
        {
            return Encoding.Default.GetString(bytes).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        }
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    fields.Add(sb.ToString().Trim());
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }
        }

        fields.Add(sb.ToString().Trim());
        return fields;
    }

    private static int FindHeaderCol(List<string> headers, params string[] keywords)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            var h = headers[i].Trim().Trim('\uFEFF').ToLowerInvariant();
            foreach (var kw in keywords)
            {
                if (h == kw || h.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static string GetCol(List<string> cols, int index) =>
        index >= 0 && index < cols.Count ? cols[index].Trim() : string.Empty;

    private static int GuessHostColumnIndex(List<string> cols)
    {
        for (int i = 0; i < Math.Min(cols.Count, 4); i++)
        {
            var v = cols[i].Trim();
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (IpOrHostRegex().IsMatch(v) || IsLikelyTutkUid(v) || v.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    [GeneratedRegex(@"^(\d{1,3}\.){3}\d{1,3}(:\d+)?$|^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+(:\d+)?$")]
    private static partial Regex IpOrHostRegex();

    // =========================================================================
    // Clean-Room Windows Registry + Optional User Key-Container CryptoAPI Helpers
    // =========================================================================

    private static string? ReadRegString(IntPtr hKey, string valueName)
    {
        uint type = 0;
        uint size = 0;
        if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, null, ref size) != 0 || size == 0)
            return null;
        if (type != RegSz && type != RegExpandSz)
            return null;

        var buf = new byte[size];
        if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buf, ref size) != 0)
            return null;

        return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
    }

    private static byte[]? ReadRegAnsiBytes(IntPtr hKey, string valueName)
    {
        uint type = 0;
        uint size = 0;
        if (RegQueryValueExA(hKey, valueName, IntPtr.Zero, out type, null, ref size) != 0 || size == 0)
            return null;
        var buf = new byte[size];
        if (RegQueryValueExA(hKey, valueName, IntPtr.Zero, out type, buf, ref size) != 0)
            return null;
        return buf;
    }

    private static int? ReadRegDword(IntPtr hKey, string valueName)
    {
        uint type = 0;
        uint size = 4;
        var buf = new byte[4];
        if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buf, ref size) != 0)
            return null;
        if (type == RegDword && size >= 4)
            return BitConverter.ToInt32(buf, 0);
        if (type == RegSz)
        {
            var str = ReadRegString(hKey, valueName);
            return int.TryParse(str, out var parsed) ? parsed : null;
        }
        return null;
    }

    private sealed class HmeContainerDecryptor(IntPtr hProv, IntPtr hSessionKey) : IDisposable
    {
        public bool TryDecrypt(byte[] escapedAnsi, int expectedEscapedLen, out string plaintext)
        {
            plaintext = string.Empty;
            var raw = UnescapeHmeBytes(escapedAnsi, expectedEscapedLen);
            if (raw.Length == 0)
                return false;

            uint len = (uint)raw.Length;
            if (!CryptDecrypt(hSessionKey, IntPtr.Zero, true, 0, raw, ref len) || len == 0)
                return false;

            var text = Encoding.UTF8.GetString(raw, 0, (int)len).TrimEnd('\0');
            if (string.IsNullOrEmpty(text) || text.Any(c => c < 0x20 || c > 0x7E))
                return false;

            plaintext = text;
            return true;
        }

        public void Dispose()
        {
            if (hSessionKey != IntPtr.Zero) CryptDestroyKey(hSessionKey);
            if (hProv != IntPtr.Zero) CryptReleaseContext(hProv, 0);
        }
    }

    private static HmeContainerDecryptor? TryCreateHmeWindowsKeyContainerDecryptor(byte[]? escapedInfo, int expectedInfoLen)
    {
        if (escapedInfo is null || escapedInfo.Length == 0 || expectedInfoLen <= 0)
            return null;

        var infoBytes = UnescapeHmeBytes(escapedInfo, expectedInfoLen);
        if (infoBytes.Length < 12)
            return null;

        IntPtr hProv = IntPtr.Zero;
        IntPtr hKey = IntPtr.Zero;
        try
        {
            if (!CryptAcquireContextW(out hProv, "HME", "Microsoft Base Cryptographic Provider v1.0", 1, 0))
                return null;

            if (!CryptImportKey(hProv, infoBytes, (uint)infoBytes.Length, IntPtr.Zero, 0, out hKey))
            {
                CryptReleaseContext(hProv, 0);
                return null;
            }

            return new HmeContainerDecryptor(hProv, hKey);
        }
        catch
        {
            if (hKey != IntPtr.Zero) CryptDestroyKey(hKey);
            if (hProv != IntPtr.Zero) CryptReleaseContext(hProv, 0);
            return null;
        }
    }

    private static byte[] UnescapeHmeBytes(byte[] bytes, int expectedLen)
    {
        int len = Math.Min(bytes.Length, expectedLen > 0 ? expectedLen : bytes.Length);
        var res = new List<byte>(len);
        for (int i = 0; i < len; i++)
        {
            byte b = bytes[i];
            if (b == 0x7A && i + 1 < len)
            {
                byte next = bytes[++i];
                if (next == 0x01) res.Add(0x00);
                else if (next == 0x7A) res.Add(0x7A);
                else if (next == 0x79) res.Add(0x79);
            }
            else if (b == 0x79 && i + 1 < len)
            {
                res.Add((byte)(bytes[++i] + 0x7F));
            }
            else
            {
                res.Add(b);
            }
        }
        return [.. res];
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, int samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Ansi)]
    private static extern int RegOpenKeyExA(IntPtr hKey, string lpSubKey, uint ulOptions, int samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Ansi)]
    private static extern int RegQueryValueExA(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CryptAcquireContextW(out IntPtr phProv, string szContainer, string szProvider, uint dwProvType, uint dwFlags);

    [DllImport("advapi32.dll")]
    private static extern bool CryptReleaseContext(IntPtr hProv, uint dwFlags);

    [DllImport("advapi32.dll")]
    private static extern bool CryptImportKey(IntPtr hProv, byte[] pbData, uint dwDataLen, IntPtr hPubKey, uint dwFlags, out IntPtr phKey);

    [DllImport("advapi32.dll")]
    private static extern bool CryptDestroyKey(IntPtr hKey);

    [DllImport("advapi32.dll")]
    private static extern bool CryptDecrypt(IntPtr hKey, IntPtr hHash, bool final, uint dwFlags, byte[] pbData, ref uint pdwDataLen);
}
