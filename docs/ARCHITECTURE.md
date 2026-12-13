# StellaTide architecture

The solution uses explicit composition in `App.xaml.cs` and keeps framework,
application, domain, and infrastructure responsibilities separate without a
dependency-injection package. The solution, project paths and namespaces use
`StellaTide`. The Windows executable is `StellaTide.exe`.

## Project layout

```text
src/StellaTide/
├── Application/             Refresh scheduling, activity state and use cases
│   └── Plugins/             Typed sources, subscriptions and plugin selection
├── Domain/                  Rate-limit, credit, spend-control and activity models
├── Infrastructure/
│   ├── Codex/               App-server integration plus lifecycle-hook parsing and local IPC
│   ├── Logging/             Local file diagnostics
│   ├── Settings/            Persistent preferences and pending reset attempts
│   └── Windows/             Tray icon and taskbar Win32 integration
└── Views/                   WPF shell, presentation models and controllers
    └── Controls/            Built-in plugin catalog, section views and settings
tests/StellaTide.Tests/      Source, lifecycle, presentation and persistence tests
```

## Startup and data ownership

`Program` handles activity-hook commands before WPF startup. A launch from a temporary
ZIP location copies the executable and embedded license to
`%LOCALAPPDATA%\StellaTide\app\<version>` and relaunches there. On first normal launch,
`LegacyPreferenceMigration` fills missing preferences from the eight supported settings
in `%LOCALAPPDATA%\CodexUsageWidget`. `App` acquires StellaTide's single-instance mutex
and wires the following independent paths.

| Data | Lifetime and consumers |
| --- | --- |
| Quota | `UsagePresenter` owns `UsageMonitor`, which schedules reads through `IUsageProvider`. `CodexUsageProvider` reads limits and listens for quota notifications. The presenter publishes a `UsageWidgetViewModel` to the shell and both quota plugins. The compact view, taskbar and tray keep updating even with all detail plugins off. |
| Token Activity | `TokenActivityMonitor` reads local counts through `LocalTokenUsageSource.ReadRecent` every five seconds. Startup, a change of local date or a manual refresh wakes the account worker. Each request creates and disposes its own `IAccountTokenSource` and app-server session. The monitor combines 28 days of readings, preferring the account total for each date and using local data for missing dates. |
| Activity dots | `CodexActivityMonitor` combines signals from the current-user-only `StellaTide.Activity.v1` pipe with missed events from `LocalActivityRecovery`. The panel and taskbar consume the same session snapshot. `TaskbarActivityLayout` positions up to 25 dots and orders special states ahead of running sessions. |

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
  Further subscribers share that run and receive its latest reading.
- **Refresh.** The shell requests a quota refresh and the catalog visits each distinct
  feed once. Only subscribed, factory-backed feeds request work. Workers post results
  to the WPF dispatcher. Language changes can replay the current readings locally.
  If a section fails to project a reading, it clears its previous content while the
  other sections keep receiving updates.
- **Disable.** The view unsubscribes, removes the controls, clears their binding
  contexts and disposes controls implementing `IDisposable`. When the last subscriber
  leaves an optional feed, the feed clears its cached value and disposes the source.
  A quick re-enable waits for shutdown to finish. Queued results from the old run are
  ignored. Switching layouts or hiding the panel keeps enabled plugins subscribed.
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
tab contains About, hook setup and StellaTide's Windows startup setting.

## Dependency direction

- Domain types do not depend on WPF, WinForms, process APIs, or JSON.
- Application defines source contracts and coordinates refreshes without WPF dependencies.
- Infrastructure implements provider ports and owns OS, storage and external-process details.
- Views consume application/domain state and do not parse protocol payloads.

## Reliability decisions

- All transport awaits use `ConfigureAwait(false)` so shutdown cannot deadlock the
  WPF UI thread.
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
- Activity hook IPC is bounded and local to the current Windows user. The hook path does not
  depend on the release extraction directory and does not start WPF. Accepted clients are
  consumed in order with a per-client read timeout. If a writer disconnects before
  accept, the reader checks the buffered frame once. Separate pipe instances keep parallel
  Codex sessions connectable. Duplicate events are idempotent, a new turn replaces an orphaned
  turn in the same session, late completion for the replaced turn is ignored, and session end
  removes only that session.
- UI hook setup reuses the same compare-before-write configuration plan as the CLI flow.
  Codex remains the owner of hook trust; the widget only reads trust state and opens the
  interactive CLI for the user's explicit `/hooks` approval.
- The pipe source recovers minimal state files and acknowledges an exact start under
  the bridge mutex after confirmed completion. With trusted hooks, `LocalActivityEventReader`
  also checks bounded tails of local session logs for missed lifecycle events.
  `LocalQuestionMarker` reads the question and receipt envelopes. Each cursor's
  `LocalQuestionState` holds bounded call IDs and pending bits for its turn in memory.
  Only the presence of outstanding questions reaches the monitor. Approval takes
  priority over questions from either the log or Bridge. This reader is independent
  of Token Activity.
  The monitor checks tracked turns through `thread/turns/list` with items omitted.
  A matching `inProgress` or a fresh task event restores uncertain activity. A terminal
  outcome requires an exact turn ID and a positive completion timestamp. On hover,
  `CodexSessionMetadataReader` requests just the indicated thread IDs and extracts
  existing titles and recognized client origins. For confirmed Claudian threads,
  `BridgeSessionMetadataReader` requests current titles over local Windows named
  pipes using a fresh nonce and per-thread digests. A unique matching name takes
  priority over the Codex name. The popup discards the response on close and uses
  stable local session numbers when metadata is unavailable.
  Cancelling this optional request leaves other requests on the activity connection intact.
  The monitor saves pending outcomes through `IActivityReminderStore`. It checks their
  local read receipts in batches and discards late replies for replaced turns.
  `PermissionRequest` is an independent live signal. It never supplies a decision.
  The optional `ActivityBridgeReader` reads bounded local snapshots from
  [StellaTide Bridge](../integrations/obsidian/README.md). The monitor overlays
  live interactions for an exact turn and matches outcome-specific read receipts
  before displaying or restoring result reminders. These snapshots flow only
  from the companion to the widget and never include titles. The widget does
  not change the provider's read position.
  The Obsidian companion separately supports native read sync, enabled by default.
  It binds a fresh visible visit to the current Claudian connection, checks the
  unread range and makes one revision-guarded update through the local app-server.
  Persisted receipts never authorize a write.
  See [the reliability notes](LOCAL_FIXES.md) for delivery recovery and stale-data behavior.
- Unhandled exceptions and CLI diagnostics are recorded locally for support.
- Publish trimming is disabled because WPF is not a safe trimming boundary.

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
