using System.Text.Json;
using OmniWatch.Agent;

var config = LoadConfig(args);
if (string.IsNullOrWhiteSpace(config.SignalUrl) ||
    string.IsNullOrWhiteSpace(config.SiteCode) ||
    string.IsNullOrWhiteSpace(config.SiteSecret))
{
    Console.WriteLine("OmniWatch.Agent — 跨平台監控案場 P2P 穿透代理 (Windows / Linux / ARM64 / Docker)");
    Console.WriteLine();
    Console.WriteLine("用法 1（設定檔，預設讀取同目錄 agent.json）：");
    Console.WriteLine("  OmniWatch.Agent --config agent.json");
    Console.WriteLine();
    Console.WriteLine("用法 2（命令列參數或環境變數）：");
    Console.WriteLine("  OmniWatch.Agent --url wss://omniwatch-relay.xxx.workers.dev --site FARM-01 --secret <高強度密鑰>");
    Console.WriteLine("  環境變數：OMNIWATCH_RELAY_URL / OMNIWATCH_SITE_CODE / OMNIWATCH_SITE_SECRET / OMNIWATCH_ALLOWED_TARGETS");
    return 1;
}

Console.WriteLine("============================================================");
Console.WriteLine($" OmniWatch.Agent 啟動 — 案場碼: {config.SiteCode.Trim().ToUpperInvariant()}");
Console.WriteLine($" 信令伺服器: {config.SignalUrl}");
Console.WriteLine($" 白名單策略: {(config.AllowedTargets.Count > 0 ? string.Join(", ", config.AllowedTargets) : (config.AllowPrivateLan ? "允許本機區網私有 IP (RFC 1918)" : "已鎖定"))}");
Console.WriteLine($" 備援中繼  : {(config.AllowRelayFallback ? "允許（嚴格 NAT 時自動降級 E2EE DO 中繼）" : "已禁止（僅允許 P2P 點對點直連，0 DO 流量）")}");
Console.WriteLine("============================================================");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("正在停止 OmniWatch.Agent...");
    cts.Cancel();
};

await using var runner = new OmniTunnelAgentRunner(config);
await runner.RunAsync(cts.Token);
return 0;

static AgentConfig LoadConfig(string[] args)
{
    string configPath = Path.Combine(AppContext.BaseDirectory, "agent.json");
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (args[i] is "--config" or "-c")
            configPath = args[i + 1];
    }

    AgentConfig cfg = new();
    if (File.Exists(configPath))
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<AgentConfig>(
                File.ReadAllText(configPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (loaded is not null) cfg = loaded;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠ 無法解析設定檔 {configPath}：{ex.Message}");
        }
    }

    ApplyEnv("OMNIWATCH_RELAY_URL", v => cfg.SignalUrl = v);
    ApplyEnv("OMNIWATCH_SITE_CODE", v => cfg.SiteCode = v);
    ApplyEnv("OMNIWATCH_SITE_SECRET", v => cfg.SiteSecret = v);
    ApplyEnv("OMNIWATCH_ALLOWED_TARGETS", v =>
    {
        cfg.AllowedTargets = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    });
    ApplyEnv("OMNIWATCH_ALLOW_RELAY", v =>
    {
        if (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1")
            cfg.AllowRelayFallback = true;
    });
    ApplyEnv("OMNIWATCH_DIRECT_ONLY", v =>
    {
        if (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1")
            cfg.AllowRelayFallback = false;
    });

    for (int i = 0; i < args.Length; i++)
    {
        if (i + 1 < args.Length)
        {
            switch (args[i])
            {
                case "--url": cfg.SignalUrl = args[++i]; break;
                case "--site": cfg.SiteCode = args[++i]; break;
                case "--secret": cfg.SiteSecret = args[++i]; break;
                case "--allow":
                    cfg.AllowedTargets = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    break;
            }
        }
        else if (args[i] == "--no-lan")
        {
            cfg.AllowPrivateLan = false;
        }
        else if (args[i] == "--direct-only")
        {
            cfg.AllowRelayFallback = false;
        }
        else if (args[i] == "--allow-relay")
        {
            cfg.AllowRelayFallback = true;
        }
    }

    return cfg;
}

static void ApplyEnv(string name, Action<string> setter)
{
    var v = Environment.GetEnvironmentVariable(name);
    if (!string.IsNullOrWhiteSpace(v)) setter(v.Trim());
}
