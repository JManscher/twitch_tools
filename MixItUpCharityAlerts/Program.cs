// Charity alerts bridge: runs on the streaming PC next to Mix It Up and fires a
// Mix It Up command the moment a Dansk Røde Kors fundraiser gets a donation.
//
// Push, not poll: the fundraiser's /screen page gets live updates over an
// ActionCable websocket (a Turbo stream). We subscribe to the same stream and
// treat any message on it as "something changed" → re-read the page →
// run the Mix It Up command once per new donation. The push payload itself is
// never parsed: the page is the source of truth, so a payload format change
// can't break alerts. A slow backup poll covers a silently dead socket.
//
// Flags: --list-commands, --test [amount], --dry-run. See README.md.

using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CharityBridge;

const int AlertRetrySeconds = 120;            // give up on one alert if Mix It Up stays unreachable this long
var staleSocket = TimeSpan.FromSeconds(15);   // ActionCable pings every ~3 s; this much silence = dead socket

// Donor names are often Danish (æøå); the console's default code page would mangle them.
Console.OutputEncoding = Encoding.UTF8;
var flags = new HashSet<string>(args, StringComparer.OrdinalIgnoreCase);
var dryRun = flags.Contains("--dry-run");
using var quit = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Cancel(); };
var ct = quit.Token;

try
{
    var cfg = BridgeConfig.Load();
    var miu = new MixItUpClient(cfg.MixItUpUrl);
    var fundraiser = new FundraiserClient(cfg.FundraiserUrl);

    if (flags.Contains("--list-commands"))
    {
        await miu.PrintCommandsAsync(ct);
        return Done(0);
    }
    if (string.IsNullOrWhiteSpace(cfg.AlertCommandId) && !dryRun)
        throw new InvalidDataException($"Set \"alertCommandId\" in {BridgeConfig.FileName} (run \"List Mix It Up commands\" to see the ids).");
    if (flags.Contains("--test"))
    {
        // Optional amount right after the flag ("--test 150"), so tiered alerts
        // (bigger confetti for bigger donations) can be tried without donating.
        var at = Array.FindIndex(args, a => a.Equals("--test", StringComparison.OrdinalIgnoreCase));
        var amount = ParseTestAmount(at + 1 < args.Length ? args[at + 1] : null);
        var amountText = FormatKroner(amount);
        var snap = await fundraiser.ReadAsync(ct);
        Log.Info($"Sending a test alert to Mix It Up (Test Donor, {amountText})…");
        await miu.RunAlertAsync(cfg.AlertCommandId, "Test Donor", amount, amountText, snap, ct);
        Log.Info("Sent.");
        return Done(0);
    }

    await RunAsync(cfg, miu, fundraiser);
    return Done(0);
}
catch (OperationCanceledException) when (ct.IsCancellationRequested)
{
    return 0;
}
catch (Exception ex)
{
    Log.Info(ex.Message);
    return Done(1);
}

// Test amount as typed at the launcher's prompt, English or Danish style: "150",
// "150 kr.", "1,250", "1.250", "12,50", "1.250,50". Empty → 50. The last "." or
// "," followed by 1–2 digits is the decimal mark; every other one separates
// thousands.
static decimal ParseTestAmount(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("--")) return 50;
    var s = raw.Trim().Replace(" ", "");
    if (s.EndsWith("kr.", StringComparison.OrdinalIgnoreCase)) s = s[..^3];
    else if (s.EndsWith("kr", StringComparison.OrdinalIgnoreCase)) s = s[..^2];
    var last = s.LastIndexOfAny([',', '.']);
    var hasDecimals = last >= 0 && s.Length - last - 1 is 1 or 2;
    var whole = (hasDecimals ? s[..last] : s).Replace(",", "").Replace(".", "");
    s = hasDecimals ? $"{whole}.{s[(last + 1)..]}" : whole;
    if (decimal.TryParse(s, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 && n <= 1_000_000)
        return n;
    throw new InvalidDataException($"The test amount must be a number of kroner, like 50 or 150 (got \"{raw}\").");
}

// Same style the fundraiser page uses: "1,250 kr.", "12.50 kr.".
static string FormatKroner(decimal amount) =>
    amount.ToString(amount == decimal.Truncate(amount) ? "#,0" : "#,0.00", System.Globalization.CultureInfo.InvariantCulture) + " kr.";

// Keep a double-clicked window open long enough to read the result.
static int Done(int code)
{
    if (!Console.IsInputRedirected)
    {
        Console.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }
    return code;
}

async Task RunAsync(BridgeConfig cfg, MixItUpClient miu, FundraiserClient fundraiser)
{
    var queue = Channel.CreateUnbounded<(Donation D, Snapshot Snap)>();
    long lastQueuedId = 0;
    Snapshot? current = null;

    // One page read at a time; a push that lands mid-read schedules one more.
    var gate = new SemaphoreSlim(1, 1);
    var again = 0;
    async Task Refresh(string reason)
    {
        Interlocked.Exchange(ref again, 1);
        if (!await gate.WaitAsync(0)) return;
        try
        {
            while (Interlocked.Exchange(ref again, 0) == 1)
            {
                try
                {
                    var snap = await fundraiser.ReadAsync(ct);
                    foreach (var d in snap.Donations.Where(d => !d.Baseline && d.Id > lastQueuedId).OrderBy(d => d.Id))
                    {
                        lastQueuedId = d.Id;
                        queue.Writer.TryWrite((d, snap));
                        Log.Info($"New donation ({reason}): {d.AmountText} from {d.Name} — total {snap.RaisedText} / {snap.GoalText}");
                    }
                    if (current is null)
                        Log.Info($"Watching \"{snap.Title}\": {snap.RaisedText} raised of {snap.GoalText} — existing donations won't alert.");
                    current = snap;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Info($"Could not read the fundraiser page: {ex.Message}");
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    async Task AlertWorker()
    {
        await foreach (var (d, snap) in queue.Reader.ReadAllAsync(ct))
        {
            if (dryRun)
            {
                Log.Info($"[dry run] would alert: {d.AmountText} from {d.Name}");
            }
            else
            {
                var giveUpAt = DateTime.UtcNow.AddSeconds(AlertRetrySeconds);
                while (true)
                {
                    try
                    {
                        await miu.RunAlertAsync(cfg.AlertCommandId, d.Name, d.Amount, d.AmountText, snap, ct);
                        Log.Info($"Alert sent to Mix It Up: {d.AmountText} from {d.Name}");
                        break;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        if (DateTime.UtcNow > giveUpAt) { Log.Info($"Gave up on alert for {d.Name}: {ex.Message}"); break; }
                        Log.Info($"Mix It Up not answering ({ex.Message}) — retrying in 5 s");
                        await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    }
                }
            }
            // Pace back-to-back alerts so sounds/confetti don't pile on each other.
            await Task.Delay(TimeSpan.FromSeconds(cfg.SecondsBetweenAlerts), ct);
        }
    }

    async Task SocketLoop(string streamName)
    {
        var origin = new Uri(cfg.FundraiserUrl).GetLeftPart(UriPartial.Authority);
        var wsUri = new Uri(origin.Replace("https://", "wss://") + "/ws");
        var subscribe = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["command"] = "subscribe",
            ["identifier"] = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["channel"] = "Turbo::StreamsChannel",
                ["signed_stream_name"] = streamName,
            }, BridgeSocketJson.Default.DictionaryStringString),
        }, BridgeSocketJson.Default.DictionaryStringString);
        var backoff = TimeSpan.FromSeconds(2);

        while (!ct.IsCancellationRequested)
        {
            using (var ws = new ClientWebSocket())
            {
                // ActionCable rejects connections whose Origin isn't the site's own —
                // we're reading the same public stream the site's /screen page reads.
                ws.Options.SetRequestHeader("Origin", origin);
                try
                {
                    await ws.ConnectAsync(wsUri, ct);
                    await ws.SendAsync(Encoding.UTF8.GetBytes(subscribe), WebSocketMessageType.Text, true, ct);
                    var buffer = new byte[16 * 1024];
                    using var message = new MemoryStream();
                    while (ws.State == WebSocketState.Open)
                    {
                        using var receiveTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        receiveTimeout.CancelAfter(staleSocket);
                        WebSocketReceiveResult r;
                        try { r = await ws.ReceiveAsync(buffer, receiveTimeout.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Log.Info("Live connection went quiet."); break; }
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        message.Write(buffer, 0, r.Count);
                        if (!r.EndOfMessage) continue;

                        var type = HandleMessage(message.ToArray());
                        message.SetLength(0);
                        if (type == "confirm_subscription") { backoff = TimeSpan.FromSeconds(2); Log.Info("Live connection up — alerts are instant."); }
                        else if (type == "reject_subscription") Log.Info("Live subscription rejected — relying on the backup poll.");
                        else if (type == "disconnect") break;
                        else if (type == "update") _ = Refresh("live");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Info($"Live connection error: {ex.Message}");
                }
            }
            if (ct.IsCancellationRequested) return;
            Log.Info($"Live connection closed — reconnecting in {backoff.TotalSeconds:0} s (backup poll keeps running).");
            _ = Refresh("reconnect"); // catch anything that landed while disconnected
            await Task.Delay(backoff, ct);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
        }
    }

    // "welcome" / "ping" / "confirm_subscription" / … by type; a Turbo stream push has no type, only "message".
    static string? HandleMessage(byte[] json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String) return t.GetString();
            return root.TryGetProperty("message", out _) ? "update" : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    Log.Info($"Charity alerts starting{(dryRun ? " (dry run — nothing is sent to Mix It Up)" : "")}. Close this window to stop.");
    while (current is null)
    {
        await Refresh("startup");
        if (current is null) { Log.Info("Retrying in 10 s…"); await Task.Delay(TimeSpan.FromSeconds(10), ct); }
    }

    var tasks = new List<Task> { AlertWorker() };
    if (current.StreamName is { } stream) tasks.Add(SocketLoop(stream));
    else Log.Info("No live stream found on the page — using the backup poll only.");
    tasks.Add(Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(cfg.BackupPollSeconds));
        while (await timer.WaitForNextTickAsync(ct)) await Refresh("poll");
    }, ct));
    await Task.WhenAll(tasks);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class BridgeSocketJson : System.Text.Json.Serialization.JsonSerializerContext;
