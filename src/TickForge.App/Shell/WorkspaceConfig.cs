using System.Text.Json;
using TickForge.Core.Domain;

namespace TickForge.App.Shell;

public sealed class WorkspaceConfig
{
    private static readonly JsonSerializerOptions JsonReadOpts = new() { MaxDepth = 16 };
    private static readonly JsonSerializerOptions JsonWriteOpts = new() { WriteIndented = true, MaxDepth = 16 };

    public string Mode { get; set; } = "binance";
    public string Ticker { get; set; } = "ETHUSDT";
    public string[] Symbols { get; set; } = ["BTCUSDT", "ETHUSDT", "SOLUSDT"];
    public int TimeframeMinutes { get; set; } = 1;
    public LinkGroup LinkGroup { get; set; } = LinkGroup.Blue;
    public ChartStyle ChartStyle { get; set; } = ChartStyle.Candles;
    public bool ShowFootprint { get; set; }
    public bool ShowEma { get; set; } = true;
    public bool ShowVwap { get; set; } = true;
    public bool ShowCvd { get; set; } = true;
    public double OrderQuantity { get; set; } = 0.10;
    public long OrderLots { get; set; } = 10;
    public long SlTicks { get; set; }
    public long TpTicks { get; set; }
    public int DomTickGrouping { get; set; } = 1;
    public bool DomAutoCenter { get; set; } = true;
    public double MinTapeFilterSize { get; set; }
    public long MaxPositionLots { get; set; } = 100_000;
    public double MaxDailyLoss { get; set; } = 5000.0;
    public double WindowWidth { get; set; } = 1520;
    public double WindowHeight { get; set; } = 920;

    private static string GetConfigPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string dir = !string.IsNullOrEmpty(appData)
            ? Path.Combine(appData, "TickForge")
            : AppContext.BaseDirectory;
        return Path.Combine(dir, "workspace.json");
    }

    public static WorkspaceConfig Load(Action<string>? logger = null)
    {
        try
        {
            string path = GetConfigPath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<WorkspaceConfig>(json, JsonReadOpts) ?? new WorkspaceConfig();
                // Migrate legacy "simulator" default removed in cleanup
                cfg.Mode = cfg.Mode?.ToLowerInvariant() switch
                {
                    "bybit" => "bybit",
                    _ => "binance"
                };
                if (cfg.ShowFootprint && cfg.ChartStyle == ChartStyle.Candles)
                    cfg.ChartStyle = ChartStyle.Footprint;
                if (cfg.Symbols is null || cfg.Symbols.Length == 0)
                    cfg.Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT"];
                cfg.OrderQuantity = Math.Clamp(cfg.OrderQuantity > 0 ? cfg.OrderQuantity : 0.10, 0.0001, 100_000.0);
                cfg.MaxPositionLots = Math.Clamp(cfg.MaxPositionLots, 1L, 10_000_000L);
                cfg.MaxDailyLoss = Math.Clamp(cfg.MaxDailyLoss, 1.0, 10_000_000.0);
                cfg.DomTickGrouping = cfg.DomTickGrouping is 1 or 5 or 10 or 50 or 100 ? cfg.DomTickGrouping : 1;
                return cfg;
            }
        }
        catch (Exception ex)
        {
            logger?.Invoke($"WorkspaceConfig load warning: {ex.Message}");
        }
        return new WorkspaceConfig();
    }

    public void Save(Action<string>? logger = null)
    {
        try
        {
            string path = GetConfigPath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(this, JsonWriteOpts);
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            logger?.Invoke($"WorkspaceConfig save warning: {ex.Message}");
        }
    }
}
