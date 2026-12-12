# StellaTide architecture

The solution uses explicit composition in `App.xaml.cs` and keeps framework,
application, domain, and infrastructure responsibilities separate without a
dependency-injection package. The solution, project paths and namespaces retain
`CodexUsageWidget`. The Windows executable is `StellaTide.exe`.

## Project layout

```text
src/CodexUsageWidget/
├── Application/             Refresh orchestration, activity state and presentation formatting
├── Domain/                  Rate-limit, credit, spend-control and activity models
├── Infrastructure/
│   ├── Codex/               App-server integration plus lifecycle-hook parsing and local IPC
│   ├── Logging/             Local file diagnostics
│   ├── Settings/            Persistent preferences and pending reset attempts
│   └── Windows/             Tray icon and taskbar Win32 integration
└── Views/                   WPF shell, presentation models and focused controls
tests/CodexUsageWidget.Tests/ Unit tests for parsing, formatting and persistence
```

## Runtime flow

1. `Program` handles activity-hook commands before WPF startup. A launch from a temporary
   ZIP location copies the executable and embedded license to
   `%LOCALAPPDATA%\StellaTide\app\<version>` and relaunches there. On first normal launch,
   `LegacyPreferenceMigration` fills missing preferences from the eight supported settings
   in `%LOCALAPPDATA%\CodexUsageWidget`. `App` acquires StellaTide's own single-instance
   mutex and constructs the widget object graph.
2. `UsageMonitor` owns refresh scheduling, timeout handling and refresh coalescing.
3. `CodexUsageProvider` uses separate sessions for rate limits and account token activity.
   `TokenActivityMonitor` refreshes account and local token usage independently and publishes
   a daily chart that uses the account value wherever the account has a record.
4. `RateLimitResetUseCase` coordinates explicit redemption, normalizes failures for the view,
   and waits for a fresh usage read after every definitive outcome.
5. `CodexRateLimitResetConsumer` owns the app-server request while
   `RateLimitResetAttemptStore` durably keeps one idempotency key for retries until the server
   returns a definitive outcome.
6. `CodexAppServerSession` owns initialized app-server connection lifetime.
7. `JsonRpcConnection` owns stdin/stdout request correlation and process lifetime.
8. Endpoint-specific parsers convert Codex payloads into domain records.
9. A path-independent PowerShell hook bridge forwards minimal lifecycle signals to
   `CodexActivityPipeSignalSource` over the current-user-only `StellaTide.Activity.v1` pipe.
   `CodexActivityMonitor` owns one active turn per session and emits only final boolean
   transitions.
10. `CodexActivityHookSetupService` coordinates reviewable hook-file changes and reads
    trust state through `hooks/list`. `CodexHookTrustStatusParser` owns the protocol shape.
    `CodexHomeDirectory` resolves `CODEX_HOME` (default `~/.codex`) for hooks and local
    token history.
11. `ActivityHookSetupControl` presents setup status inside Settings while a separate review
    dialog shows the exact proposed file content before installation or removal.
12. `UsageWidgetViewModel` maps snapshots to immutable presentation state.
13. `AppThemeController` applies the saved system, light, or dark theme plus the selected
    accent palette, and observes Windows theme changes without leaking registry access into
    view code.
14. `AppLanguageController` resolves the saved system, English, or Simplified Chinese
    preference, while standard .NET resources and a notifying WPF binding refresh existing UI.
15. `TimeTextFormatter` applies the saved Windows regional, 24-hour, or 12-hour clock
    preference to user-visible times while protocol and diagnostic timestamps remain unchanged.
16. `MainWindow` remains a window-lifecycle shell while the embedded Settings page coordinates
    activity-hook setup plus immediate theme, accent, time-format, widget-layout,
    displayed-limit, detail-module, and Windows startup preferences. A built-in catalog
    supplies the separate detail modules and their switches. The enabled selection is
    stored locally and applies only to the detailed layout. The Run tab includes About
    and manages StellaTide's own Windows startup entry.

## Dependency direction

- Domain types do not depend on WPF, WinForms, process APIs, or JSON.
- Application orchestration depends on domain types and the `IUsageProvider` port.
- Infrastructure implements that port and owns OS/external-process details.
- Views consume application/domain state and do not parse protocol payloads.

## Reliability decisions

- All transport awaits use `ConfigureAwait(false)` so shutdown cannot deadlock the
  WPF UI thread.
- Failed app-server startup is disposed before a later refresh reconnects.
- Optional token-activity failures degrade only the detailed activity section; core
  rate-limit monitoring remains available.
- Usage preview mode owns synthetic reset credits and redemption outcomes, so UI tests and
  manual preview checks never consume a real account reset.
- Redemption writes its idempotency key before contacting Codex, preserves it across app
  restarts after an uncertain response, and removes it only after a definitive outcome.
  Before creating a new key, StellaTide checks for a conflicting pending reset in Codex
  Usage Widget. It leaves the older application's records untouched.
- Post-redemption refresh waits behind an active usage read instead of discarding the request,
  so the view cannot offer a consumed credit again from a stale snapshot.
- A semaphore prevents concurrent refreshes and a mutex prevents duplicate apps.
- Activity hook IPC is bounded and local to the current Windows user. The hook path does not
  depend on the release extraction directory and does not start WPF. Accepted clients are
  consumed in order with a per-client read timeout, while separate pipe instances keep parallel
  Codex sessions connectable. Duplicate events are idempotent, a new turn replaces an orphaned
  turn in the same session, late completion for the replaced turn is ignored, and session end
  removes only that session.
- UI hook setup reuses the same compare-before-write configuration plan as the CLI flow.
  Codex remains the owner of hook trust; the widget only reads trust state and opens the
  interactive CLI for the user's explicit `/hooks` approval.
- Activity recovery uses only widget-owned minimal state files, never private transcripts or databases.
  While active, the monitor checks tracked turns every three seconds through
  `CodexTurnCompletionReader`, using official `thread/turns/list` metadata with items omitted.
  Only an exact turn match with a terminal status and completion timestamp clears activity;
  missing or unavailable evidence preserves it as unconfirmed rather than claiming activity.
  Each check is bounded to five seconds. Completion, optional statistics and quota reads use
  separate connections so one stalled endpoint does not block the others.
  See [the reliability notes](LOCAL_FIXES.md) for delivery recovery and stale-data behavior.
- Unhandled exceptions and CLI diagnostics are recorded locally for support.
- Publish trimming is disabled because WPF is not a safe trimming boundary.

## Extending the app

- Add another usage source by implementing `IUsageProvider`.
- Add new Codex payload variants to the parser for that endpoint with fixture-based tests.
- Keep reusable presentation state in `Views/ViewModels` and focused visual sections in
  `Views/Controls`; `MainWindow` should not absorb endpoint or rendering responsibilities.
- Keep Win32 calls under `Infrastructure/Windows` and UI rendering under `Views`.
- Extend user preferences through the embedded Settings page. Keep appearance application in
  `AppThemeController` instead of placing theme decisions in individual views.
- Avoid placing persistence, process management, or protocol parsing in code-behind.
