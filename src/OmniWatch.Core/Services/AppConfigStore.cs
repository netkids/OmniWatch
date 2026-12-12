using System.Text.Json;
using System.Xml.Linq;
using OmniWatch.Core.Models;

namespace OmniWatch.Core.Services;

public sealed class AppConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public sealed class SiteBackupPackage
    {
        public string Format { get; set; } = "OmniWatch.SiteBackup.v1";
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public List<DvrEndpoint> Endpoints { get; set; } = [];
        public List<LayoutPreset> Presets { get; set; } = [];

        [System.Text.Json.Serialization.JsonIgnore]
        public string? DetectedBrandLabel { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasEncryptedPasswords { get; set; }
    }

    public string ConfigDirectory { get; }
    public string ConfigFilePath { get; }

    public AppConfigStore(string? customDirectory = null)
    {
        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        ConfigDirectory = customDirectory
            ?? (!string.IsNullOrWhiteSpace(envDataDir) ? envDataDir.Trim() : null)
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "OmniWatch");
        ConfigFilePath = Path.Combine(ConfigDirectory, "config.json");
    }

    public OmniWatchConfig Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var json = File.ReadAllText(ConfigFilePath);
                var cfg = JsonSerializer.Deserialize<OmniWatchConfig>(json, JsonOptions);
                if (cfg is not null)
                {
                    NormalizeLegacyGridModes(cfg);
                    EnsureDefaultPreset(cfg);
                    return cfg;
                }
            }
        }
        catch
        {
            // Fall back to fresh config if file is corrupted.
        }

        var fresh = new OmniWatchConfig();
        EnsureDefaultPreset(fresh);
        return fresh;
    }

    public void Save(OmniWatchConfig config)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        var tempPath = ConfigFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigFilePath, overwrite: true);
    }

    public static string GetDefaultIWatchDvrXmlPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "{EC351E9C-0CD1-4459-9DA1-82BA5DC21729}",
            "preference",
            "iWatchDVR.xml");

    /// <summary>
    /// Searches the standard iWatchDVR AppData GUID path first, then falls back to scanning any
    /// OEM-branded sibling directory under %APPDATA%\*\preference\iWatchDVR.xml.
    /// </summary>
    public static string? FindIWatchDvrXmlPath()
    {
        var primary = GetDefaultIWatchDvrXmlPath();
        if (File.Exists(primary))
            return primary;

        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!Directory.Exists(appData))
                return null;

            foreach (var dir in Directory.EnumerateDirectories(appData))
            {
                var candidate = Path.Combine(dir, "preference", "iWatchDVR.xml");
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch
        {
            // Ignore unreadable AppData subdirectories
        }

        return null;
    }

    public static void ExportSiteBackup(string filePath, OmniWatchConfig config)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var pkg = new SiteBackupPackage
        {
            ExportedAtUtc = DateTime.UtcNow,
            Endpoints = config.Endpoints,
            Presets = config.Presets
        };
        var json = JsonSerializer.Serialize(pkg, JsonOptions);
        File.WriteAllText(filePath, json);
    }

    public static SiteBackupPackage ImportFromFile(string filePath)
    {
        if (!File.Exists(filePath))
            return new SiteBackupPackage();

        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            var (brandLabel, endpoints, hasEnc) = MultiBrandConfigImporter.ImportExternalFile(filePath);
            return new SiteBackupPackage
            {
                Endpoints = endpoints,
                DetectedBrandLabel = brandLabel,
                HasEncryptedPasswords = hasEnc
            };
        }

        var json = File.ReadAllText(filePath);
        var pkg = JsonSerializer.Deserialize<SiteBackupPackage>(json, JsonOptions) ?? new SiteBackupPackage();
        foreach (var ep in pkg.Endpoints)
        {
            if (ep.LastSelectedGridMode.HasValue)
                ep.LastSelectedGridMode = GridLayoutHelper.Normalize(ep.LastSelectedGridMode.Value);
        }
        foreach (var p in pkg.Presets)
        {
            p.GridMode = GridLayoutHelper.Normalize(p.GridMode);
            if (p.LastSelectedGridMode.HasValue)
                p.LastSelectedGridMode = GridLayoutHelper.Normalize(p.LastSelectedGridMode.Value);
        }
        return pkg;
    }

    /// <summary>
    /// Reads connection list from legacy iWatchDVR.xml (read-only) without modifying the source file.
    /// </summary>
    public static List<DvrEndpoint> ImportFromIWatchDvrXml(string? xmlPath = null)
    {
        var path = xmlPath ?? FindIWatchDvrXmlPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return [];

        var doc = XDocument.Load(path);
        var list = new List<DvrEndpoint>();
        var connections = doc.Root?.Element("Connections")?.Elements("Connection");
        if (connections is null)
            return list;

        foreach (var el in connections)
        {
            var host = (string?)el.Attribute("Host") ?? (string?)el.Element("Host") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(host))
                continue;

            var portStr = (string?)el.Attribute("Port") ?? (string?)el.Element("Port");
            var port = int.TryParse(portStr, out var parsedPort) && parsedPort > 0 ? parsedPort : 80;
            var name = (string?)el.Attribute("Name") ?? (string?)el.Element("Name") ?? host;
            var user = (string?)el.Attribute("User") ?? (string?)el.Element("User") ?? "admin";
            var pass = (string?)el.Attribute("Password") ?? (string?)el.Element("Password") ?? string.Empty;
            var alias = (string?)el.Attribute("Alias") ?? (string?)el.Element("Alias");
            var mac = (string?)el.Attribute("MAC") ?? (string?)el.Element("MAC");

            var inferredChannels = InferChannelCountFromName(alias ?? name);
            list.Add(new DvrEndpoint
            {
                Name = name.Trim(),
                Host = host.Trim(),
                Port = port,
                Username = user,
                Password = pass,
                Alias = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim(),
                Mac = string.IsNullOrWhiteSpace(mac) ? null : mac.Trim(),
                Protocol = DvrProtocolType.ICatchHttp,
                ChannelCount = inferredChannels
            });
        }

        return list;
    }

    private static int InferChannelCountFromName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 16;
        var upper = text.ToUpperInvariant();
        if (upper.Contains("32CH")) return 32;
        if (upper.Contains("16CH")) return 16;
        if (upper.Contains("8CH")) return 8;
        if (upper.Contains("4CH")) return 4;
        return 16;
    }

    private static void NormalizeLegacyGridModes(OmniWatchConfig cfg)
    {
        foreach (var ep in cfg.Endpoints)
        {
            if (ep.LastSelectedGridMode.HasValue)
                ep.LastSelectedGridMode = GridLayoutHelper.Normalize(ep.LastSelectedGridMode.Value);
        }
        foreach (var p in cfg.Presets)
        {
            p.GridMode = GridLayoutHelper.Normalize(p.GridMode);
            if (p.LastSelectedGridMode.HasValue)
                p.LastSelectedGridMode = GridLayoutHelper.Normalize(p.LastSelectedGridMode.Value);
        }
    }

    private static void EnsureDefaultPreset(OmniWatchConfig cfg)
    {
        if (cfg.Presets.Count == 0)
        {
            var def = new LayoutPreset
            {
                Name = "綜合視牆 (4 格)",
                GridMode = GridLayoutMode.Quad2x2
            };
            cfg.Presets.Add(def);
            cfg.ActivePresetId = def.Id;
        }
        else if (string.IsNullOrWhiteSpace(cfg.ActivePresetId) ||
                 cfg.Presets.All(p => p.Id != cfg.ActivePresetId))
        {
            cfg.ActivePresetId = cfg.Presets[0].Id;
        }
    }
}
