# StellaTide architecture

StellaTide has two native hosts, [WPF on Windows](../src/StellaTide/App.xaml.cs)
and [AppKit on Mac](../src/StellaTide.Mac/MenuApplication.cs). Each assembles
its own monitors and [built-in plugins](#built-in-plugins) from the same Core
library. Each owns its display, preferences and recovery data. The local
Codex and Google Antigravity CLIs own their respective sign-ins and requests.
The optional Obsidian companion runs
in a separate process.

See [design decisions](DECISIONS.md) for the reasons behind these boundaries,
[maintenance](MAINTENANCE.md) for known risks and [the test map](#test-boundaries)
to find a regression suite.

## Terms

- **Pinned source** supplies the taskbar, tray or menu bar. The open panel can
  temporarily show another source. Closing the panel restores the pinned view.
- **Displayed limit** is the selected window within one source. For Codex,
  choose the 5-hour window, weekly window or the available window with the least
  remaining allowance. Use this term consistently. “Taskbar limit” suggests a
  separate setting and “primary limit” can be confused with a Codex response field.
  [DisplayedUsageSelector](../src/StellaTide.Core/Application/DisplayedUsageSelector.cs)
  uses the returned windows independently of the subscription name. A temporary
  fallback applies to that reading only. Both apps retain the user's choice.
- **Session** identifies a Codex thread. A **turn** is one unit of work in that thread.
  A **reminder** is a confirmed outcome awaiting review. A **receipt** supplies
  evidence that a reminder can be dismissed.
- A **data source** produces readings. A typed **feed** delivers them to subscribers.
  A **built-in plugin** controls a home section or the background session monitor.
  Several sections can share a feed. **Bridge** is a separate Obsidian plugin.

## System overview

The Windows widget, Mac menu bar app and standalone Mac check all reference
[StellaTide.Core](../src/StellaTide.Core/). Each host publishes a self-contained
executable with its own version. The library has no UI framework, platform
launcher, credentials or release channel. Both apps use the same Codex quota
monitor, [reset rules](#expiring-resets), plugin catalog and feeds, session state machine,
dot layout, JSON-RPC transport, parsers, localized resources and download checks.
Each host owns its connections. Mac quota and account history each start a CLI
for each read. A reset can use its own quota connection for a single write.
The optional session monitor reuses a separate client while work is pending.

The diagram shows the flow within one running app. The hosts share code.
Each process creates its own catalog, feeds and native controls.

```mermaid
flowchart TB
    activity --> shell["Windows widget<br/>or Mac menu bar"]
    quota["Codex quota monitor"] --> shell
    agy["Antigravity quota monitor"] --> shell
    agy --> overview
    local["One local scan per enabled source"] --> history["TokenActivityMonitor<br/>per source"]
    account["Optional account history"] --> history
    history --> lazy["TokenReadings<br/>scoped to one source"]
    settings["Native settings"] --> catalog["Plugin catalog"]
    quota --> feed["Quota feed"]
    subgraph modules["Built-in plugins"]
        overview["Overview"]
        limits["Credits and Limits"]
        tokens["Token Activity"]
        analysis["Usage analysis"]
        activity["Session monitoring<br/>and reminders"]
    end
    feed --> overview
    feed --> limits
    lazy --> tokens
    lazy --> analysis
    catalog -.-> modules
    events["Hook events, logs<br/>and receipts"] --> activity
```

On Windows, Bridge supplies live activity and main chat receipts
through local files. Title lookups use a separate pipe on demand. Claudian
handles Codex read status independently.

## Project layout

```text
src/StellaTide.Core/         Platform-neutral .NET library
├── Domain/                  Quota, credits, weekly pace and daily token totals
├── Application/             Display selection, formatting, quota, session and token monitors
│   └── Plugins/             Source contract, typed feeds, catalog and selection
├── Diagnostics/             Check results, CLI version, quota checks and safe report I/O
├── Infrastructure/          Codex integration, agy commands and parsing, local storage and downloads
├── Views/                   Dot geometry, session details, token calendar and summary formatting
└── Localization/, Resources/ Shared strings and labels
src/StellaTide.Mac/          AppKit, preferences, CLI lifetime, Unix sockets and installer
└── Views/                   Native popover, module subscriptions and settings
tools/StellaTide.MacCheck/   Standalone checker and Mac CLI discovery
src/StellaTide/              Windows host
├── Diagnostics/             Windows discovery, one-shot checks and report schema
├── Application/             Windows scheduling, integration and use cases
│   └── Updates/             Release checks, download state and installer handoff
├── Infrastructure/
│   ├── Antigravity/         Official Windows agy discovery and file verification
│   ├── Codex/               App-server processes, PowerShell hooks and named pipes
│   ├── Logging/             Local file diagnostics
│   ├── Settings/            Preferences, pending resets and Bridge readers
│   ├── Updates/             GitHub release metadata and verified downloads
│   └── Windows/             Tray, taskbar integration and portable app replacement
└── Views/                   WPF shell, presentation models and controllers
    └── Controls/            Built-in plugin catalog, section views and settings
tests/StellaTide.Core.Tests/ Shared behavior on Windows and macOS
tests/StellaTide.Tests/      Windows integration, presentation and persistence
tests/StellaTide.Mac.Tests/  Menu bar behavior, native startup and updates
tests/StellaTide.MacCheck.Tests/ Standalone diagnostic and simulated CLI
integrations/obsidian/       Links to the standalone plugin and its guides
```

Both views calculate a seven-day comparison with
[WeeklyUsage](../src/StellaTide.Core/Domain/WeeklyUsage.cs). Compute the
elapsed fraction using ticks, round the reference and actual percentages
separately to the nearest integer (ties to even), then subtract actual from
reference. Keep the full precision for drawing. A missing or expired
deadline has no comparison. A weekly-only response is valid.
[DisplayedUsageSelector](../src/StellaTide.Core/Application/DisplayedUsageSelector.cs)
resolves each reading from the saved choice. Only 300 and 10,080 minutes
qualify for the fixed five-hour and weekly choices. Other windows keep
their duration, can supply the lowest remaining value and never receive
a weekly reference. A fallback leaves the saved choice intact.

[CodexRateLimitsParser](../src/StellaTide.Core/Infrastructure/Codex/CodexRateLimitsParser.cs)
distinguishes absent or null windows from damaged ones. A nonempty named
map takes precedence over the legacy bucket. A bad bucket, percentage,
duration or reset time marks the reply as partial. Multiple claims to the
general bucket or a repeated positive duration within it also mark the reply
as partial. For duplicates, keep only explicitly timed windows with matching
valid usage and reset information across all copies. Both apps can present
remaining general readings with a warning. Diagnostics still return
`InvalidReply` and the reset projection withholds all offers.

The [token monitor](../src/StellaTide.Core/Application/TokenActivityMonitor.cs)
accepts a [source profile](../src/StellaTide.Core/Application/TokenReadings.cs),
the enabled token modules, one local reader, an optional account reader and a clock.
Both apps share the [daily merge](../src/StellaTide.Core/Domain/TokenActivitySummary.cs),
[28-day calendar](../src/StellaTide.Core/Views/ViewModels/TokenActivityPresentation.cs)
and [analysis](../src/StellaTide.Core/Views/ViewModels/UsageAnalysisPresentation.cs).
Hosts validate file identity and draw native controls. Only the Windows Codex
chart has a rebuildable disk cache. See [token sources](#token-sources).

## Apple silicon Mac

[StellaTide.Mac](../src/StellaTide.Mac/) is a separate AppKit
menu bar application. [MenuApplication](../src/StellaTide.Mac/MenuApplication.cs)
owns the main thread, status item, popover, wake notifications and shutdown.
[MacMenuInstance](../src/StellaTide.Mac/Infrastructure/MacMenuInstance.cs) holds
a per-user named handle for the menu's lifetime. A second ordinary launch also
checks for an older running bundle with the same identifier. Only an update
candidate can join an existing instance and it stays hidden until acceptance.
Hook commands and the localization check run before this gate.
After acceptance the app resolves [data sources](#data-sources). For Codex
the shared `UsageMonitor` serializes reads and schedules refreshes. Only an
open popover needs a countdown timer. Monitor events replace an immutable
reading and request a render. On the AppKit main thread,
[MacPanelPlugins](../src/StellaTide.Mac/Views/MacPanelPlugins.cs) publishes the
same quota snapshot to Overview and Credits & Limits. Account loss clears both.
Overview derives reset text and weekly pace from the current clock.
[PanelLayout](../src/StellaTide.Mac/Views/PanelLayout.cs) distinguishes a
disabled section from one waiting for its first reading. The menu percentage,
refresh, warnings and session list remain available in either case.
[PanelViewport](../src/StellaTide.Mac/Views/PanelViewport.cs) measures the
screen containing the status button in points. Short screens use a scrolling
document. A redraw restores the offset and keyboard focus within a page
without transferring focus to a different reset card. The managed layout
plans changes for the whole page before AppKit updates any parts. Structural
changes, a different action target or an unknown change require a rebuild.
For software updates, the layout defines each action and its enabled state.
The menu resolves the sender against the current page before dispatch and
the updater rechecks its own state. AppKit owns callbacks, focus and lifetime.

[Credits & Limits](../src/StellaTide.Mac/Views/CreditPanel.cs) adds one row
after Overview when a response has extra data. It moves to a header button
if the row would displace the last visible session. Opening details releases
session titles and preserves the list position and token selection. Reset
dates and model windows have independent two-row pages. Only the home
refresh also requests account history.

The [read-only projection](../src/StellaTide.Core/Domain/CreditDetails.cs)
keeps the reported count and sorted, verified dates. It drops card IDs,
descriptions, fallback model identifiers and invalid amounts. Only an
explicit null expiry means a credit never expires. A missing or conflicting
date suppresses the earliest expiry in the summary. Once a known date passes, the
clock replaces the count with a refresh prompt. On failure, even if the
snapshot is unchanged, the module hides resets. Only an identified account
can retain other details marked as stale. No details enter menu bar text,
diagnostics or display preferences.

[ResetCreditSelection](../src/StellaTide.Core/Domain/ResetCreditSelection.cs)
builds a separate internal view of verified credits and general windows for the
current account. With a current general window, a missing list allows a
count-only manual request. A rejected
list cannot authorize that fallback. Each button binds one credit from the
current snapshot, including when dates coincide. Replacing the reading
retires the old controls. Confirmation defaults to Cancel.

The home panel places [Token Activity](../src/StellaTide.Mac/Views/NativeTokenPanel.cs)
and [Usage analysis](../src/StellaTide.Mac/Views/UsageAnalysisPanel.cs)
above sessions. A single slider handles the chart. Pointer
previews leave the selected date intact until release. Keeping the last day
selected follows the local calendar across midnight. Time and count updates
reuse native controls. Each source owns its selected day, summary and analysis range.

Only normal startup or a completed update handoff can start token collection.
[Local counts](../src/StellaTide.Mac/Infrastructure/MacLocalTokenUsageSource.cs)
can run independently of quota and session hooks. The in-memory index uses
Darwin device, inode and change time alongside the shared prefix samples.
With the Codex chart enabled and a successful quota read, a short-lived [account reader](../src/StellaTide.Mac/Infrastructure/MacAccountTokenSource.cs)
asks the selected CLI for `account/usage/read`. A switch of CLI or account,
sign-out or a new quota reading without a stable account ID replaces the
subscription before AppKit processes queued replies. An explicit identity
conflict between the two responses clears account history. A home refresh
waits for quota success before querying account history.

[MacUsageProvider](../src/StellaTide.Mac/Infrastructure/MacUsageProvider.cs)
uses the same CLI locator, probe and diagnostic allowlist as
[MacCheck](../tools/StellaTide.MacCheck/). Each read opens a short-lived
app-server. Changing the selected executable cancels outstanding work.
If discovery selects a different path, the provider invalidates the previous
reading before probing the replacement. User defaults persist the
[display preferences](#general-settings), home module choices, update
channel, startup check preference and session monitoring switch.
Manual Codex CLI selection, quota and the last diagnostic stay in memory. Export
requires preview and a destination. The diagnostic excludes paths, raw
messages, identities, balances, reset records and deadlines. The standalone
probe and regular refreshes have no redemption path.

Quota discovery supplies the activity client with its actual executable.
An automatic change or an explicit selection retires the old reader and
trust result on the activity queue. While the CLI is missing, local hook
configuration remains inspectable and activity waits for quota discovery.
Rediscovery preserves the user's path preference. An explicit reselection
can retry a missing version number without changing the account.

[MacActivityController](../src/StellaTide.Mac/MacActivityController.cs)
serializes preview, installation, trust checks and listener ownership. The
default is off. A review identifies only StellaTide's commands. Confirmation
rechecks both configuration fingerprints before changing `hooks.json`.
`config.toml` stays read-only. Moving the app requires another review.
The user grants trust through Codex `/hooks`. All five user commands must
match the selected configuration file, enabled state, timeout and trusted
status. A CLI change, withdrawn trust or unverifiable status stops the
listener, the session event reader and the current session display. Pending approval is
rechecked automatically. Users can turn monitoring off and keep the commands.
A successful file edit takes effect independently of the trust check. If that
check fails, keep the last confirmed installation or removal and review the
file again before another edit. Trust retries wait 15 seconds. Listener
failures start with a three-second handoff delay and back off to one minute.
A socket path over 103 UTF-8 bytes requires a manual recheck after correction.

[MacActivityRuntime](../src/StellaTide.Mac/Infrastructure/MacActivityRuntime.cs)
connects the [shared monitor](#session-activity-and-unread-results) to
a private directory under `~/.stellatide/` keyed by the absolute Codex home.
The directory mode is `0700` and the reminder file mode is `0600`. The
listener and hook check peer user IDs. Darwin file reads reject links,
non-regular files and unsafe permissions before consuming any data.
[MacActivityConnection](../src/StellaTide.Mac/Infrastructure/MacActivityConnection.cs)
allows only `hooks/list`, `thread/turns/list`, `thread/list` and `thread/read`.
A thread query keeps the client available for a minute. A trust check alone
keeps it for three seconds, enough to share startup checks. A trust check
never shortens a pending thread query's lease. Quota and update requests
run independently.

[MacUpdater](../src/StellaTide.Mac/MacUpdater.cs) serializes checks,
downloads and installation independently of quota refreshes. At launch (by
default) or on request, [MacGitHubUpdates](../src/StellaTide.Mac/Infrastructure/MacGitHubUpdates.cs)
reads the GitHub releases list anonymously by default. It selects the highest
numeric stable `mac-vX.Y.Z` version starting at 2.0.0, excluding drafts,
prereleases and Windows tags. The installer requires the matching
`StellaTide-Mac-X.Y.Z-arm64.zip` and `StellaTide-Mac/` root. Only the
[0.6.2 transition build](RELEASING.md#upgrades-from-mac-previews) accepts
both the old preview format and stable Mac releases. The scan is limited to
ten pages of 50 releases, 2 MiB per page and 15 seconds. A failed page,
a tie for the highest stable version across all pages or an invalid newest
package fails the check. Duplicates of older versions do not affect selection. Only a higher version lights the
gear. Settings displays the current language's plain-text change list.

For personal checks, [MacUpdateKeychain](../src/StellaTide.Mac/Infrastructure/MacUpdateKeychain.cs)
stores one generic password in the current user's default file-based keychain.
User defaults hold just the channel selection and whether a token was saved.
Anonymous checks skip the keychain. Startup reads suppress interaction. Only
explicit actions may prompt. New tokens must pass the entire check before
replacing the saved item. A failed edit leaves the previous offer available.

Both hosts use [GitHubReleaseAccess](../src/StellaTide.Core/Infrastructure/Updates/GitHubReleaseAccess.cs)
to validate token syntax, check for a personal rate limit on every authenticated
response and distinguish denial from rate limiting. Mac attaches credentials
only to numbered pages of `/repos/XingHaiHuShen/StellaTide/releases` on
`api.github.com`. Pagination links are validated and the URL is rebuilt
locally. Metadata requests never follow redirects. An unreadable, invalid or
unverified saved credential triggers one anonymous scan from page one with a
visible reason. The preference stays personal. Other failures never retry as
anonymous. No credential is attached to the HTTP client or ZIP requests.

The two platforms share the release descriptor, [notes parser](../src/StellaTide.Core/Infrastructure/Updates/GitHubReleaseNotes.cs)
and [verified downloader](../src/StellaTide.Core/Infrastructure/Updates/UpdatePackageDownloader.cs).
Mac downloads require a click and an exact tagged arm64 asset URL.
Only Mac opts into one retry for transient failures within the same 15-minute
download. A stalled body read times out after 45 seconds. The retry starts
from the original URL and validates any new redirect. It requests the
remaining bytes of the open temporary file. A 206 must cover exactly that
range. A full 200 resets the file and hash. In both cases the complete size
and SHA-256 must match the original release before publication. Cancellation
and failure discard the partial file. After a network failure a separate
click can open the original public ZIP URL in the browser for manual
installation. The app never imports a browser download.

[DownloadDestination](../src/StellaTide.Mac/Infrastructure/AppKit/DownloadDestination.cs)
sets and reads back the macOS download quarantine on the verified temporary
file, then renames it exclusively in Downloads. The path stays in memory.
After download and before restart, check the running apphost path and
parent directory access without staging a replacement. A translocated app,
unsupported bundle location or unwritable parent gets **Verify & Reveal**.
This leaves the menu and reset worker running. Every request to reveal an
installation ZIP revalidates the release, archive, arm64 app, resource seal
and quarantine before opening Finder.

**Restart & Update** starts a separate, user-requested operation.
[MacUpdateInstaller](../src/StellaTide.Mac/Infrastructure/MacUpdateInstaller.cs)
checks for a newer release. It rechecks the ZIP digest over the same bytes
it extracts and writes only the four approved files into a private sibling
folder. Both apps must match the expected identity, version, arm64 format,
permissions and resource seal. The new app also receives download quarantine.
[BundleSwap](../src/StellaTide.Mac/Infrastructure/AppKit/BundleSwap.cs)
checks file identities and atomically exchanges the directories on one volume.

[MacRelaunch](../src/StellaTide.Mac/Infrastructure/MacRelaunch.cs) asks
LaunchServices to open a new instance. The only app argument is a one-use
ID for a same-user Unix socket. The installer allows 90 seconds for launch
and handoff. The candidate has 10 seconds to connect and receive a decision.

1. The hidden candidate sends a digest of its executable path and version.
   The installer verifies that digest and both exchanged directories.
2. The installer requests readiness (`2`). The candidate replies (`3`) after
   another AppKit event-loop pass. It defers a normal quit until the decision
   or timeout. The installer checks both directories again and releases its
   automatic reset grants before committing.
3. Acceptance (`1`, or `4` if the new instance should warn about unsaved grants)
   lets the candidate show the menu and start services. A deferred quit
   finishes without starting services. Older installers send `1` directly.
   The previous app retires its backup and quits without a blocking alert.

Refusal or timeout before acceptance triggers rollback. Distinguish launch,
connection and identity failures from an unconfirmed rollback. Verification
failure offers a fresh download. After successful recovery the Finder action
rechecks the ZIP. Uncertain recovery keeps the working directory and reveals
that directory for inspection.

Bridge remains a Windows feature.
See [D12](DECISIONS.md#d12-validate-the-mac-shell-independently),
[D13](DECISIONS.md#d13-ship-mac-releases-independently) and
[hardware checks](MAINTENANCE.md#apple-silicon-menu-bar-app).

## Startup and data ownership

`Program` handles activity hooks, the update helper and [diagnostics](#local-diagnostics)
before normal WPF startup. Only a self-contained single-file build can move
from a temporary ZIP location. [WindowsAppHost](../src/StellaTide/Infrastructure/Windows/WindowsAppHost.cs)
also identifies the DLL argument for restart and login registration under
`dotnet.exe`. An in-place update retains the managed app directory and
its shortcuts even if the version changes and the temporary root includes
that directory. The new process must report readiness itself.
An eligible launch copies the executable and embedded license to
`%LOCALAPPDATA%\StellaTide\app\<version>` and relaunches there. On first normal launch,
`App` acquires the single-instance mutex and records the source choice before
`LegacyPreferenceMigration` fills missing preferences from the eight supported
settings in `%LOCALAPPDATA%\CodexUsageWidget`. An imported theme cannot enable a CLI.

## Data sources

[SourcePreferences](../src/StellaTide.Core/Application/SourcePreferences.cs)
separates first-run setup, enabled sources, the pin, each source's window,
the Antigravity group and an optional local `agy` path. A pin saves the
source and window together. Until the first explicit Codex choice the old
platform preference still applies. Windows replaces `data-sources.json`
atomically. Mac uses `QuotaSources` in the app's persistent defaults domain.
The local path stays out of reports, logs and update requests.

Without a saved choice, a previous installation or accepted upgrade
preserves Codex only. A new installation records unfinished setup before
other preferences can be mistaken for migration evidence. Skipping setup
records a completed, empty selection. Invalid settings keep both sources off
and surface a recovery prompt. Viewing a tab, hovering, changing languages
or opening settings grants no access. Only the pin is persistent. The panel's
refresh uses the viewed source and the taskbar's refresh uses the pin.

The hosts [on Windows](../src/StellaTide/WindowsSources.cs) and
[on Mac](../src/StellaTide.Mac/MenuApplication.Sources.cs) create a Codex
run only when enabled. This run owns Codex quota, token collection, session
monitoring, platform-specific integrations and credit redemption. Disabling
Codex blocks new sends before the preferences write. Failure reopens the
existing schedule. Success detaches the run, drains its workers and revokes
automatic grants across accounts. The next enable must finish revocation
before granting access to resets. Hooks, reminder state and request journals
survive. Updates and the shell remain available with both sources off.

### Antigravity quota

The [Windows](../src/StellaTide/Infrastructure/Antigravity/WindowsAntigravityLocator.cs)
and [Mac](../src/StellaTide.Mac/Infrastructure/Antigravity/MacAntigravityLocator.cs)
locators validate a manually selected executable exclusively, or search the
official default location followed by eligible local `PATH` entries. Each read
holds a verified file handle and checks identity before each launch.
[Read-only commands](../src/StellaTide.Core/Infrastructure/Antigravity/AntigravityUsageProvider.cs)
run with closed input, a private working directory and a filtered environment.
The first query checks `agy login --status`. Subsequent reads use
`agy usage --json` and recheck login on a command failure. The entire read
has a 20-second budget, with 1 MiB stdout and 64 KiB stderr per command.
Only the typed result or a localized error category reaches the UI.

[AntigravityMonitor](../src/StellaTide.Core/Application/AntigravityMonitor.cs)
queries on enable and path changes. A pinned source refreshes every five
minutes or at an earlier reset. A read spanning a reset gets one short
recheck. Waking or adjusting the system clock rechecks a due reading
only if pinned or visible on the home panel. Other reads are on demand.
Automatic failures back off to 40
minutes and clear the old result. Concurrent requests coalesce, and retiring
a reader cancels and drains it before a replacement can launch.

The [parser](../src/StellaTide.Core/Infrastructure/Antigravity/AntigravityQuotaParser.cs)
maps named groups and explicit periods independently of array order.
Gemini and the shared third-party allowance remain separate. Duplicate or
conflicting rows cannot supply a pin. A confirmed weekly-only group may
temporarily supply its own missing 5-hour choice. Counts remain counts,
zero is valid, and a missing reset suppresses countdown and weekly pace.
[AntigravityPeriods](../src/StellaTide.Core/Views/ViewModels/AntigravityDisplay.cs)
keeps the saved choice distinct from the displayed window. Both pickers
preserve a temporarily unavailable choice and offer the available alternative.
The lowest percentage compares only percentages in the chosen group.
Overview initially opens the first group with a usable reading, preferring
Gemini. Zero counts and percentages qualify. With no usable reading, the
first group present stays open to show the reason. Manual choices for
each group survive refreshes independently of the pin.
Overview consumes the same reading as the pin. Session dots and credits
continue to use only Codex. Desktop token history runs independently of the CLI.

### Token sources

The [module list for each source](../src/StellaTide.Core/Application/Plugins/PluginOption.cs)
governs availability in both settings pages. Each enabled client with at
least one token module selected has one
[monitor](../src/StellaTide.Core/Application/TokenActivityMonitor.cs). A local
tick or manual refresh calls `ReadLocalTokens` once with the inclusive dates
and two collection flags. `LocalTokenReading` and `TokenReadings` carry the
source ID even for chart-only reads. The [profile](../src/StellaTide.Core/Application/TokenReadings.cs)
checks that identity, selects the chart policy, selects the optional pricing
function and supplies the analysis labels.
The UI checks the identity again. Switching tabs or changing a pin does not
combine counts, change the collection scope or start a second scan.

| Client | Token Activity | Usage analysis |
| --- | --- | --- |
| Codex | Account dates, including zero, override local dates. The five summary metrics stay account-only. | Local responses and verified snapshot increments. The account daily total never supplies a denominator. |
| Antigravity | Local calendar only. Total, maximum daily count and days with positive usage cover the same 28 dates as the bars. | Local desktop model records. Missing write and thinking counts remain unknown. |

The [Codex index](../src/StellaTide.Core/Infrastructure/Codex/LocalTokenIndex.cs)
feeds [analysis](../src/StellaTide.Core/Infrastructure/Codex/CodexUsageAnalysisIndex.cs)
from the same byte stream as daily totals. Prefer owned `token_usage_record`
responses. Check their cumulative baseline, suppress short ID replays and
compare delayed `token_count` snapshots against the highest response total.
For older logs, use the last usage only when the cumulative delta agrees.
[Rollout ownership](../src/StellaTide.Core/Infrastructure/Codex/CodexRolloutOwnership.cs)
tracks the session header and switches on explicit thread evidence. Inherited
snapshots advance the cumulative baseline without adding daily usage.
Estimated context costs do not establish a new request. Chart-only reads
skip model and price analysis.

The [Antigravity reader](../src/StellaTide.Core/Infrastructure/Antigravity/AntigravityTranscriptReader.cs)
opens only the [desktop transcript](https://antigravity.google/docs/hooks/#common-input-fields)
under `~/.gemini/antigravity/brain/<UUID>/.system_generated/logs/`.
Host adapters check directories and the opened file. When more than 128
transcripts compete for a scan, at most two of the 128 slots go first to
files that grew on the preceding pass, then to recently modified files.
The remaining slots rotate by least recent inspection,
so older files can resume growing. Prefix checks, parsing and read-ahead
share the 16 MiB per-file and 128 MiB per-pass read limits. An indexed
prefix of up to 16 KiB is verified in full, including when an append takes
the file over that threshold. For a small file the old prefix and appended
rows share one buffer. The
[index](../src/StellaTide.Core/Infrastructure/Antigravity/AntigravityTranscriptIndex.cs)
reads top-level counters for completed model responses, groups UTC times by local
day and adds ordinary input, cache reads and explicit writes once. It uses
step number, UTC time, totals and a digest of model and counters to suppress
copied branch history. Each scan uses one time zone. A change of zone
invalidates the indexes, so the local date is redundant in the deduplication key.
A reused step at another time counts with an uncertainty flag.
Contradictory values at the same step and time within one file are excluded.
Malformed or conflicting write counters leave known subtotals unpriced,
including matching copies that omit the write count. A verified, complete
append can reuse the aggregate when the index reports no change in counts,
corrections, gaps or unfinished-line state.
The [local feed](../src/StellaTide.Core/Application/LocalTokenFeed.cs)
outlives quota errors and path changes, and drains before replacement.

[UsageTotals](../src/StellaTide.Core/Domain/UsageAnalysis.cs) keeps daily counts
and the priced subset in memory. Each source normalizes cache reads and writes
as parts of input, and reasoning as part of output. Sum cache reads and input
before dividing. Unknown fields propagate independently. A known gap affects
only ranges that include it. Both sources retain distinct gap dates and
use the latest one within the requested interval. An undated gap, a scan
still in progress or more than 65,536 distinct gap dates can affect every range.
The [Codex](../src/StellaTide.Core/Domain/CodexApiRates.cs) and
[Antigravity](../src/StellaTide.Core/Domain/AntigravityApiRates.cs) adapters
price identified samples before aggregation, so context tiers apply to each
sample. [Pricing assumptions](USAGE.md#usage-analysis) and coverage accompany
the estimates. Neither adapter reads a billing account.

## Local diagnostics

`StellaTide.exe --diagnose` starts [one lightweight window](../src/StellaTide/Views/DiagnosticsWindow.xaml.cs).
It can read the language and theme preferences. It skips relocation, migration,
the widget mutex, normal logs, account monitors, reset workers and update
acknowledgments. Settings launches the same command. Only an explicit request
creates a desktop shortcut. A missing executable or runtime can prevent either
entry point from starting.

[WindowsDiagnosticService](../src/StellaTide/Diagnostics/WindowsDiagnosticService.cs)
starts with local checks. A separate user action starts a short-lived CLI
with the widget's discovery, proxy and npm fallback rules. It checks the CLI
version, initializes the connection, requests quota once and queries trust for
configured hooks. It never queries thread contents or starts a model task.
Trust and actual delivery are distinct. Live delivery remains untested by
this check. Cancellation and shutdown drain the diagnostic connection.

[CodexCheck](../src/StellaTide.Core/Diagnostics/CodexCheck.cs) classifies failures
and summarizes quota windows. The Mac menu may consume the full result in memory.
Only typed, validated reports reach [DiagnosticReportJson](../src/StellaTide.Core/Diagnostics/DiagnosticReportJson.cs).
Each host has its own field allowlist and supplies its own version. Reports are
limited to 4 KiB, previewed locally and saved exclusively to a new file.
The Windows report is `StellaTide.Check/1`. The Mac app and standalone tool
continue to use `StellaTide.MacCheck/arm64/1`.

## Data flow

The Windows Codex run follows three independent paths. The two token sections
share a feed. The session plugin owns the background listener.

```mermaid
flowchart TB
    quota["Rate limits and<br/>quota notifications"] --> usage["UsageMonitor"]
    usage --> presenter["UsagePresenter<br/>Quota feed"]
    presenter --> shell["Shell and both<br/>quota plugins"]

    counts["Account history<br/>and local counts"] --> token["TokenActivityMonitor"]
    token --> daily["28-day window<br/>Account first per date"]
    daily --> chart["Token Activity chart"]
    token --> local["Usage analysis<br/>Local details only"]

    events["Hooks, logs, turn status<br/>and read receipts"] --> activity["CodexActivityMonitor"]
    activity --> sessions["Session states<br/>and unread results"]
    sessions --> dots["Panel and taskbar dots"]
```

| Data | Lifetime and consumers |
| --- | --- |
| Quota | `CodexUsageProvider` implements `IUsageProvider` using `account/rateLimits/read` and quota notifications. `UsagePresenter` publishes a `UsageWidgetViewModel` even with all detail plugins off. |
| Token modules | `LocalTokenUsageSource.ReadUsage` checks selected counts about every five seconds. With the chart on, startup, a local date change, manual refresh or a confirmed account change triggers `account/usage/read`. Each request creates and disposes its own `IAccountTokenSource` and app-server session. |
| Activity dots | `CodexActivityMonitor` reconciles hook events with local evidence and Codex metadata. The panel shows six sessions plus overflow. `TaskbarActivityLayout` positions up to 25 dots before switching to a count. Both include pending result reminders. |

`CodexRateLimitResetConsumer` borrows the quota session for confirmed resets.
`CodexActivityHookSetupService` shares the activity session with `CodexTurnCompletionReader` and `CodexReadStateReader`
to check hook trust without blocking quota reads. `RateLimitResetController`
owns the confirmation UI and keeps duplicate actions disabled even if the section is
recreated during a reset. `RateLimitResetUseCase` waits for a fresh quota read after
each definitive outcome. `ActivityHookSetupControl` presents hook status and the exact
proposed file changes for review. `CodexHomeDirectory` resolves `CODEX_HOME` (default
`~/.codex`) for hooks and local token history.

The [local file inventory](USAGE.md#local-data-and-privacy) lists the data under
`%LOCALAPPDATA%\StellaTide`. Settings, pending requests and reminders survive an
in-place upgrade. The token cache is rebuildable from retained logs. Session titles
and question IDs live in memory. The transport reports stderr and malformed
stdout once per category per connection. The file logger keeps the stage and
exception type. See [diagnostic handling](MAINTENANCE.md#read-only-diagnostics).

The quota and token readers each use a `CodexReadSession` to cancel and drain their own
requests before disposing their session. `CodexAppServerSession` manages connection
initialization and recovery. On Windows, lookup and launch run off the UI
thread. A cancelled caller can leave a read-only lookup in flight for another
caller on that session. Only a waiting caller can start a process. Mac history
and activity reuse [initialization](../src/StellaTide.Mac/Infrastructure/MacCodexHandshake.cs)
while retaining separate connection lifetimes and deadlines.
`JsonRpcConnection` owns the process and matches stdin/stdout
requests with replies. It ignores malformed envelopes without a matching ID.
A malformed error for a pending ID fails only that request. Endpoint-specific
parsers convert payloads into domain records.

`JsonRpcConnection` recognizes only an unambiguous `account/updated` with
`reason: "workspaceRoutingReady"` as initial routing for the same account.
The required read on that connection still runs. Other reasons, including
null and missing reasons, invalidate the current confirmation. On Windows
`UsageMonitor` queues a replacement read. An ordinary Mac probe invalidates
the old account immediately and can repeat a read crossed by a switch once
on the same connection within the original deadline. A further switch
discards the stale result. Only the latest account can publish a quota result.
The monitor detects a changed or lost fingerprint on a successful read.
An unusable Mac response can still identify a different account. This
evidence stays in memory and out of the diagnostic report.
An explicit sign-in failure invalidates the corresponding account data even
before a fingerprint arrives. A switch or sign-out cancels old reset checks
and pending quota notifications. During a read, ordinary notifications queue
at most one follow-up through the end of that follow-up. Manual reset
preflights keep their own queued read. A transient failure retains the last
reading and future reset checks. On Windows a pending account clears the panel, taskbar and tray.
`TokenActivityMonitor` clears old totals immediately, rejects late replies
and keeps machine-local counts available while the new account is pending.
The Windows history and quota connections can finish in either order. If
both report a fingerprint and they differ, discard the account totals and
all daily overrides, including explicit zeroes. Compare only in memory on
receipt of either reading. Both platforms also compare consecutive history
fingerprints, even when the latest history contains no metrics. This needs
no extra startup request.

For an auto-detected npm installation, `CodexNpmLauncher` checks the Windows shim,
JavaScript launcher and matching package layout before starting the bundled binary
directly. A failed startup can retry through the original command before the first
application request. Explicit CLI paths and interactive hook setup keep their normal launcher.

[LocalTokenLogWindow](../src/StellaTide.Core/Infrastructure/Codex/LocalTokenLogWindow.cs)
filters both hosts' directory scans. For files older than the window and its
one-day UTC margin, the first scan records only relative path, creation time
and length in memory. Growth at the same path brings the log into the normal
bounded scan. When a timestamp crosses the cutoff, carry over the indexed
length and last relevant day. Active and archived copies have separate
observations. Event dates still determine which counts appear.

Codex and larger Antigravity prefixes use [the same three samples](../src/StellaTide.Core/Infrastructure/TokenLogSample.cs).
Each host verifies file identity. During an analysis
rebuild a previously completed chart can cover a shorter detail cursor
while the old chart prefix remains verifiable. A shorter file, replacement
or sample mismatch invalidates the checkpoint. The current index takes
over once it catches up, even if its totals are lower. On Mac, cancellation
can retain the last complete chart only if the interrupted read left that
index intact. Verify its identity and prefix again before reuse.

`LocalTokenUsageCache` stores only complete local counts and validation metadata.
Format 4 invalidates totals built before delayed replay detection without
adding fields. The index remembers up to eight recent snapshots in memory,
matching the original timestamp, cumulative count, increment and line digest.
On the first append after restore, the header and tail share a 16 KiB read
allowance. Ownership takes priority. Only a matching counter baseline permits
reuse of the tail's replay evidence. Missing ownership evidence requires a
rebuild. Thread IDs and snapshot identities stay out of the cache.
The reader matches the current Codex home, time zone and 28-day window, then checks
each log before reusing it. On Windows, [file revisions](../src/StellaTide/Infrastructure/Windows/FileChangeStamp.cs)
supplement timestamps when the samples leave gaps. Each live pass also
rotates through at most 16 completed files whose directory metadata is
unchanged. Changes enter the normal bounded rebuild path. Only a completed file with
enough evidence for a later restore enters the cache. The reader distinguishes
the previous file size from its scan position. Growing logs use the Codex
append-only convention and sample the indexed prefix. A mismatch triggers
a rescan of that file within the usual byte limits. Cache failure
leaves the in-memory reader operational. An analysis-only run bypasses the
chart cache. Enabling the chart mid-scan can restore a validated checkpoint
without disturbing the analysis cursor. The hidden Token Activity view keeps
the latest model and refreshes when visible. An analysis-only change leaves
an unchanged visible chart and its tooltips bound in place.

## Built-in plugins

Both apps compile their plugins into the executable. There is no dynamic loader.
[Core](../src/StellaTide.Core/Application/Plugins/) owns the stable options,
selection, feed lifetime and catalog rules. Each host registers only working
features. A home registration names the feeds it uses. The native host
attaches the subscribers. Session monitoring has a separate lifetime.

| Host | Registration and presentation | Local preference |
| --- | --- | --- |
| Windows | [BuiltInPlugins](../src/StellaTide/Views/Controls/BuiltInPlugins.cs) binds Overview, Credits & Limits, Token Activity and Usage analysis to WPF sections. Only Codex supplies Credits & Limits. | `DetailedViewSectionsStore` in `detail-modules.txt` |
| Mac | [MacPanelPlugins](../src/StellaTide.Mac/Views/MacPanelPlugins.cs) shares quota between Overview and Credits & Limits, and token data between the chart and analysis. [PluginSettingsPanel](../src/StellaTide.Mac/Views/PluginSettingsPanel.cs) lists supported modules under Plugins → Modules. | `DisabledPlugins` in `NSUserDefaults` |

The standalone Mac check and Windows diagnostic mode start no plugins.
Quota monitoring and software updates have independent lifetimes.

- **Enable.** The host subscribes each selected section to its typed
  `DataFeed<T>`. On Windows, `PluginSection.Bind` projects a reading into a WPF
  data context. On Mac, subscriptions keep the latest readings for the next render.
- **Share.** A feed initialized with a value, such as the quota feed, keeps its latest
  reading even with no subscribers. A feed created with a source factory, such as
  Token Activity, starts one `IDataSource<T>` when the first subscriber arrives.
  Further subscribers share that run and receive its latest reading. When the
  selection changes, the WPF view attaches new sections before detaching old ones.
  This keeps a shared source running across the handoff.
- **Refresh.** The shell requests a quota refresh and the catalog visits each distinct
  feed once. Only subscribed, factory-backed feeds request work. Serialize publication,
  subscription and disposal on the WPF dispatcher or AppKit main thread. Language
  changes can replay current values locally. A failed WPF projection clears its
  previous content while the other sections keep receiving updates.
- **Disable.** The host unsubscribes and clears the section. When the last subscriber
  leaves an optional feed, the feed clears its cached value and disposes the source.
  A quick re-enable waits for shutdown to finish. Queued results from the old run are
  ignored. Disabling Token Activity stops account history and disk cache access.
  Analysis alone keeps the local reader. Toggling analysis with the Codex chart
  on invalidates queued and in-flight local results while preserving verified
  account dates. Turning both off releases the in-memory index. The Windows
  Codex daily cache remains on disk.
  Switching layouts or hiding the panel keeps enabled plugins subscribed.
- **Exit.** Each host detaches subscriptions and drains the catalog alongside its
  monitors. Source shutdown must finish without waiting for a UI callback.

The persisted `PluginSelection` mask records changes from defaults. Set bits
`1`, `2` and `4` disable Overview, Credits & Limits and Token Activity respectively.
Bit `8` enables Usage analysis. A missing preference defaults to `0`. Legacy
masks `0` through `7` preserve their selections and leave analysis off. The
platforms save separate preferences. Within each app the same switches apply
to all enabled sources. A host changes only the bits it registers.
[WindowsModuleSelection](../src/StellaTide/WindowsModuleSelection.cs) owns
the live selection across source changes and reconstructed catalogs. Failed
writes leave that selection in force. The module page offers a retry, and
a clean exit retries the latest pending selection once.

The [catalog](../src/StellaTide.Core/Application/Plugins/PluginCatalog.cs)
starts and drains one `ISessionActivityPlugin` independently of that mask.
Disabling stops
listeners, activity queries, recovery and title lookups. Installed hooks and
unread reminders remain. On re-enable, recreate the run and recheck trust.

- Windows keeps **Run → Integration**.
  [WindowsSessionActivityPlugin](../src/StellaTide/Application/WindowsSessionActivityPlugin.cs)
  serializes transitions and discards callbacks from retired runs. A missing
  `session-activity.txt` keeps Windows monitoring on. An unreadable or invalid
  file starts it off. Explicit changes replace the file atomically.
- Mac links **Settings → Session monitoring** and the session list to
  [MacActivityController](../src/StellaTide.Mac/MacActivityController.cs).
  `MonitorCodexSessions` defaults to off. Back returns to the opening page.

## General settings

Both hosts group the displayed limit, theme, language, time format and login
startup in **General**. The shared choices have stable values. Each host
keeps its own storage and presentation. Login registration requires an
explicit action on a new installation.

The shared limit selection keeps the preference, effective display and
available choices together. A temporary fallback changes the displayed
quota while the selector retains the preference until the user changes it.
The shared formatter trims plan identifiers and recognizes aliases without
case sensitivity, including `team` as Business and `prolite` as Pro.
Windows shows ChatGPT for an unknown plan and Mac omits the label.

- Windows keeps layout and accent choices. `AppThemeController` applies the
  theme and palette, `AppLanguageController` updates bindings and
  `TimeTextFormatter` formats local times. The shell owns the active time
  preference across source changes. Six appearance stores share file I/O
  while keeping their own formats and defaults. The Run page creates its
  session control on demand and detaches it on unload. [WidgetPageLayout](../src/StellaTide/Views/WidgetPageLayout.cs)
  fits the open page to the current monitor's work area in device-independent
  units. The window recalculates its height after a move, DPI change or work
  area change. Compact, Detailed and Settings can each scroll on short screens.
  Quota refreshes preserve the Detailed scroll offset. Horizontal taskbars
  may trim vertical padding down to the measured text and icon height.
  Hide the label until it fits inside both the taskbar and primary screen.
  On vertical taskbars,
  the label sits above the notification area. If the full row cannot fit, the
  dots and value stack and the tooltip supplies the complete source.
- Mac [user defaults](../src/StellaTide.Mac/MacGeneralPreferences.cs) store
  `MenuIconOnly` (migrated from `MenuDisplayMode`), `PanelTheme`, `InterfaceLanguage`
  and `TimeFormat`. AppKit applies the panel theme to the popover and local
  alerts. The status image follows the system. [Language selection](../src/StellaTide.Mac/MacLocalization.cs)
  uses the app's preferred localization separately from the regional clock.
  The Mac executable embeds the shared Simplified Chinese strings for
  single-file execution. A display change reformats the current readings.
- [MacLoginItem](../src/StellaTide.Mac/Infrastructure/AppKit/MacLoginItem.cs)
  reads `SMAppService.mainAppService` on entry, return from System Settings
  and around each change. macOS owns registration and approval. A pending
  request can be cancelled. An unavailable status never authorizes a write.

## Expiring resets

Both hosts run [AutoResetService](../src/StellaTide.Core/Application/AutoResetService.cs)
independently of visible modules. Consent defaults to off per account. A one-shot
timer targets the final minute of the earliest eligible card. Wake and clock
changes recalculate the deadline. Each device manages its own grants and attempts.
Enable automatic use on only one device per account.

The service removes each saved permission before activating it in memory.
Turning it off then requires no write. A failed removal pauses the account
and is retried on refresh or shutdown. Windows can leave a per-account `.off`
marker. Mac keeps a separate revocation list. Only a clean exit after worker
shutdown saves active permissions for the next run.

Manual confirmation and automatic checks reserve one
[RateLimitResetUseCase](../src/StellaTide.Core/Application/RateLimitResetUseCase.cs)
slot. Both need fresh limits for the displayed account and at least one
current, trusted general quota window. A weekly window alone qualifies.
Malformed windows block redemption. An account change invalidates confirmation
even if the same account returns. A count can substitute for a missing card
list. Windows also offers the unlisted balance of a partial
list when every row is verified. Neither host turns rejected details into
permission to choose an arbitrary card. A selected card must still match
its ID, type, grant and expiry. Automation requires a specific valid card,
a deadline and positive usage in a verified general window. Under the write
lock, recheck the account generation, latest reading, time and cancellation.
A missing response after a write is an uncertain outcome. A definitive
response queues a fresh read.

The [journal](../src/StellaTide.Core/Infrastructure/Settings/ResetAttemptJournal.cs)
saves an idempotency key before the [request](../src/StellaTide.Core/Infrastructure/Codex/ResetCreditRequest.cs).
Retries retain that key and the original selection. A short guard prevents
automatic use in an overlapping final minute, including after restart and
when details arrive after a count-only reset. Deadlines exactly 60 seconds
apart are independent. If startup cannot read the journal, suspend scheduling
and retry on quota refresh. Keep only the account fingerprint and verified
grant and expiry times for matching, then match each receipt before pruning.

An interrupted account check before submission delays the next automatic
check for that account and deadline by 5 seconds, then 20 seconds on further
interruptions. The pause stays in memory and consumes no submission attempt.
Reserve automatic attempts before writing. After a failed submission, count
the 5 and 20 second delays from the failure, even across restarts. Never
retry at or past expiry. Keep unsaved deadlines in memory and retry saving
all guards on clean exit, even for accounts with automatic use off. Withhold
an affected account's next grant until its guard is durable or expires.
The [Windows store](../src/StellaTide/Infrastructure/Settings/RateLimitResetAttemptStore.cs)
also reads older records and checks outstanding legacy requests.

On Windows, [the quota provider](../src/StellaTide/Infrastructure/Codex/CodexUsageProvider.cs)
borrows the connection that returned the successful preflight for one write.
A transient read can retry before that point. A reconnect after that read
invalidates the write, even while another refresh is waiting for its reply.

On Mac, [MacResetSession](../src/StellaTide.Mac/Infrastructure/MacResetSession.cs)
keeps the preflight connection open for at most one write. A CLI change,
account switch signal or superseding reading invalidates that write. An
unconfirmed request blocks conflicting use for its account. Manual retries require
confirmation and stop background retries. A confirmed dated card stays
blocked by ID until expiry even if a stale response lists it again.

[MacResetHost](../src/StellaTide.Mac/MacResetHost.cs) holds one per-user
lease independent of session monitoring. [MacResetFiles](../src/StellaTide.Mac/Infrastructure/MacResetFiles.cs)
stores account fingerprints, grants and request records under
`~/Library/Application Support/StellaTide/Resets` (directory 0700, files 0600).
An update stops reset work before installation and releases the lease just
before accepting the verified candidate. A rollback reacquires ownership
and requests a new reading before enabling actions.

## Software updates

The following describes Windows. The [Mac app](#apple-silicon-mac)
has a separate release feed and handoff.

The [update gate](../src/StellaTide/Infrastructure/Windows/WindowsUpdateGate.cs)
is a per-user named event for one executable path. Multiple diagnostic windows
can hold it together. An update requires exclusive creation, and its helper
keeps a handle through launch confirmation or rollback. A conflict keeps the
verified download and asks the user to close diagnostics and retry. The
gate disappears when the last handle closes.

Before staging and again before the parent commits the handoff, Windows checks
the three installation targets for sharing conflicts. A reader can allow a
backup copy while denying replacement. The probe checks read and delete access
for the running executable, and delete access alone for existing documents.
It closes each handle immediately and never enumerates processes. A conflict
at either check or a lock while backing up the executable keeps the app
running and the ZIP available for a manual retry. Another reader sharing
read and delete access can look like the running bundle itself. Such readers
and locks acquired after the check can still require retries or rollback.

[`UpdateService`](../src/StellaTide/Application/Updates/UpdateService.cs) owns the state shared
by Settings, the taskbar and the tray. Closing Settings leaves a requested download running.
The default startup check runs once. Download and restart each require a separate user action.
An available update keeps its primary action and offers a separate recheck.
Manual installation links to the verified Windows version on the project's
GitHub repository, falling back to its release list without a verified version.
The update path uses no Codex session or credentials.

Both hosts select their own channel and construct the expected filename and
URL. [GitHubReleaseMetadata](../src/StellaTide.Core/Infrastructure/Updates/GitHubReleaseMetadata.cs)
requires one matching uploaded asset with a bounded length, exact URL and
SHA-256 digest. It also reads the bilingual notes and defines the allowed
asset redirect hosts and path prefix. Credentials remain with each host.

- `IUpdateSource` supplies the release descriptor and a disposable, verified ZIP.
  `GitHubUpdateSource` selects the stable Windows x64 asset from the project's latest
  public release. `UpdatePackageDownloader` restricts redirects and checks the size
  and SHA-256 before making the file available. Another source can implement the same
  contract and its own URL policy without changing the UI or installer.
- `GitHubUpdateSource` reads the [two change lists](RELEASING.md#write-the-release-notes)
  from the same release response. `UpdateCardViewModel` selects English or
  Simplified Chinese on each refresh. A missing, duplicate or malformed
  section hides the notes for that language without affecting the package.
- `IPersonalUpdateSource` extends `IUpdateSource` for authenticated version checks.
  GitHub checks default to anonymous. In personal mode, `GitHubUpdateSource` adds
  the token only to the request for `/repos/XingHaiHuShen/StellaTide/releases/latest`
  on `api.github.com`. Package downloads and redirects carry no token.
- `UpdateService` verifies a new token before replacing the saved one.
  `IUpdateTokenStore` persists the channel preference and token in
  `update-token.bin`. Windows DPAPI encrypts the token for `CurrentUser`.
  If the saved token is invalid, unreadable or unverified, the service reports
  the reason and tries one anonymous check, preserving the preference. Rate
  limits do not trigger retries.
- `IUpdateInstaller` owns the platform-specific handoff. `WindowsUpdateInstaller`
  checks the digest again, extracts only the three packaged files and verifies the
  executable's architecture, product and version. The backup copy of the running
  executable acts as the helper. Both ends check process identity over a same-user
  pipe. The helper waits for normal exit, verifies the staged files, then replaces
  the executable last and waits for the new app's startup signal. A failed launch
  triggers a rollback attempt. Settings and Bridge remain outside the package.

## Dependency direction

- Domain types do not depend on WPF, WinForms, process APIs, or JSON.
- Application defines source contracts and coordinates refreshes without WPF dependencies.
- Infrastructure implements provider ports and owns OS, storage and external-process details.
- Views present application state. Today `MainWindow` also wires settings events
  to stores and Windows services. Keep protocol parsing and storage implementations
  in Infrastructure. If a settings change needs new coordination, first look for
  a focused controller such as `RateLimitResetController`.

## Reliability decisions

- Transport and worker shutdown use `ConfigureAwait(false)` to avoid waiting
  for the WPF dispatcher during cleanup.
- Failed app-server startup is disposed before a later refresh reconnects.
- Optional token-activity failures affect only that section. Quota monitoring continues.
- `UsageMonitor` schedules a read at each general quota deadline. If the server still
  returns the same deadline, two more checks are possible at +5 and +20 seconds.
  Overlapping deadlines share a request. A new snapshot replaces the schedule.
- Usage preview mode supplies synthetic quota and reset credits, simulates redemption
  and leaves the token feed empty. It never starts the account or local token workers.
- Redemption writes its idempotency key before contacting Codex, preserves it across app
  restarts after an uncertain response, and removes it only after a definitive outcome.
  Before creating a new key, StellaTide checks for a conflicting pending reset in Codex
  Usage Widget. It leaves the older application's records untouched.
- After a definitive redemption result, the next quota request waits for any
  in-progress read to finish. The view shows the credits in the latest successful
  response, which may still lag behind the redemption.
- A semaphore prevents concurrent refreshes and a mutex prevents duplicate apps.
- Hook setup compares the reviewed configuration with the file on disk before writing.
  Users grant trust through `/hooks` in Codex. The widget can read trust status and
  open the interactive CLI.
- Local diagnostics retain failure categories and exception types. Raw CLI output,
  exception messages and stack traces stay out of new log entries.
- Publish trimming is disabled because WPF is not a safe trimming boundary.

## Session activity and unread results

[`CodexActivityMonitor`](../src/StellaTide.Core/Application/CodexActivityMonitor.cs)
tracks one current turn per session. `Sessions` drives the dots. `IsActive` is true
when at least one visible session is running, waiting or uncertain.

| Observation | Visible state | What changes it |
| --- | --- | --- |
| Live start or confirmed progress | Running | A wait, missing evidence or a terminal event |
| Unconfirmed start or failed status check | Uncertain | Fresh evidence can restore running. Repeated unloaded results can hide an uncorroborated start during backoff. |
| Pending request | Approval, then question | A matching settlement clears that wait. Any remaining question stays visible. |
| Stop, interrupt or current session end | Hidden during confirmation | Check the exact turn for up to eight seconds. An interruption or expired check leaves no reminder. |
| Observed, verified completion or failure awaiting review | Completed or failed | A matching read or newer turn clears the reminder. The result alone leaves `IsActive` false. |

The taskbar and menu bar share [one pattern](../src/StellaTide.Core/Views/Controls/TaskbarActivityLayout.cs).
Progress within the same visible state advances the tracked turn without
rebuilding the displayed list. AppKit reuses the sorted list for its icon.
Windows watches foreground and location changes only in taskbar mode,
including when a fullscreen app temporarily hides the label.
One approval and one question come first when present, followed by other
non-running states and then running sessions. Above 25 the total includes
unread results. The Windows panel reserves space for distinct states before
filling its six slots. Hovering over `+N` reveals the rest. Clicking the
top-left group or activating it from the keyboard opens all tracked rows
in the same popup. Closing the popup cancels its title request and drops
its metadata. On Mac, the
[status image](../src/StellaTide.Mac/Views/MenuActivityIcon.cs) takes the
place of the brand icon only while sessions are visible. It respects Reduce
Motion. The [list](../src/StellaTide.Mac/Views/MacSessionList.cs) follows
the pattern order in pages of up to six. Layout determines how many rows
fit before requesting existing names for the visible rows. Leaving or
resizing the page cancels outdated reads and drops their names.
The menu bar tooltip contains counts and states only alongside quota.

### From a hook to a result

1. **Receive.** On Windows, Codex invokes a small hook script without starting WPF.
   Both PowerShell handlers read the redirected input stream as UTF-8. A
   legacy console code page can consume a JSON escape after a multibyte
   character. The previous commands are recognized for a reviewed upgrade
   in their existing slots. Only the new definitions count toward trust. The
   current-user pipe `StellaTide.Activity.v1` accepts parallel clients, bounds
   each read and processes accepted events in order. The four lifecycle hooks
   also keep the last event per session in `activity-state`. Under the session
   mutex the hook checks turn and timestamp order, writes a sibling file,
   then replaces the old record atomically. A busy file is left alone.
   The reader backs off repeated invalid records from one to 30 seconds
   and rechecks any changed length or modification time on the next poll.
   On Mac, the
   installed executable handles `--activity-hook` and `--activity-permission`
   before AppKit. A short-lived [Unix socket](../src/StellaTide.Mac/Infrastructure/MacActivitySignals.cs)
   carries event type, thread ID, optional turn ID and time. A permission
   request writes nothing to stdout. There is no Mac hook event file. Duplicate events
   are safe. A new turn replaces the previous one and late replies for the old
   turn are ignored.
2. **Recover.** With the lifecycle hooks trusted and enabled, `LocalActivityRecovery`
   checks bounded tails of local session logs for missed starts, progress and
   stops. The first scan records file names, lengths and creation times for
   logs older than the ten-minute window without opening them. A growing
   file with a stale write time still qualifies. After validating the header,
   read from the observed boundary within the normal per-file and scan
   budgets. A locked file or exhausted budget leaves the change pending.
   Windows pauses the reader with its cursor intact during a temporary
   trust failure, including a sharing lock on either configuration file
   or a failed lifecycle query while the permission hook is absent. An
   internal five-second timeout also starts the 15-second pause. A
   configuration change permits an earlier check and invalidates a pending
   positive result. Explicit runtime disablement or withdrawal of trust
   resets the cursor. Hook changes preserve third-party group and handler
   positions or stop before writing.
   Mac stops monitoring until it can confirm all five hooks.
   After explicit disablement recovery resumes from a new baseline.
   A newer historical end can retire an older reminder without
   replaying past notifications.
3. **Show waits.** `PermissionRequest` is a live signal only. The hook never
   approves a command. It carries no tool ID, so a single parallel tool
   finishing cannot clear the approval. The reader waits for a matching
   batch boundary. `LocalQuestionState` pairs question and reply markers
   in memory. An asynchronous `accepted` confirms delivery only. These checks
   run independently of the Token Activity plugin.
4. **Verify the end.** A matching stop, interrupt or current session end hides
   the running dot. The monitor checks `thread/turns/list` with items omitted,
   requiring an exact turn ID, terminal status and positive completion timestamp.
   A recent stop can also trigger verification after a missed start. A separate
   app-server can report a running turn as `interrupted` without a `completedAt`.
   For that case the reader checks the descending pages up to the exact turn.
   A different turn listed before it in the same session must have a strictly
   later `startedAt` in Unix seconds. The outcome stays unknown. This evidence
   can retire a saved Windows hook start without a reminder only while it has
   no live confirmation, pending stop, approval or unanswered question.
   Recovery from the log alone keeps the usual checks.
   For both verified endings and superseded starts, the Windows pipe source
   acknowledges the saved start only if its identity and timestamp still match.

[TrackedTurn](../src/StellaTide.Core/Application/TrackedTurn.cs) applies one
observation at a time. A temporary backoff hides an unresolved turn without
losing the fact that it was observed. [ActivityStopHistory](../src/StellaTide.Core/Application/ActivityStopHistory.cs)
remembers the last eight ended turn IDs per session, including outstanding
checks for stops without a start. It keeps the current result in place until
a strictly later end is confirmed. Arrival order and a more precise hook time
cannot break a tie in Codex's whole-second timestamps. A start cancels older
checks and leaves a later stop eligible for verification. When an earlier
turn is still active, retain the verified later reply only within its original
eight-second deadline and re-evaluate it as the earlier turn settles.
An unmatched historical stop can skip projecting the session list when
there is no Bridge wait. Verification and recovery still run.
If a later turn C supersedes a verified end B, B can still
retire an older reminder A without creating a second reminder. The monitor
owns the clock, serialization, receipts and delivery.

### Clearing a reminder

An observed completion or failure can leave a green or red dot. The eight-second
confirmation window has no effect on the lifetime of that dot. `SessionEnd`,
opening the panel, hovering over a dot and viewing the session list all leave
a pending reminder intact.

`IActivityReminderStore` saves at most one pending outcome per session in
`activity-reminders.json`. Restart preserves the result time. The monitor
rechecks saved outcomes before displaying them and retains unresolved results.
Apply each receipt only to the same tracked turn. Publish at most one final
list per read-state response. Live hook and Bridge events keep their own
immediate publication paths.
If the file is temporarily unreadable, defer writes and merge on a normal
poll once access returns. Retry failed saves with the latest state on normal
polls and clean shutdown. A lock that outlives the process can prevent new
results from being saved. A different turn's live Bridge wait can take display
priority without deleting the saved result.

[`CodexReadStateReader`](../src/StellaTide.Core/Infrastructure/Codex/CodexReadStateReader.cs)
requires a `thread/list` response with a `readStates` object. A listed thread
without a receipt stays unresolved. Only an ID absent from both the receipts
and the thread list qualifies for the attached-chat fallback. All extra
`thread/read` calls share a one-second budget and set `includeTurns: false`.
Each reader processes all ordinary batches before the optional lookups.
If time runs out partway through a later query, that query gets the first
attempt next time. If one query consumes the entire budget alone, the next
chat goes first. Receipts and on-demand titles keep independent positions.
The widget verifies the attachment and exact ID, uses the side chat's own
`readState` and looks up its own title on demand. In either path Codex must
return a revision and `firstUnread: null` to clear the reminder.
On Windows a matching Bridge receipt also clears it. If neither is available, a newer turn
in the same session supersedes it. A delayed reply cannot dismiss a newer result.

See [activity recovery](ACTIVITY_DOTS.md#runtime-behavior-and-recovery) for
timing, event names and limits.

### Optional Claudian integration

[StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) observes Claudian's
persistent Codex main chats and their active temporary side chats. For main chats its
[adapter](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/src/claudian.js)
checks focus, visibility of the message container and the latest settled reply
in the model. Loading existing history alone never counts as a visit. A restored
success can match its native assistant ID even if the local turn was renumbered.
A failure needs the observed live binding. These checks establish a visit to the
chat, without measuring how much of the reply the user read.

For a temporary fork, Bridge matches the parent and checkpoint, response scope
and a single live ephemeral Codex session. [Side chat activity](../src/StellaTide.Core/Application/BridgeSideChat.cs)
is keyed by the native fork thread and turn. The heartbeat can take over an
unverified hook and cancel its outstanding completion lookup. A hook Stop alone
cannot overrule a still-live fork. Confirmed ordinary turns and results are protected.
Withdrawal or expiry retires only a matching saved hook Start with the same
timestamp. A side chat produces no outcome, saved reminder or read receipt.

Bridge checks capabilities as needed. A detached view or a restored chat
without a live snapshot can be normal. A missing interface suspends the
affected observation. Other chats can keep working, and the title pipe can
recover independently of receipts. [Settings](https://github.com/XingHaiHuShen/StellaTide-Bridge#troubleshooting)
reports the feature and interface, without chat data or raw errors.
A healthy connection covers the interfaces checked so far. It does not
establish that the widget is running or that a specific reply was seen.

Since 0.3.0 Bridge issues no Codex requests. [Claudian 2.3.59](https://github.com/YishenTu/claudian/pull/2417)
independently attempts a revision-guarded read update for the latest successful
reply and preserves manual unread marks. The desktop sidebar can lag behind
across separate app-server processes.

### Bridge protocol

The file and pipe protocols each use version 1. The Windows app, Bridge and
Claudian [ship independently](DECISIONS.md#d11-distribute-bridge-independently). Both processes run as the same
Windows user. Hashes below use UTF-8 input and lowercase hexadecimal SHA-256.

**Snapshots.** [The plugin](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/src/transport.js)
atomically replaces `bridge-v1/<vaultId>.json` under the widget's data directory.
The vault key uses the first 16 hex characters of the hash of the Obsidian app ID
or vault path. [The reader](../src/StellaTide/Infrastructure/Settings/ActivityBridgeReader.cs)
considers up to 32 files of at most 64 KiB each. A file can outlive its writer.
It reuses the merged snapshot until a source changes, a wait or approval
settlement expires, or the clock moves back. Every poll still checks file
metadata and rejects snapshots too far in the future.

| Field | Meaning |
| --- | --- |
| `version`, `updatedAt` | Schema number `1` and Unix time in milliseconds. Snapshots over one second in the future are ignored. |
| `receipts` | Up to 256 digests of `threadId + LF + turnId + LF + outcome`, where outcome is `completed` or `failed`. A receipt survives restarts until evicted or removed. |
| `waits` | Up to 64 entries with native `threadId`, `turnId`, `approval`, `question` and optional `approvalEndedAt`, `sideChat`, `actionRequired`. Nonempty snapshots refresh about every two seconds. At eight seconds the reader ignores stale activity and still accepts receipts. |

Bridge 0.5.0 and Windows 2.1.4 use `sideChat: true` even while a fork has
no pending request. A matching permission hook takes priority over an explicit
question, then `actionRequired: true` gives a generic cyan prompt. For overlapping
requests the writer can carry the last instant before any remaining request was
present in `approvalEndedAt`. This time may predate the eight-second window
only if the current request still attests to it. It cannot renew a heartbeat.
Older readers ignore the new flags. An older writer supplies no live forks.

**Titles on demand.** For confirmed Claudian threads, [the widget](../src/StellaTide/Infrastructure/Settings/BridgeSessionMetadataReader.cs)
queries [each vault](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/src/titles.js) over
`StellaTide.Titles.v1.<vaultId>` with a 500 ms budget per vault per batch.
One connection carries one request and reply. Each frame starts with a
four-byte little-endian byte count followed by UTF-8 JSON. The request
`{nonce, keys}` holds up to 100 hashes of `nonce + LF + threadId` using a fresh
nonce per batch. The response contains `[key, title]` pairs. Payload limits are
8 KiB outbound from the widget and 64 KiB on return.

A unique tab label wins over a saved Claudian title. Main chats fall back
to the Codex name or session number. Live side chats use their own key to
request the parent's label or saved name directly from Bridge. The child
number remains visible even when the name is unavailable. Titles stay out of
snapshots. Closing the popup releases them and cancels the optional lookup
without interrupting activity checks.

## Test boundaries

| Change | Where to test it |
| --- | --- |
| Data sources | [Preferences](../tests/StellaTide.Core.Tests/SourcePreferencesTests.cs), [Windows lifecycle](../tests/StellaTide.Tests/WindowsSourceTests.cs), [Mac lifecycle](../tests/StellaTide.Mac.Tests/MacSourceTests.cs), [CLI](../tests/StellaTide.Core.Tests/AntigravityUsageProviderTests.cs), [parsing](../tests/StellaTide.Core.Tests/AntigravityQuotaParserTests.cs), [scheduling](../tests/StellaTide.Core.Tests/AntigravityMonitorTests.cs) and [display](../tests/StellaTide.Core.Tests/AntigravityDisplayTests.cs) |
| General and screen changes | [Windows settings](../tests/StellaTide.Tests/TaskbarSettingsMenuTests.cs), [quota fallback](../tests/StellaTide.Tests/UsagePresenterTests.cs), [Windows placement](../tests/StellaTide.Tests/WidgetPageLayoutTests.cs), [Mac settings](../tests/StellaTide.Mac.Tests/GeneralSettingsTests.cs), [login items](../tests/StellaTide.Mac.Tests/MacLoginItemTests.cs), [localization](../tests/StellaTide.Mac.Tests/MacLocalizationTests.cs) and [viewport](../tests/StellaTide.Mac.Tests/PanelViewportTests.cs) |
| Mac update handoff | [Location and recovery](../tests/StellaTide.Mac.Tests/MacUpdateInstallerTests.cs), [single instance](../tests/StellaTide.Mac.Tests/MacMenuInstanceTests.cs), [readiness](../tests/StellaTide.Mac.Tests/MacRelaunchTests.cs) and [signed startup](../tests/mac_preview_startup.py) |
| Session plugin | [Windows lifecycle](../tests/StellaTide.Tests/WindowsSessionActivityPluginTests.cs), [Mac lifecycle](../tests/StellaTide.Mac.Tests/MacActivityControllerTests.cs), [out-of-order stops](../tests/StellaTide.Core.Tests/ActivityReconciliationTests.cs) and [reminder recovery](../tests/StellaTide.Core.Tests/ActivityReminderRecoveryTests.cs) |
| Quota, refresh timing or reset safety | [Usage monitor](../tests/StellaTide.Core.Tests/UsageMonitorTests.cs), [deadline checks](../tests/StellaTide.Tests/UsageResetRefreshTests.cs) and [redemption](../tests/StellaTide.Core.Tests/RateLimitResetUseCaseTests.cs) |
| Plugins | [Catalog](../tests/StellaTide.Core.Tests/PluginCatalogTests.cs), [shared feeds](../tests/StellaTide.Core.Tests/DataFeedTests.cs), [WPF sections](../tests/StellaTide.Tests/DetailedPluginChecks.cs), [Mac overview](../tests/StellaTide.Mac.Tests/QuotaPanelTests.cs) and [Mac Token Activity](../tests/StellaTide.Mac.Tests/TokenPanelTests.cs) |
| Read-only credits and limits | [Projection](../tests/StellaTide.Core.Tests/CreditDetailsTests.cs), [Mac CLI](../tests/StellaTide.Mac.Tests/MacUsageProviderTests.cs), [layout and navigation](../tests/StellaTide.Mac.Tests/CreditPanelTests.cs) and [AppKit](../tests/StellaTide.Mac.Tests/NativeCreditsChecks.cs) |
| Automatic resets | [Timer and consent](../tests/StellaTide.Core.Tests/AutoResetServiceTests.cs), [journal](../tests/StellaTide.Core.Tests/ResetAttemptJournalTests.cs) and [Windows persistence](../tests/StellaTide.Tests/RateLimitResetAttemptPersistenceTests.cs) |
| Mac resets | [Selection](../tests/StellaTide.Core.Tests/ResetCreditSelectionTests.cs), [manual](../tests/StellaTide.Mac.Tests/MacManualResetTests.cs), [automatic](../tests/StellaTide.Mac.Tests/MacAutomaticResetTests.cs), [connection](../tests/StellaTide.Mac.Tests/MacResetSessionTests.cs) and [file access](../tests/StellaTide.Mac.Tests/MacResetFilesTests.cs) |
| Software updates | [Update flow](../tests/StellaTide.Tests/UpdateServiceTests.cs), [GitHub source](../tests/StellaTide.Tests/GitHubUpdateSourceTests.cs) and [installer](../tests/StellaTide.Tests/WindowsUpdateInstallerTests.cs) |
| Token history and caching | [Scheduling](../tests/StellaTide.Core.Tests/TokenActivityMonitorTests.cs), [indexing](../tests/StellaTide.Core.Tests/LocalTokenIndexTests.cs), [calendar](../tests/StellaTide.Core.Tests/TokenActivityPresentationTests.cs), [Windows files](../tests/StellaTide.Tests/LocalTokenUsageSourceTests.cs) and [cache](../tests/StellaTide.Tests/LocalTokenUsageCacheTests.cs), [Mac files](../tests/StellaTide.Mac.Tests/MacLocalTokenUsageSourceTests.cs) and [account reads](../tests/StellaTide.Mac.Tests/MacAccountTokenSourceTests.cs) |
| Token sources and analysis | [Source isolation](../tests/StellaTide.Core.Tests/TokenSourceProfileTests.cs), [totals and presentation](../tests/StellaTide.Core.Tests/UsageAnalysisTests.cs), [Codex records](../tests/StellaTide.Core.Tests/CodexUsageAnalysisIndexTests.cs), [Antigravity lifecycle](../tests/StellaTide.Core.Tests/AntigravityTokenMonitorTests.cs), [transcripts](../tests/StellaTide.Core.Tests/AntigravityTranscriptReaderTests.cs) and [native panel layout](../tests/StellaTide.Mac.Tests/UsageAnalysisPanelTests.cs) |
| Shared activity | [Session transitions](../tests/StellaTide.Core.Tests/CodexActivityMonitorTests.cs), [dot patterns](../tests/StellaTide.Core.Tests/TaskbarActivityLayoutTests.cs) and [receipts](../tests/StellaTide.Core.Tests/CodexReadStateReaderTests.cs) |
| Mac activity | [Hook setup and lifetime](../tests/StellaTide.Mac.Tests/MacActivityControllerTests.cs), [Unix sockets](../tests/StellaTide.Mac.Tests/MacActivitySignalsTests.cs) and [visible titles](../tests/StellaTide.Mac.Tests/ActivityPanelTests.cs) |
| Windows Bridge input | [Snapshots](../tests/StellaTide.Tests/ActivityBridgeReaderTests.cs) and [title lookups](../tests/StellaTide.Tests/BridgeSessionMetadataReaderTests.cs) |
| Obsidian companion | [Node.js tests](https://github.com/XingHaiHuShen/StellaTide-Bridge/tree/main/tests) exercise the Claudian adapter, local receipts, connection status, title matching and transport with fixtures. |

For a change to the shared file format or title protocol, run both suites.
The [maintenance checklist](MAINTENANCE.md#validation-and-maintenance) covers
the commands and checks that need a live Windows or Obsidian session.

## Extending the app

The [data feed tests](../tests/StellaTide.Core.Tests/DataFeedTests.cs) and
[WPF plugin checks](../tests/StellaTide.Tests/DetailedPluginChecks.cs) use a simulated
temperature sensor to exercise the plugin contracts with data unrelated to Codex.
To add a similar built-in plugin, follow these steps.

1. Define the reading type and implement `IDataSource<Temperature>`. Let `Start` schedule
   work, `RequestRefresh` wake the worker and `DisposeAsync` cancel and await it. Keep
   device access in Infrastructure and publish only the readings the UI needs.
   Source shutdown must finish without the UI dispatcher. Use `ConfigureAwait(false)`
   on asynchronous worker and cleanup operations.
2. In the host, construct a `DataFeed<Temperature>` with a factory for a fresh
   source per run, a main-thread callback and an error reporter. Share one feed
   across consumers. Reuse a shell-published feed for readings already available.
3. Give the shared `PluginOption` an unused power-of-two ID and a title key in
   both resource files. Register it where supported. Windows uses a
   `DetailedPluginDefinition` and `PluginSection.Bind` in `BuiltInPlugins`.
   Mac connects the registration and subscription in `MacPanelPlugins` and
   adds its native presentation to `PanelLayout`. Test disable, re-enable,
   refresh and exit. A new sensor needs no fields in `UsageSnapshot`.

For existing features, follow these boundaries.

- Implement `IUsageProvider` for quota reads and `IAccountTokenSource` for account token statistics.
- For another [token source](#token-sources), declare its supported modules
  in `PluginOption`, add a source profile, implement
  `ReadLocalTokens` with source-specific validation and counting rules, then
  bind that reader to the source lifetime in each host. For local-only
  history, use `LocalTokenFeed` to serialize starts and stops. Reuse the two module
  flags, monitor, calendar and analysis presentation. Test each flag combination,
  mismatched source IDs and cancellation. A source without a verified price
  can still report counts and leave money unknown.
- Add new Codex payload variants to the parser for that endpoint with fixture-based tests.
- Keep reusable presentation state in `Views/ViewModels` and focused visual sections in
  `Views/Controls`.
- Keep Win32 calls under `Infrastructure/Windows` and UI rendering under `Views`.
- Extend user preferences through the embedded Settings page. Keep appearance application in
  `AppThemeController` instead of placing theme decisions in individual views.
- Avoid placing persistence, process management, or protocol parsing in code-behind.
