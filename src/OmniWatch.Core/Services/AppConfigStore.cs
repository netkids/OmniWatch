using System.Text.Json;
using System.Xml.Linq;
using OmniWatch.Core.Models;

namespace OmniWatch.Core.Services;

public sealed class AppConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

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
    /// Reads connection list from legacy iWatchDVR.xml (read-only) without modifying the source file.
    /// </summary>
    public static List<DvrEndpoint> ImportFromIWatchDvrXml(string? xmlPath = null)
    {
        var path = xmlPath ?? GetDefaultIWatchDvrXmlPath();
        if (!File.Exists(path))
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
