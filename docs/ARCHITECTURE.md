# StellaTide architecture

[`App.xaml.cs`](../src/StellaTide/App.xaml.cs) connects the WPF shell to three
independent monitors. The widget owns its display, preferences and recovery data.
The local Codex CLI owns sign-in and account requests. The optional Obsidian
companion runs in a separate process.

## System overview

The upper group shows the layers inside the widget. The bottom row shows
which processes and files the Infrastructure layer connects to. Application
defines the interfaces that Infrastructure implements.

```mermaid
flowchart TB
    subgraph widget["StellaTide.exe"]
        app["Application<br/>Monitors and feeds"]
        views["Views<br/>Panel, taskbar and tray"]
        infra["Infrastructure<br/>CLI, files and Windows"]
        domain["Domain<br/>Models and rules"]
        app <--> views
        app <--> infra
        app --> domain
    end
    infra --- cli["Codex app-server<br/>JSON-RPC"]
    infra --- hooks["Codex hooks<br/>Pipe and state files"]
    infra --- disk["Local storage<br/>Logs and settings"]
    infra --- bridge["StellaTide Bridge<br/>Obsidian plugin"]
    infra --- releases["GitHub Releases<br/>Version and Windows x64 package"]
```

Bridge supplies three kinds of data to the widget. Waits and receipts arrive
through local files. Title lookups use a separate pipe on hover. Claudian
handles Codex read status independently.

## Project layout

```text
src/StellaTide/
├── Application/             Refresh scheduling, activity state and use cases
│   ├── Plugins/             Typed sources, subscriptions and plugin selection
│   └── Updates/             Release checks, download state and installer handoff
├── Domain/                  Rate-limit, credit, spend-control and activity models
├── Infrastructure/
│   ├── Codex/               App-server integration plus lifecycle-hook parsing and local IPC
│   ├── Logging/             Local file diagnostics
│   ├── Settings/            Persistent preferences and pending reset attempts
│   ├── Updates/             GitHub release metadata and verified downloads
│   └── Windows/             Tray, taskbar integration and portable app replacement
└── Views/                   WPF shell, presentation models and controllers
    └── Controls/            Built-in plugin catalog, section views and settings
tests/StellaTide.Tests/      Source, lifecycle, presentation and persistence tests
integrations/obsidian/
├── stellatide-bridge/       Optional Obsidian plugin and Claudian adapter
└── tests/                   Node.js tests for the companion
```

## Startup and data ownership

`Program` handles activity hooks and the update helper before WPF startup. A launch from a temporary
ZIP location copies the executable and embedded license to
`%LOCALAPPDATA%\StellaTide\app\<version>` and relaunches there. On first normal launch,
`LegacyPreferenceMigration` fills missing preferences from the eight supported settings
in `%LOCALAPPDATA%\CodexUsageWidget`. `App` acquires StellaTide's single-instance mutex
and wires the following independent paths.

## Data flow

Each column follows one reading from its inputs to the UI. Only the middle
column starts and stops with a detail plugin.

```mermaid
flowchart TB
    quota["Rate limits and<br/>quota notifications"] --> usage["UsageMonitor"]
    usage --> presenter["UsagePresenter<br/>Quota feed"]
    presenter --> shell["Shell and both<br/>quota plugins"]

    counts["Account history<br/>and local counts"] --> token["TokenActivityMonitor"]
    token --> daily["28-day window<br/>Account first per date"]
    daily --> chart["Token Activity chart"]

    events["Hooks, logs, turn status<br/>and read receipts"] --> activity["CodexActivityMonitor"]
    activity --> sessions["Session states<br/>and unread results"]
    sessions --> dots["Panel and taskbar dots"]
```

| Data | Lifetime and consumers |
| --- | --- |
| Quota | `CodexUsageProvider` implements `IUsageProvider` using `account/rateLimits/read` and quota notifications. `UsagePresenter` publishes a `UsageWidgetViewModel` even with all detail plugins off. |
| Token Activity | `LocalTokenUsageSource.ReadRecent` checks local counts about every five seconds. Plugin startup, a local date change or manual refresh triggers `account/usage/read`. Each request creates and disposes its own `IAccountTokenSource` and app-server session. An account entry, including zero, wins for its date. Only missing dates use local counts. |
| Activity dots | `CodexActivityMonitor` reconciles hook events with local evidence and Codex metadata. The panel shows six sessions plus overflow. `TaskbarActivityLayout` positions up to 25 dots before switching to a count. Both include pending result reminders. |

`CodexRateLimitResetConsumer` borrows the quota session for confirmed resets.
`CodexActivityHookSetupService` shares the activity session with `CodexTurnCompletionReader` and `CodexReadStateReader`
to check hook trust without blocking quota reads. `RateLimitResetController`
owns the confirmation UI and keeps duplicate actions disabled even if the section is
recreated during a reset. `RateLimitResetUseCase` waits for a fresh quota read after
each definitive outcome. `ActivityHookSetupControl` presents hook status and the exact
proposed file changes for review. `CodexHomeDirectory` resolves `CODEX_HOME` (default
`~/.codex`) for hooks and local token history.

The quota and token readers each use a `CodexReadSession` to cancel and drain their own
requests before disposing their session. `CodexAppServerSession` manages connection
initialization and recovery. `JsonRpcConnection` owns the process and matches stdin/stdout
requests with replies. Endpoint-specific parsers convert payloads into domain records.

For an auto-detected npm installation, `CodexNpmLauncher` checks the Windows shim,
JavaScript launcher and matching package layout before starting the bundled binary
directly. A failed startup can retry through the original command before the first
application request. Explicit CLI paths and interactive hook setup keep their normal launcher.

`LocalTokenUsageCache` stores only complete local counts and validation metadata.
The reader matches the current Codex home, time zone and 28-day window, then checks
each log before reusing it. Growing logs use the Codex append-only convention and
sample the indexed prefix. A mismatch triggers a rescan of that file. Cache failure
leaves the in-memory reader operational. The hidden Token Activity view keeps the
latest model and refreshes the chart when visible again.

## Built-in plugins

Plugins are compiled into StellaTide and run in process. `BuiltInPlugins` registers each
plugin once with a stable ID, localized title and one or more sections. The same
`DetailedPluginCatalog` supplies the switches in Settings and the sections in
`DetailedUsageView`. For example, Credits & Limits controls both the account section
and the model-specific limits shown at the end of the list.

- **Enable.** The detail view creates each section and subscribes it to its typed
  `DataFeed<T>`. `PluginSection.Bind` projects each reading into the section's WPF
  data context. A null result hides the section while it waits for usable data.
- **Share.** A feed initialized with a value, such as the quota feed, keeps its latest
  reading even with no subscribers. A feed created with a source factory, such as
  Token Activity, starts one `IDataSource<T>` when the first subscriber arrives.
  Further subscribers share that run and receive its latest reading. When the
  selection changes, the view attaches new sections before detaching old ones.
  This keeps a shared source running across the handoff.
- **Refresh.** The shell requests a quota refresh and the catalog visits each distinct
  feed once. Only subscribed, factory-backed feeds request work. Workers post results
  to the WPF dispatcher. Language changes can replay the current readings locally.
  If a section fails to project a reading, it clears its previous content while the
  other sections keep receiving updates.
- **Disable.** The view unsubscribes, removes the controls, clears their binding
  contexts and disposes controls implementing `IDisposable`. When the last subscriber
  leaves an optional feed, the feed clears its cached value and disposes the source.
  A quick re-enable waits for shutdown to finish. Queued results from the old run are
  ignored. Disabling Token Activity stops both workers and retains its disk cache.
  Switching layouts or hiding the panel keeps enabled plugins subscribed.
- **Exit.** `MainWindow` detaches the detail view and its own quota subscription.
  `App` waits for the catalog's feeds, activity monitor and usage presenter to finish
  shutting down before releasing the single-instance lock.

`DetailedViewSectionsStore` preserves the existing decimal bit mask in
`detail-modules.txt`. In `PluginSelection`, each set bit disables one plugin.
Overview uses `1`, Credits & Limits uses `2`, and Token Activity uses `4`. A mask of `0`
enables all three. A mask of `7` disables those three while leaving a future plugin
with ID `8` enabled. Missing or invalid files default to `0`. Changing one switch
preserves unknown bits.

`AppThemeController` applies the saved theme and accent palette. `AppLanguageController`
updates localized bindings, and `TimeTextFormatter` formats user-visible times. The Run
tab contains About, hook setup, software updates and StellaTide's Windows startup setting.

## Expiring resets

[`AutoResetService`](../src/StellaTide/Application/AutoResetService.cs) listens to quota
snapshots independently of which sections are visible. It defaults to off. The Codex
adapter hashes the account identifier locally. Only accounts explicitly enabled in
Settings are eligible. A one-shot timer targets the last minute of the earliest eligible
card. A resume or clock change recalculates the deadline.

Manual confirmation and automatic checks reserve the same `RateLimitResetUseCase`
slot. An automatic attempt waits for a fresh quota read and checks the account,
specific card ID, reset type, validity window and general quota usage. A retry
keeps the original ID and idempotency key. Overlapping expiry windows are
guarded against a second redemption. An unresolved automatic request records
the account fingerprint and deadline alongside the pending key, so restarting
the app cannot switch the retry to a neighboring card.

## Software updates

[`UpdateService`](../src/StellaTide/Application/Updates/UpdateService.cs) owns the state shared
by Settings, the taskbar and the tray. Closing Settings leaves a requested download running.
The default startup check runs once. Download and restart each require a separate user action.
The update path uses no Codex session or credentials.

- `IUpdateSource` supplies the release descriptor and a disposable, verified ZIP.
  `GitHubUpdateSource` selects the stable Windows x64 asset from the project's latest
  public release. `UpdatePackageDownloader` restricts redirects and checks the size
  and SHA-256 before making the file available. Another source can implement the same
  contract and its own URL policy without changing the UI or installer.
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
- Views consume application/domain state and do not parse protocol payloads.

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
- Post-redemption refresh waits behind an active usage read instead of discarding the request,
  so the view cannot offer a consumed credit again from a stale snapshot.
- A semaphore prevents concurrent refreshes and a mutex prevents duplicate apps.
- Hook setup compares the reviewed configuration with the file on disk before writing.
  Users grant trust through `/hooks` in Codex. The widget can read trust status and
  open the interactive CLI.

- Unhandled exceptions and CLI diagnostics are recorded locally for support.
- Publish trimming is disabled because WPF is not a safe trimming boundary.

## Session activity and unread results

[`CodexActivityMonitor`](../src/StellaTide/Application/CodexActivityMonitor.cs)
tracks one current turn per session. `IsActive` tells the shell whether work is
still in progress. `Sessions` also includes confirmed results waiting for review.
For example, a green dot can remain visible when `IsActive` is false.

### From a hook to a result

1. **Receive.** Codex invokes a small hook script without starting WPF. The
   current-user pipe `StellaTide.Activity.v1` accepts parallel clients, bounds
   each read and processes accepted events in order. The four lifecycle hooks
   also keep the last event per session in `activity-state`. Duplicate events
   are safe. A new turn replaces the previous one and late replies for the old
   turn are ignored.
2. **Recover.** With the lifecycle hooks trusted and enabled, `LocalActivityRecovery`
   checks bounded tails of local session logs for missed starts, progress and
   stops. A recovered start can appear as unconfirmed until fresh progress or
   a matching `inProgress` result arrives. The monitor can retire an old reminder
   on evidence of a newer turn without replaying historical notifications.
3. **Show waits.** `PermissionRequest` is a live signal only. The hook never
   approves a command. `LocalQuestionState` pairs question and reply markers
   in memory. A pending approval takes priority over unanswered questions.
   These checks run independently of the Token Activity plugin.
4. **Verify the end.** A matching stop, interrupt or current session end hides
   the running dot. The monitor checks `thread/turns/list` with items omitted,
   requiring an exact turn ID, terminal status and positive completion timestamp.
   It allows up to eight seconds for the stop to be confirmed. An interruption
   or an inconclusive check produces no result reminder. On confirmation, the
   pipe source acknowledges a saved start only if its original identity and
   timestamp still match.

### Clearing a reminder

An observed completion or failure can leave a green or red dot. The eight-second
confirmation window has no effect on the lifetime of that dot. `SessionEnd`,
opening the panel and hovering over the dot all leave a pending reminder intact.

`IActivityReminderStore` saves at most one pending outcome per session in
`activity-reminders.json`. The monitor rechecks saved reminders at startup and
checks tracked thread IDs in batches. Codex hides attached side chats from
ordinary `thread/list` results. For a missing ID, `CodexThreadLookup` requests
`thread/read` with `includeTurns: false` and verifies the exact ID and attachment.
It uses the side chat's own `readState` for reminders and its own name on hover.
Both the listed and attached paths require a revision and `firstUnread: null`
to clear a reminder through Codex.
A matching Bridge receipt also clears it. If neither is available, a newer turn
in the same session supersedes it. A delayed reply cannot dismiss a newer result.

### Optional Claudian integration

- **Waits and receipts.** `ActivityBridgeReader` reads bounded snapshots from
  [StellaTide Bridge](../integrations/obsidian/README.md). A live wait can
  supply a missing session or update the matching turn. A receipt matches the
  thread, turn and outcome. The snapshots contain no conversation titles.
- **Hover.** `CodexSessionMetadataReader` requests the indicated threads and
  extracts existing names and recognized origins. For confirmed Claudian
  threads, `BridgeSessionMetadataReader` sends a fresh nonce and thread digests
  over local pipes. A unique custom tab label takes precedence over the saved
  Claudian title, then the Codex name and finally a local session number. Closing
  the popup releases the names. Cancelling the lookup leaves other activity
  requests intact.
- **Read status.** Bridge 0.3.0 issues no Codex requests. It checks the
  visible reply in the focused Obsidian window and requires a verified live
  session to confirm a failure. [Claudian 2.3.59](https://github.com/YishenTu/claudian/pull/2417)
  independently attempts a revision-guarded read update for the latest
  successful reply and preserves manual unread marks. The desktop sidebar
  can lag behind a successful update across separate app-server processes.

See [activity recovery](ACTIVITY_DOTS.md#runtime-behavior-and-recovery) for
timing, event names and limits.

## Test boundaries

| Change | Where to test it |
| --- | --- |
| Quota, refresh timing or reset safety | [Usage monitor](../tests/StellaTide.Tests/UsageMonitorTests.cs), [deadline checks](../tests/StellaTide.Tests/UsageResetRefreshTests.cs) and [redemption](../tests/StellaTide.Tests/RateLimitResetUseCaseTests.cs) |
| Automatic resets | [Timer and consent](../tests/StellaTide.Tests/AutoResetServiceTests.cs) and [pending attempts](../tests/StellaTide.Tests/RateLimitResetAttemptPersistenceTests.cs) |
| Software updates | [Update flow](../tests/StellaTide.Tests/UpdateServiceTests.cs), [GitHub source](../tests/StellaTide.Tests/GitHubUpdateSourceTests.cs) and [installer](../tests/StellaTide.Tests/WindowsUpdateInstallerTests.cs) |
| Token history and caching | [Worker scheduling](../tests/StellaTide.Tests/TokenActivityMonitorTests.cs), [log parsing](../tests/StellaTide.Tests/LocalTokenUsageSourceTests.cs) and [cache validation](../tests/StellaTide.Tests/LocalTokenUsageCacheTests.cs) |
| Windows activity and Bridge input | [Session transitions](../tests/StellaTide.Tests/CodexActivityMonitorTests.cs), [snapshots](../tests/StellaTide.Tests/ActivityBridgeReaderTests.cs) and [title lookups](../tests/StellaTide.Tests/BridgeSessionMetadataReaderTests.cs) |
| Obsidian companion | [Node.js tests](../integrations/obsidian/tests) exercise the Claudian adapter, local receipts, connection status, title matching and transport with fixtures. |

For a change to the shared file format or title protocol, run both suites.
The [maintenance checklist](LOCAL_FIXES.md#validation-and-maintenance) covers
the commands and checks that need a live Windows or Obsidian session.

## Extending the app

The [data feed tests](../tests/StellaTide.Tests/DataFeedTests.cs) and
[WPF plugin checks](../tests/StellaTide.Tests/DetailedPluginChecks.cs) use a simulated
temperature sensor to exercise the plugin contracts with data unrelated to Codex.
To add a similar built-in plugin, follow these steps.

1. Define the reading type and implement `IDataSource<Temperature>`. Let `Start` schedule
   work, `RequestRefresh` wake the worker and `DisposeAsync` cancel and await it. Keep
   device access in Infrastructure and publish only the readings the UI needs.
   Source shutdown must finish without the UI dispatcher. Use `ConfigureAwait(false)`
   on asynchronous worker and cleanup operations.
2. In `App.xaml.cs`, construct a `DataFeed<Temperature>` with a factory for a fresh
   source per run, the dispatcher callback and the error reporter. Share the same feed
   instance across sections that need the same readings.
3. In `BuiltInPlugins`, register a `DetailedPluginDefinition` with an unused power-of-two
   ID, a title key in both resource files and a `PluginSection.Bind` for the WPF view.
   Settings builds the switch from that registration. The source and its view can use
   their own data types without adding fields to `UsageSnapshot` or calling Codex.

For existing features, follow these boundaries.

- Implement `IUsageProvider` for quota reads and `IAccountTokenSource` for account token statistics.
- Add new Codex payload variants to the parser for that endpoint with fixture-based tests.
- Keep reusable presentation state in `Views/ViewModels` and focused visual sections in
  `Views/Controls`.
- Keep Win32 calls under `Infrastructure/Windows` and UI rendering under `Views`.
- Extend user preferences through the embedded Settings page. Keep appearance application in
  `AppThemeController` instead of placing theme decisions in individual views.
- Avoid placing persistence, process management, or protocol parsing in code-behind.
