// Scraper for a Dansk Røde Kors "Min indsamling" fundraiser's /screen page.
// A C# port of server/src/lib/charity.ts in the ResetWithToriWebsite repo (its
// /api/charity endpoint) — the platform has no API, so both
// read the same server-rendered HTML. If Red Cross changes the page layout,
// the selectors need fixing in BOTH files. Every parse failure throws, so a
// broken layout shows up as a logged error instead of silent zeros.

using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace CharityBridge;

public sealed class Donation
{
    public long Id { get; init; }
    public required string Name { get; init; }
    public decimal Amount { get; init; }
    public required string AmountText { get; init; }
    /// <summary>Already on the page when the bridge started — never alerted, so a restart doesn't replay thank-yous.</summary>
    public bool Baseline { get; init; }

    public string Key => $"{Name}\0{AmountText}";
}

public sealed record Snapshot(
    string Title,
    decimal Raised,
    string RaisedText,
    decimal Goal,
    string GoalText,
    int Percent,
    string? StreamName,
    IReadOnlyList<Donation> Donations);

public static partial class FundraiserPage
{
    const int MaxNameLength = 60;

    [GeneratedRegex("""<h1 class="screencast__title[^"]*">([\s\S]*?)</h1>""")]
    private static partial Regex TitleRe();
    [GeneratedRegex("""<h3 class="screencast__progress-title[^"]*">([\s\S]*?)</h3>""")]
    private static partial Regex ProgressRe();
    [GeneratedRegex("""<span[^>]*>([\s\S]*?)</span>""")]
    private static partial Regex SpanRe();
    [GeneratedRegex("""<strong>([\s\S]*?)</strong>""")]
    private static partial Regex StrongRe();
    [GeneratedRegex("""<div id="donations_fundraiser_\d+"[\s\S]*$""")]
    private static partial Regex DonationListRe();
    // Each card: an <h4> amount, then the donor name in the first span of .donation-details.
    [GeneratedRegex("""<h4[^>]*>([\s\S]*?)</h4>[\s\S]*?donation-details[^>]*>\s*<span[^>]*>([\s\S]*?)</span>""")]
    private static partial Regex CardRe();
    [GeneratedRegex(""""<turbo-cable-stream-source[^>]*signed-stream-name="([^"]+)"""")]
    private static partial Regex StreamRe();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagRe();
    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRe();
    [GeneratedRegex(@"[\d.,]+")]
    private static partial Regex NumberRe();

    static string Text(string html) =>
        SpaceRe().Replace(WebUtility.HtmlDecode(TagRe().Replace(html, " ")), " ").Trim();

    static Match Must(Regex re, string html, string what)
    {
        var m = re.Match(html);
        if (!m.Success) throw new InvalidDataException($"{what} not found on the fundraiser page — did its layout change?");
        return m;
    }

    /// <summary>"3,000 kr." → 3000. The /en/ locale uses "," as the thousands separator.</summary>
    static decimal ParseAmount(string s)
    {
        var m = NumberRe().Match(s);
        if (m.Success && decimal.TryParse(m.Value.Replace(",", "").TrimEnd('.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n))
            return n;
        throw new InvalidDataException($"Unparseable amount \"{s}\"");
    }

    /// <summary>
    /// Donor-controlled text that ends up in Tori's chat: capped, and stripped of a
    /// leading "/" or "." so it can never be read as a chat command.
    /// </summary>
    static string CleanName(string s)
    {
        var name = s.TrimStart('/', '.', ' ');
        if (name.Length > MaxNameLength) name = name[..MaxNameLength];
        name = name.Trim();
        return name.Length > 0 ? name : "Anonymous";
    }

    public static (Snapshot Page, List<Donation> Raw) Parse(string html)
    {
        var title = Text(Must(TitleRe(), html, "Title").Groups[1].Value);
        var progress = Must(ProgressRe(), html, "Progress").Groups[1].Value;
        var raisedText = Text(Must(SpanRe(), progress, "Raised amount").Groups[1].Value);
        var goalText = Text(Must(StrongRe(), progress, "Goal amount").Groups[1].Value);
        var raised = ParseAmount(raisedText);
        var goal = ParseAmount(goalText);
        var percent = goal > 0 ? (int)Math.Round(raised / goal * 100, MidpointRounding.AwayFromZero) : 0;

        var list = Must(DonationListRe(), html, "Donation list").Value;
        var raw = new List<Donation>();
        foreach (Match m in CardRe().Matches(list))
        {
            var amountText = Text(m.Groups[1].Value);
            raw.Add(new Donation { Name = CleanName(Text(m.Groups[2].Value)), Amount = ParseAmount(amountText), AmountText = amountText });
        }

        var stream = StreamRe().Match(html);
        var streamName = stream.Success ? WebUtility.HtmlDecode(stream.Groups[1].Value) : null;
        return (new Snapshot(title, raised, raisedText, goal, goalText, percent, streamName, []), raw);
    }
}

/// <summary>
/// The page lists only the latest few donations, newest first, with no ids. We
/// assign our own the first time each card shows up: new cards are the ones above
/// the previous newest card. Same donor + same amount twice in a row looks
/// unchanged, so a rise in the total with no new card means the top card is new.
/// </summary>
public sealed class DonationTracker
{
    // Clock-seeded so ids keep rising across restarts.
    long _nextId = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    List<Donation>? _previous;
    decimal _previousRaised;

    public IReadOnlyList<Donation> Assign(List<Donation> raw, decimal raised)
    {
        if (_previous is null)
        {
            var baseline = raw.Select((d, i) => Clone(d, _nextId + raw.Count - 1 - i, baseline: true)).ToList();
            _nextId += raw.Count;
            return Remember(baseline, raised);
        }

        var prevTop = _previous.FirstOrDefault();
        var foundAt = prevTop is null ? raw.Count : raw.FindIndex(d => d.Key == prevTop.Key);
        if (foundAt < 0) foundAt = raw.Count;
        var newCount = foundAt;
        if (newCount == 0 && raised > _previousRaised && raw.Count > 0) newCount = 1;

        var result = new List<Donation>(raw.Count);
        for (var i = 0; i < newCount; i++) result.Add(Clone(raw[i], _nextId + newCount - 1 - i, baseline: false));
        _nextId += newCount;
        // Cards below the new ones keep the ids they already had.
        for (var i = newCount; i < raw.Count; i++)
        {
            var oldIndex = i - foundAt;
            var old = oldIndex >= 0 && oldIndex < _previous.Count ? _previous[oldIndex] : null;
            result.Add(old is not null && old.Key == raw[i].Key ? old : Clone(raw[i], 0, baseline: true));
        }
        return Remember(result, raised);
    }

    List<Donation> Remember(List<Donation> list, decimal raised)
    {
        _previous = list;
        _previousRaised = raised;
        return list;
    }

    static Donation Clone(Donation d, long id, bool baseline) =>
        new() { Id = id, Name = d.Name, Amount = d.Amount, AmountText = d.AmountText, Baseline = baseline };
}

public sealed class FundraiserClient(string fundraiserUrl)
{
    readonly HttpClient _http = CreateClient();
    readonly DonationTracker _tracker = new();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("resetwithtori-charity-alerts/1.0");
        return http;
    }

    public async Task<Snapshot> ReadAsync(CancellationToken ct)
    {
        var html = await _http.GetStringAsync($"{fundraiserUrl}/screen", ct);
        var (page, raw) = FundraiserPage.Parse(html);
        return page with { Donations = _tracker.Assign(raw, page.Raised) };
    }
}
