// Mix It Up Developer API client (Services → Developer API; localhost only,
// which is why this bridge runs on the streaming PC). Docs:
// https://mixitup.bot/docs/reference/developer-api

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace CharityBridge;

public sealed class RunCommandRequest
{
    public string Platform { get; init; } = "Twitch";
    public string Arguments { get; init; } = "";
    public Dictionary<string, string> SpecialIdentifiers { get; init; } = [];
    public bool IgnoreRequirements { get; init; } = true;
}

public sealed class MixItUpClient(string baseUrl)
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public async Task PrintCommandsAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        for (var skip = 0; ; skip += pageSize)
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync($"{baseUrl}/commands?skip={skip}&pageSize={pageSize}", ct));
            var count = 0;
            if (doc.RootElement.TryGetProperty("Commands", out var cmds) && cmds.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cmds.EnumerateArray())
                {
                    count++;
                    var group = c.TryGetProperty("GroupName", out var g) && g.ValueKind == JsonValueKind.String ? $"  [{g.GetString()}]" : "";
                    Console.WriteLine($"{Str(c, "ID")}  {Str(c, "Type"),-12} {Str(c, "Name")}{group}");
                }
            }
            if (count < pageSize) break;
        }

        static string Str(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    /// <summary>
    /// The command sees $charityname, $charityamount (plain number, for Conditionals),
    /// $charityamounttext ("150 kr."), $charityraised, $charitygoal, $charitypercent.
    /// Arguments carry amount + name too (amount first — names contain spaces).
    /// </summary>
    public async Task RunAlertAsync(string commandId, string name, decimal amount, string amountText, Snapshot snap, CancellationToken ct)
    {
        var amountString = amount.ToString(CultureInfo.InvariantCulture);
        var body = new RunCommandRequest
        {
            Arguments = $"{amountString} {name}",
            SpecialIdentifiers = new()
            {
                ["charityname"] = name,
                ["charityamount"] = amountString,
                ["charityamounttext"] = amountText,
                ["charityraised"] = snap.RaisedText,
                ["charitygoal"] = snap.GoalText,
                ["charitypercent"] = snap.Percent.ToString(CultureInfo.InvariantCulture),
            },
        };
        using var res = await _http.PostAsJsonAsync($"{baseUrl}/commands/{Uri.EscapeDataString(commandId)}", body, BridgeJson.Default.RunCommandRequest, ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"Mix It Up answered {(int)res.StatusCode}: {(await res.Content.ReadAsStringAsync(ct)).Trim()}");
    }
}
