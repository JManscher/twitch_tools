# MixItUpCharityAlerts

Fires a Mix It Up command — sound, confetti, a thank-you in chat — within a few
seconds of each donation to a Dansk Røde Kors ("Min indsamling") fundraiser.

`CharityAlerts.exe` is a single native exe (.NET 10 Native AOT, ~5 MB). The
streaming PC needs nothing else installed. It must run on the same PC as Mix It
Up, because Mix It Up's Developer API only listens on `localhost`.

## How it works

1. Subscribes to the fundraiser's live websocket — the same feed the
   fundraiser's `/screen` page uses to update itself.
2. Whenever anything is pushed (plus a backup check every 30 s), it re-reads the
   `/screen` page and works out which donations are new. The page lists no
   donation ids, so the program assigns its own.
3. Runs the Mix It Up alert command once per new donation, oldest first, spaced
   `secondsBetweenAlerts` apart.

Donations already on the page when it starts never alert, so restarting it
mid-stream doesn't replay old thank-yous.

The websocket isn't a public API: the program sends the fundraiser site's own
`Origin` header, as its page does. If Red Cross locks it down, the backup check
still delivers alerts (up to 30 s late).

## Setup

1. Build it (below) or get a built `publish\` folder, and copy that folder to
   the streaming PC.
2. Mix It Up: **Services → Developer API → Connect**.
3. Create the alert in Mix It Up as an **Action Group** (sound, confetti overlay,
   chat line). Don't use a Custom command: the Developer API's command list
   leaves those out, and a chat command could be triggered by viewers.
   It receives these special identifiers. The program sends the names without
   the `$`; Mix It Up adds it and swaps `$charityname` etc. for the values in
   every action of that command. They only have values when the program (or
   **Send test alert.cmd**) runs the command. Run from Mix It Up's own test
   button, they stay as literal text.

   | Identifier | Example |
   |---|---|
   | `$charityname` | `Søren` |
   | `$charityamount` | `150` (a plain number, for Conditionals: bigger confetti for bigger donations) |
   | `$charityamounttext` | `150 kr.` |
   | `$charityraised` | `1,250 kr.` |
   | `$charitygoal` | `3,000 kr.` |
   | `$charitypercent` | `42` |

   Example chat line:
   `Thank you $charityname for $charityamounttext! We're at $charityraised of $charitygoal ($charitypercent%)`.
   Start the line with fixed text, not the donor's name: names are typed by
   donors. The program also strips a leading `/` from names.
4. Double-click `CharityAlerts.exe` once. It writes `CharityAlerts.config.json`
   next to itself and stops, because no command is set yet.
5. Double-click **List Mix It Up commands.cmd** and copy the alert command's id
   into `alertCommandId` in the config.
6. **Send test alert.cmd** asks for an amount (Enter = 50) and fires the alert
   once as "Test Donor" with that amount, so tiered alerts can be tried
   without donating. It takes `150`, `150 kr.`, `1,250`, `1.250` or `12,50`.
7. Before going live, double-click `CharityAlerts.exe` and leave its window open.
   Windows SmartScreen may warn about the unsigned exe the first time: **More
   info → Run anyway**.

## Using it on another stream

Any streamer running Mix It Up on 64-bit Windows can use the same `publish\`
folder. Each streamer runs their own copy, and alerts fire in their own Mix It
Up and chat.

1. Copy the `publish\` folder to their PC, without any `CharityAlerts.config.json`
   from someone else's copy.
2. Do setup steps 2–7 above with their own alert command.
3. Set `fundraiserUrl`: keep it to support the same fundraiser, or use the
   `/en/` address of their own Dansk Røde Kors fundraiser.

- Every stream watching a fundraiser alerts on every donation to it. The page
  doesn't say which stream a donor came from.
- Only Dansk Røde Kors "Min indsamling" fundraisers work. The program reads that
  site's page layout.
- Each copy keeps one live connection open and checks the page every 30 s,
  which is light on Red Cross's side.

## Config (`CharityAlerts.config.json`)

| Setting | Default | |
|---|---|---|
| `fundraiserUrl` | the 2026 Christmas Aid Twitch fundraiser | The `/en/` fundraiser URL, without `/screen` |
| `mixItUpUrl` | `http://localhost:8911/api/v2` | Mix It Up's Developer API |
| `alertCommandId` | (empty) | The alert command's id |
| `secondsBetweenAlerts` | `8` | Gap between back-to-back alerts |
| `backupPollSeconds` | `30` | Backup check when the live feed is quiet or down |

Flags: `--list-commands`, `--test [amount]` (default 50), `--dry-run` (logs
alerts instead of sending them).

## Building

```powershell
./publish.ps1
```

Run it from PowerShell. It needs the .NET 10 SDK and Visual Studio Build Tools
with the C++ workload. Git Bash drops the `ProgramFiles(x86)` variable that the
AOT linker lookup needs, so the build fails there. Output goes to `publish\`.

The project pins a patched runtime (`RuntimeFrameworkVersion` plus an explicit
`Microsoft.DotNet.ILCompiler` reference, both 10.0.14). Native AOT builds the
runtime into the exe, so a runtime CVE would ship with it: 10.0.8 had
GHSA-p3jp-9v83-76w9. Bump both together. The resulting "Delete explicit
'Microsoft.DotNet.ILCompiler' package reference" build warning is expected.

## If Red Cross changes their page

The program logs "Could not read the fundraiser page". All the page-reading
patterns are in `Fundraiser.cs`. Fix them there, then rebuild.
