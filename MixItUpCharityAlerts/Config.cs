using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CharityBridge;

public sealed class BridgeConfig
{
    public string FundraiserUrl { get; set; } = "https://minindsamling.rodekors.dk/en/fundraisers/christmas-aid-twitch-fundraiser";
    public string MixItUpUrl { get; set; } = "http://localhost:8911/api/v2";
    public string AlertCommandId { get; set; } = "";
    public int SecondsBetweenAlerts { get; set; } = 8;
    public int BackupPollSeconds { get; set; } = 30;

    public const string FileName = "CharityAlerts.config.json";

    /// <summary>Reads the config next to the exe; writes a default one on first run.</summary>
    public static BridgeConfig Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, FileName);
        BridgeConfig cfg;
        if (File.Exists(path))
        {
            cfg = JsonSerializer.Deserialize(File.ReadAllText(path), BridgeConfigJson.Default.BridgeConfig)
                ?? throw new InvalidDataException($"{FileName} is empty");
        }
        else
        {
            cfg = new BridgeConfig();
            File.WriteAllText(path, JsonSerializer.Serialize(cfg, BridgeConfigJson.Default.BridgeConfig) + Environment.NewLine);
            Log.Info($"Created {FileName} next to the program — fill in alertCommandId.");
        }

        cfg.FundraiserUrl = cfg.FundraiserUrl.TrimEnd('/');
        cfg.MixItUpUrl = cfg.MixItUpUrl.TrimEnd('/');
        // /en/ only: amounts are parsed with English thousands separators.
        if (!Regex.IsMatch(cfg.FundraiserUrl, @"^https://[^/]+/en/fundraisers/[^/]+$"))
            throw new InvalidDataException($"fundraiserUrl must look like https://…/en/fundraisers/<name> (no /screen), got: {cfg.FundraiserUrl}");
        cfg.SecondsBetweenAlerts = Math.Clamp(cfg.SecondsBetweenAlerts, 0, 600);
        cfg.BackupPollSeconds = Math.Clamp(cfg.BackupPollSeconds, 10, 600);
        return cfg;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(BridgeConfig))]
internal partial class BridgeConfigJson : JsonSerializerContext;

// Mix It Up's API uses PascalCase property names — keep them as declared.
[JsonSerializable(typeof(RunCommandRequest))]
internal partial class BridgeJson : JsonSerializerContext;

public static class Log
{
    public static void Info(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");
}
