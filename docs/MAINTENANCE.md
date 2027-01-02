# Maintaining StellaTide

Use the [user guide](USAGE.md#troubleshooting) for first checks and the
[architecture diagrams](ARCHITECTURE.md#system-overview) to trace each path.
Quota, token history and session activity can fail independently. Start with
[troubleshooting](#troubleshooting) for a report, the [maintenance queue](#maintenance-queue)
for open risks, or [validation](#validation-and-maintenance) before a change.
See [decisions](DECISIONS.md) before removing a safeguard.

## Troubleshooting

| Symptom | Check first | Next step |
| --- | --- | --- |
| `Usage unavailable` | Run `codex --version` and confirm the CLI is signed in. Check `STELLATIDE_CODEX_PATH` if set. | [Test the local app-server](#read-only-diagnostics) with the same CLI. |
| `Update failed · last reading` | Compare the last successful time with the latest log entry. | Check connectivity and the child process's proxy settings, then select **Refresh**. |
| A reset time passed but the percentage did not change | Check whether Codex has returned a new reset deadline. | Allow the [deadline checks](#usage-refresh) to run. **Refresh** requests a reading without spending a reset. |
| Today's bar is missing or looks low | Check **Settings → Plugins → Modules → Token Activity** and the selected source. On Windows, hover over the bar. On Mac, select the day. | Check Codex account history and local logs, or the Antigravity desktop app logs. Allow the [incremental scan](#token-history-and-cache) to finish. |
| Usage analysis differs from the chart or a cost is missing | Compare the same source and local dates. Analysis always uses local logs. The Codex chart prefers account totals. | Check for partial data and [pricing coverage](#checking-usage-analysis). An unpriced record can still contribute tokens. |
| No running dot | Check session monitoring in Run → Integration on Windows or Settings → Session Monitoring on Mac, hook status, trust and the Codex home used by each client. | Follow the [Windows hook checks](ACTIVITY_DOTS.md#troubleshooting) or open [Session activity on Mac](../src/StellaTide.Mac/README.md#session-activity). A successful quota read says nothing about hook delivery. |
| A green or red dot remains | On Windows, hover over the panel dot. On Mac, click the menu bar item and find the session in the list. | Open the latest reply in the corresponding client and check whether Codex supplied a read receipt. For Claudian on Windows, also check [Bridge status](https://github.com/XingHaiHuShen/StellaTide-Bridge#troubleshooting). |
| Update check fails | Check the channel and retry time on [Windows](USAGE.md#update-channel) or [Mac](../src/StellaTide.Mac/README.md#update-channel). | Distinguish a quota limit from an unreadable or rejected token. A download failure is a separate stage. |

### Read-only diagnostics

Start with [Run diagnostics](USAGE.md#run-diagnostics) on Windows. Try the
standalone entry from a stable installation and from an isolated temporary
copy. The latter must leave the normal installation untouched. The CI
[startup test](../tests/DiagnosticsStartup.Tests.ps1) uses a synthetic CLI and a
fresh directory. Check local discovery before consenting to a connection.
Distinguish skipped checks, unavailable configuration, a trust failure and
an untested delivery path. Close the window while a read is pending and
verify the synthetic process exits. With diagnostics open, check that
restarting an update preserves the download and permits a later retry.

Use [synthetic responses](../tests/StellaTide.Tests/WindowsDiagnosticServiceTests.cs)
for parser failures. Never attach real exports to public tests or issues.
The following developer script has broader access than the built-in tool.

Use PowerShell 7 from the repository root. Replace the placeholder with the full
path to the native `codex.exe`. The diagnostic launches that binary directly, so
an npm `codex.cmd` shim will not work here.

```powershell
.\scripts\diagnose-local.ps1 -CodexPath "<path-to-codex.exe>"
```

The [script](../scripts/diagnose-local.ps1) checks initialization,
`account/rateLimits/read`, hook configuration and recent thread and turn metadata.
Use `-WorkingDirectory` to check hooks for a particular project. Inspect each
stage separately. The script starts no model turn. It does not validate
`account/usage/read`, experimental `readStates`, live hook delivery or the
Obsidian connection.
If Windows has a simple `host:port` proxy enabled, the script sets both proxy
variables for its child process even when the widget would keep an override.
Check the environment if the two results disagree.

In `%LOCALAPPDATA%\StellaTide\logs`, filenames use UTC dates and entries
show local time with an offset. At startup, StellaTide tries to remove logs
last modified more than 14 days ago.
New log entries report the diagnostic category and exception type. Historical
logs may still contain raw output. Upgrading leaves those files intact.
Match the timestamp and failing stage before sharing a short excerpt. Redact
local paths, thread and turn IDs, initialization details and sensitive error text.
Keep raw diagnostic output, configuration files and session logs private.
Use invented IDs, titles and paths in public reports and fixtures. Replace
private examples with the shortest event sequence that reproduces the behavior.

### Apple silicon connectivity check

The [Mac Check kit](../tools/StellaTide.MacCheck/README.md)
([简体中文](../tools/StellaTide.MacCheck/README.zh-CN.md)) is a local test
tool. It references the same Core JSON-RPC client and quota parser as both apps.
The Windows release still contains only the widget. From the repository root,
use Python 3.10+ and the pinned .NET SDK to test and build the kit.

```powershell
python scripts/pack-mac-check.py
```

Give the tester `artifacts/mac-check/StellaTide-MacCheck-arm64.zip` and its
printed SHA-256. The kit has an ad-hoc signature. Record any macOS launch block
separately. With consent, the CLI checks its version and runs one
`account/rateLimits/read` request. The tester previews the report before
saving and chooses whether to share it. Read the exported file locally on
Windows. Build once before the first offline inspection. Inspection never
starts the CLI.

```powershell
dotnet build .\tools\StellaTide.MacCheck -c Release
dotnet run --project .\tools\StellaTide.MacCheck -c Release --no-build -- --inspect "<report.json>"
```

Compare `Locate`, `Start`, `Initialize` and `Quota` results. A source names
a directory category. A variable flag records presence
only. For multiple installations, the tester can set `STELLATIDE_CODEX_PATH`
to an absolute executable path in their Terminal session. An invalid override
stops discovery. Keep real exports private and use synthetic cases in
[regression tests](../tests/StellaTide.MacCheck.Tests/).

Double-clicking the check tool opens Terminal. A successful probe confirms
connectivity in that environment. Check the Finder launch separately.

### Apple silicon menu bar app

The [Mac build workflow](../.github/workflows/mac-preview.yml) tests the
menu bar app and standalone diagnostic on pull requests and pushes to
`main`. Only a push to `main` uploads the verified app ZIP. GitHub retains
it for 14 days, independently of the Windows release. Download the artifact
while signed in to GitHub. Verify the SHA-256 in the run summary before
sharing it with the [English](../src/StellaTide.Mac/README.md) or
[Simplified Chinese](../src/StellaTide.Mac/README.zh-CN.md) instructions.
For in-app discovery, follow [Mac releases](RELEASING.md#mac-releases).
Merging code leaves both public releases unchanged.

On Windows or macOS, run the shared and Mac .NET test projects and the Python tests.
Only Apple silicon macOS can produce the final bundle. Use the .NET SDK
from `global.json`, Python 3.10+ and Apple command line tools.

The [socket fixtures](../tests/StellaTide.Mac.Tests/MacActivityTestPaths.cs)
measure the entire Unix socket path in UTF-8 bytes. If even a shortened
test path exceeds 103 bytes, use a shorter private temporary root for the
test process (`TEMP` and `TMP` on Windows, `TMPDIR` on Mac). Keep the
Darwin limit and the boundary tests enabled.

```sh
dotnet test tests/StellaTide.Core.Tests -c Release
dotnet test tests/StellaTide.MacCheck.Tests -c Release
dotnet test tests/StellaTide.Mac.Tests -c Release
python3 -B -m unittest discover -s scripts -p 'test_mac_*.py'
# On Apple silicon macOS
dotnet run --project tests/StellaTide.Mac.Tests -c Release -- --check-popover
python3 -B scripts/pack-mac-preview.py
version=$(dotnet msbuild src/StellaTide.Mac/StellaTide.Mac.csproj -nologo -getProperty:Version)
dotnet run --project tests/StellaTide.Mac.Tests -c Release --no-build -- --check-upgrade "artifacts/mac-preview/StellaTide-Mac-$version-arm64.zip"
```

The PR's [offline release tests](../scripts/test_mac_release.py) check the
Mac project version against the actual bilingual notes and the download
links and ZIP names in all four English and Simplified Chinese guides.
The Apple-only signing check and platform-specific .NET tests report
explicit skips on unsupported hosts.

Use `python` if that is the Python 3 command on Windows. The packer runs
the [menu tests](../tests/StellaTide.Mac.Tests/), builds the self-contained
executable and signs the assembled app. It verifies the resource seal,
metadata and executable permissions before compression and after extraction.
The result is `artifacts/mac-preview/StellaTide-Mac-<version>-arm64.zip`.
The [native popover check](../tests/StellaTide.Mac.Tests/PopoverCheck.cs)
opens an AppKit status item with synthetic data. The system positions the
controller view. Its origin must survive a refresh, page changes and reopening.
It also checks the [menu image](../tests/StellaTide.Mac.Tests/MenuActivityIconTests.cs),
all four home module switches, monitoring from Settings and the session list, the General pickers,
native checkbox actions, [short and scrolling layouts](../tests/StellaTide.Mac.Tests/NativeViewportChecks.cs),
[credit navigation, reset buttons and confirmation defaults](../tests/StellaTide.Mac.Tests/NativeCreditsChecks.cs),
[bilingual token chart](../tests/StellaTide.Mac.Tests/NativeTokenPanelChecks.cs),
session paging, title changes without replacing the focused page, clearing
the page on close, hook review, the gear dot, scrollable notes, bilingual update
buttons, [quarantine](../tests/StellaTide.Mac.Tests/DownloadDestinationCheck.cs)
and [exchange safeguards](../tests/StellaTide.Mac.Tests/BundleSwapCheck.cs).
HTTP tests use simulated GitHub responses. The
[channel tests](../tests/StellaTide.Mac.Tests/MacUpdaterChannelTests.cs)
exercise saved and candidate tokens, failure on a later page, cancellation
and anonymous fallback. On GitHub-hosted Apple silicon, the
[keychain tests](../tests/StellaTide.Mac.Tests/MacUpdateKeychainTests.cs)
use a disposable keychain with synthetic credentials and no prompts.
The [upgrade check](../tests/StellaTide.Mac.Tests/MacUpgradeCheck.cs)
uses two temporary copies of that build to test signatures, exchange and
rollback with simulated launch decisions. The runner separately
[starts the extracted app](../tests/mac_preview_startup.py) against a
synthetic CLI with startup update checks disabled. It checks both languages
with `--check-localization`, starts a second ordinary copy and exercises
acceptance by current and previous installers, rejection before and after
readiness and timeout. Only normal or accepted launches may
query Codex quota and account history. These use separate CLI processes.
With Token Activity off, expect only the quota CLI. Local analysis needs
no account history request. The same script invokes all five hook events with a disposable
home. Check that only four metadata fields cross the socket, a permission
request produces no output and hook mode opens no CLI. With all five hooks
trusted in the synthetic CLI, wait for the idle trust client to exit before
starting a turn. A single new activity client must handle turn checks,
`Stop` confirmation and the read receipt. Verify the private unread reminder
and confirm a matching read clears it while quota queries still work.
A final runner-only check uses LaunchServices on
the local build and declines handoff after the hidden candidate confirms readiness.
Verify cross-version launch of an Internet download and Gatekeeper separately.
The stable app has an ad hoc signature without Developer ID or notarization.

On an Apple silicon Mac with macOS 15 or later, check these behaviors.

- Double-click the app in Finder. Compare CLI discovery and the returned
  windows with the Terminal probe. Check path selection and automatic
  discovery. Select the 5-hour window. A weekly-only response should offer
  weekly and icon modes. Restore the original windows and expect the 5-hour
  display again, even after a restart.
- Check the popover placement on first open, after 30 seconds, after a refresh
  and after returning from settings. The bar should retain equal side margins.
  Check both appearances, reopening when the menu bar is crowded, and the
  saved mode after relaunch.
- Open [General](../src/StellaTide.Mac/README.md#general-settings). Change the
  theme and system appearance independently. Move the menu bar to a smaller
  screen at a different scale. Check scrolling, keyboard focus, VoiceOver,
  Increase Contrast, and that the status image follows the menu bar.
  Switch between Chinese, English and System. Verify reset and refresh times,
  weekly margin, Token Activity totals, durations, streaks, session details
  and update notes. Change the regional clock and both manual time formats.
  Preserve the selected day and avoid a new CLI read for display changes.
- With a disposable user and a stable installation, verify that a fresh
  launch does not request login startup. In General, register, cancel a
  pending request, approve or revoke it in System Settings, then check
  StellaTide's displayed status after returning. Sign in again, confirm
  one menu and remove the login item. Repeat after replacement and check
  that a translocated app cannot register.
- In **Settings → Plugins → Modules**, turn off **Overview** and return with
  **Back → Done**. Verify the menu quota, session paging, refresh and offline
  warnings still work. Relaunch with the module off, then enable it. Check
  the latest reading and countdown. Switch CLI or sign out while it is off
  and confirm the previous account's rows never return.
- Check **Credits & Limits** with a synthetic CLI. Compare a general-only reply,
  a count with no dates, partial dates, a known expiry and multiple model
  windows. In both languages, verify the whole row, short-screen icon,
  VoiceOver, independent pages and keyboard focus. Return to a selected token
  date and session page. Check expiry across sleep, a failed refresh and an
  executable change. Old reset counts must disappear. Re-enable the switch
  and check the current reading. Expect no extra quota read for navigation
  and no redemption requests from browsing. Keep card details out of exported reports.
- **Use synthetic credits only.** Check two cards with the same expiry, a
  non-expiring card and a count alone. Check both languages, VoiceOver and
  the default Cancel action. Return, Escape, a stale button, a changed CLI
  or signing out and back in during confirmation must never redeem a credit.
  Drop the reply. Verify that Refresh only reads and a confirmed retry keeps
  the original request ID. See [manual cases](../tests/StellaTide.Mac.Tests/MacManualResetTests.cs).
- In **Settings → Plugins → Usage**, enable one synthetic account. Hide the
  home module, sleep or change the clock, then verify the final minute and
  the two-retry limit. Check disable during preflight, restart, forced exit,
  update acceptance and rollback. Only one instance may write, even with
  session monitoring off. Check [automatic cases](../tests/StellaTide.Mac.Tests/MacAutomaticResetTests.cs)
  and [private files](../tests/StellaTide.Mac.Tests/MacResetFilesTests.cs) on macOS.
- Check **Token Activity** on both tabs with session monitoring off. Preview and pin a day,
  drag beyond each end, use the arrow keys and date menu, then switch to
  **Summary** and back. Verify a weekly countdown leaves focus in place.
  Check both languages, appearances, VoiceOver, an explicit zero and a missing
  day. Test a full list with one or two quota bars. Change each tab's
  [analysis range](../tests/StellaTide.Mac.Tests/UsageAnalysisPanelTests.cs)
  and verify the other tab's day, summary and range stay put. Turn off both
  token modules and relaunch. Verify paging, quota and sessions continue
  without token reads.
- Refresh offline and reconnect. Verify the warning and last success time,
  wake refresh, reset timing and idle impact with the popover closed.
  Quit during a read and check that the spawned CLI exits.
- Use a disposable Codex profile for [session setup](../src/StellaTide.Mac/README.md#session-activity).
  Open the same page from Settings and **Manage monitoring** in the session list.
  Check Back returns to the opening page. Verify default off, cancel a
  preview and compare the unchanged file.
  Confirm installation, then check that monitoring waits for the fifth
  trusted command. Revoke trust, switch CLI and turn monitoring off before
  quitting. Confirm that reopening respects the switch. While disabled,
  expect no listener, log recovery or title lookups. Keep hooks and an unread
  result intact. Re-enable and verify trust again. Review removal and
  compare the indices of unrelated handlers. Keep all real configurations private.
- Use two synthetic CLIs. Switch from a manual path to automatic discovery,
  remove the first CLI and let the second appear between quota reads. Check
  that the old titles disappear, late trust results are ignored and the new
  listener waits for the quota path and a fresh trust check.
- Check a mixed group with one approval, one question and running turns.
  Try both appearances, Reduce Motion, quota and icon-only modes, and pages
  with a long title and an unnamed session. Verify that a manual interrupt
  leaves no reminder. Restart with an unread result, open the list, then
  read the matching conversation in Codex. Only the last action should clear it.
  For a failure record the app, macOS and CLI versions, step and status code.
  The existing quota diagnostic excludes activity. Keep previews, titles,
  thread IDs, local paths and logs out of reports.
- Review and export a diagnostic in Settings and use the same offline
  inspector as above. A whole-request timeout reports `Request.TimedOut`
  without an export. Record the code if no fresh report exists.
- Check the [update channel](../src/StellaTide.Mac/README.md#update-channel)
  in both languages. Verify masked input, paste, Escape and cancellation.
  With a test account, verify a replacement failure keeps the old token.
  Relaunch in anonymous mode without a keychain prompt. After a build change,
  a personal startup check may fall back silently at the system level but
  must explain the fallback in Settings. Test manual authorization and
  removal. Never include tokens or signed URLs in reports.
- Test the [preview transition](RELEASING.md#upgrades-from-mac-previews)
  from 0.6.1 to 0.6.2, then from 0.6.2 to the latest stable Mac release.
  Confirm that stable clients skip Windows and prerelease tags and preserve
  preferences across upgrades. Disable startup checks and relaunch.
  Confirm a manual check shows the gear dot and the selected language's
  notes. Re-enable startup checks and relaunch. Cancel a download, retry
  and verify that existing downloads survive. With a writable installation,
  expect **Restart & Update** alone after verification. Leave the app
  running until clicked. Check the system prompt, new version, single status
  item, retained preferences, quota refresh and absence of an update dot.
  Repeat with a second ordinary launch, and a normal quit between readiness
  and acceptance. The pending quit must complete after the decision or the
  candidate timeout, without a second listener or background worker.
- If a check succeeds but the ZIP stalls, record the two versions, last
  progress and message. The check uses `api.github.com`. The ZIP uses
  `github.com` and may redirect to `release-assets.githubusercontent.com`
  or `objects.githubusercontent.com`. Keep signed URLs out of reports.
  Verify one reconnect, cancellation during reconnect and the browser
  option after a failed download. The [download tests](../tests/StellaTide.Core.Tests/UpdatePackageDownloaderTests.cs)
  simulate interrupted streams, fresh redirects, range validation and
  whole-file integrity. The Codex diagnostic does not test GitHub.
- On a disposable copy, decline launch if prompted. Check the old app is
  back in place and still running. Verify **Show in Finder** rechecks the
  ZIP after rollback. Read-only and `AppTranslocation` launches should
  offer **Verify & Reveal** directly after download. Change permissions
  between download and restart and confirm the same fallback before handoff.
  Follow [manual replacement in Finder](../src/StellaTide.Mac/README.md#if-an-update-fails).
  Keep Gatekeeper enabled. After relaunch, check for one menu bar item and
  verify the installed version under **Software update**. Alter a test ZIP before
  restarting and check that verification failure offers a fresh download
  without launching anything. Keep both copies if recovery is uncertain.

Windows tests cover synthetic responses and layout, with live rendering,
activation, launch policy and power use reserved for hardware checks.

## Maintenance queue

Record the failure, evidence and exit check for each new risk. Keep IDs stable
and retire fixed items to their regression tests. Check tags separately to
determine which changes shipped.

| Open item | Evidence and exit check |
| --- | --- |
| TD-009 · Mac update handoff | A system launch block and App Translocation preceded a rollback after 90 seconds. [Location checks](../tests/StellaTide.Mac.Tests/MacUpdateInstallerTests.cs), [readiness and deferred quit](../tests/StellaTide.Mac.Tests/MacRelaunchTests.cs) and [single-instance checks](../tests/StellaTide.Mac.Tests/MacMenuInstanceTests.cs) now cover the local paths. Retire after the Apple silicon checks above pass for a quarantined cross-version download, a second launch, successful handoff and recovery. Verify the installed version and one active menu with Gatekeeper enabled. |
| TD-010 · Mac display language | Missing satellite resources reproduce the English labels on a Chinese panel. The Mac host now embeds the shared Chinese resources. Retire after [signed startup](../tests/mac_preview_startup.py) and a clean Apple silicon installation both show the expected reset times, margin, totals, durations and day counts in each language. |
| TD-011 · Windows DPI awareness | The Windows project requests PerMonitorV2, but the single-file executable's manifest lacks the declaration and the running windows reported system awareness. Before changing the manifest, verify actual process, thread and window awareness in the packaged app. Retire after checking negative coordinates, mixed-scale moves, label containment, auto-hide and fullscreen recovery on multiple displays. |
| TD-012 · Antigravity rewrite during append | A synthetic edit between samples of a prefix over 16 KiB followed by an append can leave the local index stale. Actual desktop writer behavior remains unconfirmed. Revisit with a documented write contract or a reproducible desktop edit. Retire if supported writers guarantee append-only growth or a [bounded check](#antigravity-desktop-history) converges to the fresh total without exceeding either read budget. |

The regression checks below record the conditions for reopening a retired item.

| Retired item | Regression check |
| --- | --- |
| TD-001 · Overlapping resets | [Restart with pending and completed credits](../tests/StellaTide.Tests/RateLimitResetAttemptPersistenceTests.cs). Lock the journal during startup or a late write. Check [slow failures and retry limits](../tests/StellaTide.Core.Tests/ResetAttemptJournalTests.cs). Preserve the original key and keep an independent window 60 seconds later. |
| TD-002 · Revoking automatic use | [Stop without a clean exit](../tests/StellaTide.Core.Tests/AutoResetServiceTests.cs) and [lock the preferences file](../tests/StellaTide.Tests/AutoResetPreferenceStoreTests.cs). Check the other account separately. |
| TD-003 · Stale reset confirmation | [Switch accounts during confirmation](../tests/StellaTide.Core.Tests/AutoResetServiceTests.cs) or [after key persistence](../tests/StellaTide.Tests/RateLimitResetAttemptPersistenceTests.cs). [Invalidate the selected card or quota](../tests/StellaTide.Tests/WindowsResetValidationTests.cs) or [reconnect before the write](../tests/StellaTide.Tests/WindowsResetConnectionRaceTests.cs). Expect zero reset requests. Repeat [ordinary Mac quota changes](../tests/StellaTide.Mac.Tests/MacManualResetTests.cs) and [automatic connection handshakes](../tests/StellaTide.Mac.Tests/MacAutomaticResetTests.cs) with the fake CLI. |
| TD-004 · Account statistics | [Reject late replies after a switch](../tests/StellaTide.Core.Tests/TokenActivityMonitorTests.cs) and mismatched fingerprints in either startup order. Retain local counts. |
| TD-005 · Diagnostic privacy | [Inject synthetic output and exception text](../tests/StellaTide.Tests/DiagnosticPrivacyTests.cs). Inspect the resulting logs. |
| TD-006 · Release eligibility | [Reject invalid tags and CI evidence](../tests/ReleaseSource.Tests.ps1) and [older, equal or unverified Windows releases](../tests/ReleaseOrder.Tests.ps1). [Check the Windows ZIP](RELEASING.md#check-the-windows-package) with the updater and installer. |
| TD-007 · Equal-stamp log rewrites | [Rewrite a closed log outside all three samples](../tests/StellaTide.Tests/LocalTokenUsageCacheTests.cs) at the same length and restore all three timestamps. Restart must count the edit while reusing an unchanged file larger than one pass. Check [missing revision support](#rebuilding-local-counts) separately. |
| TD-008 · Missed activity in two-ID Codex logs | [Recover a turn without a start hook](../tests/StellaTide.Core.Tests/LocalActivityEventReaderTests.cs) from single- and double-ID filenames. Reject a mismatched first ID, malformed suffixes, subagents and stale history. [Reorder hook and log events](../tests/StellaTide.Core.Tests/ActivityReconciliationTests.cs) and check both the dot and the saved result. |

## Compatibility and regression checks

Verify the affected capability before retiring a fallback. A client version
alone cannot establish compatibility.

| Boundary | Why it exists and how to check it |
| --- | --- |
| Previous widget | [Import only missing display preferences](../tests/StellaTide.Tests/LegacyPreferenceMigrationTests.cs). Keep existing hooks and handle conflicting pending redemptions separately. A completed import says nothing about an outstanding credit. |
| Codex CLI | [Legacy quota responses](../tests/StellaTide.Core.Tests/CodexRateLimitsParserTests.cs) and [older group replies](../tests/StellaTide.Core.Tests/LocalQuestionMarkerTests.cs) have distinct parsers. Verify both payload shapes. A successful quota read does not establish support for questions or receipts. |
| Short-lived hooks | A client can disconnect before the server accepts a buffered message. [Pipe tests](../tests/StellaTide.Tests/CodexActivityPipeTests.cs) must keep complete frames and reject partial ones. Replay a late stop after another turn starts. |
| Desktop side chats | [Test the side chat's own ID](../tests/StellaTide.Core.Tests/CodexAttachedThreadTests.cs). Absence from a list, a missing receipt and a read parent are different cases. Test Claudian's [temporary forks](#obsidian-companion) separately. |
| Claudian internals | Reproduce the affected action first. Use the feature and interface shown in Bridge settings to find the [adapter fixture](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/tests/claudian.test.js). Confirm [recovery](#obsidian-companion) as well as detection. |
| Desktop UI | Check the idle dot and single-session center, a mixed group with an approval, six versus seven panel sessions, and 25 versus 26 taskbar sessions. Retain keyboard focus, taskbar interaction and the selected scale. |

When changing session tracking, isolate one transition at a time and preserve
late-event and restart tests. When changing settings, keep window activation
in the shell and check whether a focused controller already owns the action.
File length alone is a poor reason to split either path.

## Antigravity quota

Run the shared, Windows and Mac suites for changes to
[source selection](ARCHITECTURE.md#data-sources). Use synthetic readings and
temporary preferences. Keep accounts, real percentages, paths, titles and
CLI output out of fixtures, screenshots and reports.

1. Exercise fresh setup, skip, both disabled, each client alone, both
   enabled, damaged settings and upgrade from Codex only. Check that
   unfinished setup survives a theme change and update. With Antigravity
   alone, opening settings and waking the computer must start no Codex
   queries, reset scheduler, Codex token worker or session listener.
   Antigravity's local token scan follows its own [module settings](#token-history-and-cache).
2. Switch tabs, refresh, open settings and return. Verify the pin is stable
   until explicitly changed. Test pointer and keyboard pins, a failed save,
   reopening the panel, restart, icon only on Mac and scrolling on short
   screens. Preserve the previous choice through a weekly-only response.
   Use the Windows usage preview and the Mac `--check-popover` test for UI checks.
3. Simulate zero, a count, reordered groups, missing reset times, conflicts,
   timeout, sign-out and recovery. Verify one query on activation, merged
   refreshes, a five-minute interval while pinned, an early reset and
   backoff. Sleep through a refresh deadline, then wake with Antigravity
   unpinned and hidden. Expect no extra quota read until the tab opens.
   Check child process exit when disabling or switching paths.
4. Cancel a Codex disable, then confirm one during a simulated reset.
   Check that no new write is sent, pending guards remain, and every
   account requires a new opt-in. Never redeem a real credit in a test.

To review a new CLI, use the platform release metadata referenced by
Google's [Windows](https://antigravity.google/cli/install.ps1) and
[Mac](https://antigravity.google/cli/install.sh) installers. Verify package
integrity and the native publisher first. Record the build, byte length
and SHA-512 of the **executable** in the corresponding
[Windows](../src/StellaTide/Infrastructure/Antigravity/WindowsAntigravityLocator.cs)
or [Mac](../src/StellaTide.Mac/Infrastructure/Antigravity/MacAntigravityLocator.cs)
locator. The Mac download is an archive. Check the extracted binary,
its signing requirement and permissions on Apple silicon. Never learn a
trusted digest from a user's configured file.

With consent on a test machine, verify automatic discovery and a manual
selection, including a known tool inside an app via the Mac picker. Compare
the same account in the official app with one read. Confirm the two group
names, window keys and optional resets, and that the CLI neither starts a
model task nor prompts for login or self-update. Report only match status
and field availability. Repeat the synthetic tests before changing version
hints or parser rules.

## Usage refresh

[`UsageMonitor`](../src/StellaTide.Core/Application/UsageMonitor.cs) requests limits at
startup, about every two minutes, on quota notifications and on manual refresh.
Each general window also schedules checks at its reset time and, if still needed,
5 and 20 seconds later. Coincident deadlines share a request. A successful
snapshot replaces the schedule. Hold a synthetic read in flight, send
several ordinary notifications and expect one follow-up. Repeat with a
switch or sign-out and check that the old deadlines are gone. A transient
network failure must retain the remaining checks.

- **Transport.** Each read attempt has a 20-second timeout. A transient failure
  gets one retry after one second. If that retry reports a rate-limit connection
  error, a final attempt follows three seconds later. A closed output stream
  fails pending requests. The next read can reconnect.
- **CLI and proxy.** If neither `HTTPS_PROXY` nor `ALL_PROXY` is set, the widget
  can supply a supported Windows proxy as both `HTTP_PROXY` and `HTTPS_PROXY`
  for the child CLI. System settings stay intact. A `STELLATIDE_CODEX_PATH`
  override inside a managed Codex installation follows the newest installed
  executable after an update.
- **Stale data.** After a failed refresh the last successful values and timestamp
  remain visible with a warning. Changing display preferences leaves the warning
  in place. A successful read restores eligible reset controls.
- **Expiring resets.** Manual use requires confirmation each time. Automatic use
  requires opt-in per account. Check **Settings → Plugins → Usage** for the
  scheduled check. The app must be running before the card expires. A count alone
  cannot identify the card or its deadline. Test with simulated credits.
  See [the reset rules](ARCHITECTURE.md#expiring-resets). A paused switch
  means the old grant could not be cleared. Check file locks and directory
  access, then refresh. Avoid restarting while the directory is unwritable.
- **Pending resets.** StellaTide saves
  the idempotency key in `pending-rate-limit-reset.json` before sending the
  request. Preserve that file across retries, restarts and upgrades if the outcome
  is unknown. On Windows, resolve any conflicting request in Codex Usage Widget there.
  On Mac, check the private `~/Library/Application Support/StellaTide/Resets`
  folder and quit any second instance. A manual retry keeps the original
  selection and requires confirmation. Automatic retries stop at expiry or
  after two retries. Never include these files in a diagnostic report.
  A definitive outcome triggers a fresh quota read after any read in progress.
  Preserve the short-lived guard for overlapping credits after a confirmed reset.

## Software updates

Check **Settings → Run → Updates**. A local build ahead of the public
release stays on its current version. For a missing download, check the release tag,
the exact `StellaTide-win-x64.zip` filename and its GitHub asset digest.
If verification fails, check for updates again to fetch fresh metadata.
With a newer release available, verify **Check again** fetches fresh
metadata without downloading. The primary action still downloads the ZIP.
The manual link should target the verified Windows tag, never a Mac tag.

For a file-in-use warning, keep StellaTide open, close the app holding the file
and retry **Restart and update**. To reproduce this in an isolated installation,
hold a read handle without delete sharing on `StellaTide.exe` or `README.md`.
Verify that the current process stays up and the update remains ready. Release
the handle and retry without another download. Check a byte-range lock during
the executable backup separately. A rollback message means the helper already
took over. Check for file locks as well as startup errors.

In-place installation requires write access to the portable app directory and space
for a backup and staged files. If the new app fails to start, the helper tries to
restore the previous version. A locked document may leave its original copy in
`backup\`. To restore manually, exit StellaTide and copy the previous executable
and its accompanying files back to the original directory. Start that copy there
so the Windows startup entry points to the right path.

## Token history and cache

Each enabled source has one [token monitor](../src/StellaTide.Core/Application/TokenActivityMonitor.cs)
while either token module is on. Test all four combinations under
**Settings → Plugins → Modules** with synthetic logs and a disposable profile.
Both switches apply to every enabled source. Test upgrades from both chart
settings. Preserve that choice for both sources, including Antigravity.
Analysis defaults off.

| Token Activity | Usage analysis | Expected work per enabled source |
| --- | --- | --- |
| On (default) | Off | Read local totals without keeping the extra breakdown or estimating costs. Only the Codex chart queries account history and uses the Windows totals cache. |
| Off | On | Read local details only. Verify no account history request and no disk cache access. |
| On | On | Share one incremental scan. When enabling analysis, retain valid chart totals while details rebuild in batches. |
| Off | Off | Stop token scans and account history queries. Quota and session monitoring remain independent. |

Toggle analysis during a local scan with the Codex chart enabled. Check that
the scan is cancelled and restarted with the new flags, the account history
is not requested again and a confirmed account zero stays visible.
Switch modules rapidly during a read, then disable one source. Reject late
readings, clear disabled details and leave the other source running. Hiding
the panel keeps enabled scans active. Local checks run about every five
seconds and on refresh. Only the Windows Codex chart persists a token cache.

### Codex history

| Source | When it runs | What survives a failed read |
| --- | --- | --- |
| Account | Chart startup, a change of local date including after sleep, manual refresh and a confirmed account change. Each request has an eight-second timeout and closes its own app-server session. | The last successful snapshot for the same account. A switch clears it immediately. |
| Local | Either token module scans `sessions` and `archived_sessions` under `CODEX_HOME` (default `~/.codex`). | Inaccessible files can leave gaps. A large backlog can take several passes. |

On Mac, local counts start independently of session hooks. An account read
starts after quota success. Manual refresh checks quota first. A quota reply
without an account ID starts a new history read even on routine refresh.
An explicit sign-out or conflicting history ID drops account totals.
With no quota account ID, cross midnight with account A reporting zero
for yesterday, then account B reporting its ID alone. The old lifetime
total must disappear and yesterday must show its local count. Compare
with a temporary read failure for the same account.

For each of the chart's 28 local calendar dates, an account entry wins even when it
is zero. Only dates missing from the account use local counts. The two sources
are never added for the same date. The account summary uses account data alone.
Local counts are independent of the signed-in account.

For [Codex analysis](../tests/StellaTide.Core.Tests/CodexUsageAnalysisIndexTests.cs),
pair a `token_usage_record` with a delayed `token_count` snapshot across midnight.
Count the current thread's response once on its local day. Exercise legacy snapshots, inherited
prefixes, replayed records, missing counters and a model change within a log.
Account overrides must leave local analysis unchanged. With 110 tokens in
the parent, an inherited snapshot of 110 and a child increment of 110,
expect 220 locally. Repeat with the chart alone, across read boundaries
and after a Windows cache restart. The reader examines up to 16 KiB of
an oversized header or settings line. A parent ID beyond that prefix
can go unrecognized if no other field identifies a fork.

### Antigravity desktop history

Use the [synthetic transcript fixtures](../tests/StellaTide.Core.Tests/AntigravityTranscriptReaderTests.cs)
and [desktop app layout](USAGE.md#token-activity). Verify that CLI and IDE
folders, tools, checkpoints and unfinished responses contribute nothing.
Simulate an `agy` path change or sign-out, then hide Overview. Keep local history independent
of quota. The [reader](../src/StellaTide.Core/Infrastructure/Antigravity/AntigravityTranscriptReader.cs)
visits up to 128 conversations per pass with a 128 MiB budget and a 16 MiB
per-file limit, including prefix checks and read-ahead. With nine files
over the per-file limit, count bytes through the open streams, check both
limits and verify that later passes finish. Among 1,024 folders, append to a known active transcript
beside 1,023 expired ones. Verify prompt discovery, then resume an expired
file and verify that the rotating checks still reach it. Check a split line, an old log that grows without a timestamp
change, a replacement and a missing file. Run the native file checks on
[Windows](../tests/StellaTide.Tests/WindowsAntigravityTranscriptTests.cs)
and [Mac](../tests/StellaTide.Mac.Tests/MacAntigravityTranscriptTests.cs).

Use the [index cases](../tests/StellaTide.Core.Tests/AntigravityTranscriptIndexTests.cs)
to check both modules against the same 28 local dates.

- With 120 ordinary input tokens, 300 cached reads and 80 output tokens,
  expect 500 known tokens. Report 200 writes in `cache_write_tokens`,
  `cache_creation_input_tokens` or both. Expect 620 input and 700 total
  in all three cases. Missing writes stay unknown. Thinking is part of output.
  Conflicting or invalid writes keep the known subtotal but exclude that
  record from pricing, including at a long-context threshold.
- Within one transcript, retain a repeated step at a different timestamp
  and flag partial analysis. Suppress conflicting versions at the same
  step and timestamp. Count identical copies across forks once.
- Check total, daily peak and days with positive usage over the visible
  window. Never label them as account lifetime statistics.
- Append a tool result to a fully scanned log. Both modules should reuse
  the summary. Compare an unfinished line, a conflict, a model record and
  a changed prefix with a fresh scan. A chart checkpoint must still
  exclude a conflicting record during an analysis rebuild.
- Correct a counter between sample offsets in an old prefix of 16 KiB
  and append a new record. The next scan must agree with a fresh read.
  Repeat above the threshold to measure TD-012. After an unchanged scan,
  reading the directory and open-file metadata should suffice.
- Put a gap yesterday and another after today. Today stays complete while
  the seven-day range includes yesterday's gap. Repeat for Codex, then
  add an undated gap and check all three ranges.

### Checking usage analysis

On [Windows](../tests/StellaTide.Tests/SourceHomeChecks.cs) and
[Mac](../tests/StellaTide.Mac.Tests/UsageAnalysisPanelTests.cs), switch
between Today, 7 days and 28 days in both languages. Keep each source's
range and chart selection independent. Check a narrow screen and a date
change. A dated gap affects only ranges containing it. An undated gap
can affect every range.

Verify [weighted cache hits](../tests/StellaTide.Core.Tests/UsageAnalysisTests.cs)
by dividing total reads by total input. Missing or zero input gives **—**.
Mix priced and unpriced samples. Both estimates cover only priced Codex
requests or Antigravity records, while verified tokens still contribute.
Test an unknown routing alias, missing versus zero writes and negative savings.
Check both sides of the [Codex](../tests/StellaTide.Core.Tests/CodexApiRatesTests.cs)
and [Gemini](../tests/StellaTide.Core.Tests/AntigravityApiRatesTests.cs)
long-input thresholds. When updating [Codex](../src/StellaTide.Core/Domain/CodexApiRates.cs)
or [Antigravity](../src/StellaTide.Core/Domain/AntigravityApiRates.cs) rates,
verify the linked public prices, exact model IDs and effective dates.
Update the synthetic expectations and both languages of each platform guide.

### Rebuilding local counts

The following checks apply to the Codex chart.

[`LocalTokenIndex`](../src/StellaTide.Core/Infrastructure/Codex/LocalTokenIndex.cs)
counts an increment when the change in cumulative tokens matches the last reported
usage. It skips duplicates and context estimates. Each scan processes up to
128 MiB of events, with a 16 MiB limit per file. Cache validation reads samples
separately.

For both hosts, load a log over 32 MiB with an early count of 10 and
a final count of 30. Enable analysis, then append a valid increment of 10.
Expect the chart to show 30, 30, then 40 while the analysis catches up.
Change the old tail before appending and verify the old chart is rejected.
Also disable analysis while a read is pending.

On Mac, [the reader](../src/StellaTide.Mac/Infrastructure/MacLocalTokenUsageSource.cs)
checks file ownership, permissions and identity. Use the physical absolute
Codex home path. Symlinks, hard-linked logs and files writable by other users
are skipped. Quit and reopen the app to rebuild the index. No token cache
file needs removal.

On Windows, [the reader](../src/StellaTide/Infrastructure/Codex/LocalTokenUsageSource.cs)
uses a [cache](../src/StellaTide/Infrastructure/Codex/LocalTokenUsageCache.cs) that stores
daily counts for fully indexed files, file metadata and validation hashes. Its
limits are 4 MiB and 4,096 entries. It contains no paths, titles or message text.

The reader checks the cache format, checksum, Codex home, time zone and date
range. Format 4 replaces earlier indexes on first use and keeps the
inherited state without saving a session ID. The samples cover all bytes
through 768 bytes. For larger logs, an equal-length restore also requires a
matching digest of the file reference and update sequence number (USN). If the
file system provides no such revision, the reader rebuilds that file in bounded
passes and retains its progress in memory. It never enables a change journal.

Replay the first two original snapshots between totals of 220 and 330.
The chart should finish at 330 both in memory and after a cache restore.
Repeat with a later, genuine counter reset and check the new increments.
Start an analysis-only rebuild of a cached large log, then enable the chart.
The validated complete total should stay visible until the new index
catches up. A file replacement or time zone change invalidates the shortcut.

Both hosts check directory metadata about every five seconds. An old log
first seen with a stale timestamp needs observable growth or a timestamp
change before it enters the scan. To reproduce, use a synthetic log older
than 28 days, scan once, append a current token event, then restore the
old timestamp. Check the event on the next scan and after midnight. A
separate archived copy with the same name must not trigger growth.

During normal operation Windows rotates through at most 16 otherwise
unchanged completed files per pass. Rewrite one at the same length and
restore its write time. Check the correction without restarting, then
repeat with a temporarily locked file. Without a reliable revision,
unchanged change time and a rewrite outside all samples can hide the edit.
A restart also checks completed rewrites. NTFS can [combine repeated writes](https://learn.microsoft.com/en-us/windows/win32/fileio/change-journal-records)
while a handle remains open. Closing all handles before checking again lets
NTFS finish the record. Growing files still use the append-only convention.
A detected truncation discards the old index even if the file grows again
before it opens. A rewrite outside the samples followed by an append may
escape detection if no scan observes a shorter file.

If the original logs were edited or local counts still look wrong after the scan,
exit StellaTide, remove only `%LOCALAPPDATA%\StellaTide\token-activity.cache`
and restart with Token Activity enabled. Check the source on the affected date.
A rebuild uses the logs still present on this machine. It cannot restore deleted
logs, change account totals or clear session reminders.

## Lifecycle delivery

Check the Windows session monitoring switch before investigating delivery.
The default is on when `session-activity.txt` is absent. Disabling monitoring
stops the widget's activity workers. Installed Codex commands can still run
and write their last event. The four lifecycle hooks
(`UserPromptSubmit`, `Stop`, `Interrupt`, `SessionEnd`)
retry brief failures on the current-user pipe `StellaTide.Activity.v1`.
`PermissionRequest` only signals a live approval request. Review trusted
commands through [Codex hook setup](ACTIVITY_DOTS.md#first-time-setup).

With disposable hook files, lock each file briefly and simulate a failed
trust query both with and without the permission command. Resume at the
previous cursor only after trust is verified. Test explicit disablement,
withdrawal of trust and a change during the query separately. Reject any
preview that would move another handler within its group. In a 500-result
receipt batch expect only the final list, with newer live turns intact.

For installations with the 1.3.2 through 2.1.0 commands,
[review the four lifecycle changes](ACTIVITY_DOTS.md#updating-existing-hooks)
and recheck trust in Codex. The permission command is unchanged. With a
temporary state directory, [test recovery](../tests/StellaTide.Tests/CodexActivityRecoveryTests.cs)
after a truncated record, an invalid timestamp and a locked file. A valid
later event or another turn's start must survive a delayed stop. Unchanged
corruption backs off to 30 seconds. IO contention retries at the next poll.
Use the [pipe tests](../tests/StellaTide.Tests/CodexActivityPipeTests.cs)
to exercise both PowerShell hosts with redirected UTF-8 input on a legacy
code page. The [reader tests](../tests/StellaTide.Core.Tests/LocalActivityEventReaderTests.cs)
append synthetic events to an old rollout while holding its write time
constant. Check that the initial scan leaves old files unopened and that
the next scan delivers each new turn once.

| Recovery input | What it does |
| --- | --- |
| `activity-state\` | Keeps the latest event type, IDs and timestamp per session. The widget checks for changes every 500 ms and deduplicates pipe and file signals. |
| Local session logs | With the four lifecycle hooks enabled and trusted, the activity reader checks for missed events about once a second, even with Token Activity off. Question and answer IDs are paired in memory. |
| Codex turn status | The monitor normally checks tracked turns every three seconds. A stop hides the running dot immediately and starts a short confirmation window. Only a verified completion or failure can produce a result reminder. |
| `activity-reminders.json` | Keeps at most one pending outcome per session across restarts. A matching read receipt or newer turn supersedes it. Ending a session alone leaves the reminder intact. |
| `bridge-v1\` | Holds optional main chat receipt hashes, waits and live side chat activity. Temporary entries expire after eight seconds without an update. The widget requests titles separately for a hover or an open session list. |

The relative file names above are under `%LOCALAPPDATA%\StellaTide`. The
[recovery notes](ACTIVITY_DOTS.md#runtime-behavior-and-recovery) describe
event limits, missed starts and read-state checks. Clearing state files can
discard evidence of a missed event. Check delivery and the relevant client first.

## Validation and maintenance

### Windows application

From the repository root, use the SDK specified by [global.json](../global.json).

```powershell
dotnet restore .\StellaTide.slnx
dotnet build .\StellaTide.slnx -c Release --no-restore
dotnet test .\StellaTide.slnx -c Release --no-build
```

[CI](../.github/workflows/ci.yml) also tests [release eligibility and the Windows ZIP](RELEASING.md#check-the-windows-package),
launches the executable from a regular folder and a temporary ZIP location on
a clean runner, and uploads the portable build as a workflow artifact.
For visual changes, run the app on Windows and check the affected layout, DPI,
taskbar position and auto-hide behavior.

In **General**, check the display choices and startup state in both languages
and themes. With a synthetic CLI, exercise a weekly-only reading followed by
both windows. The original limit must return unless the user chose another.
Repeat with the same weekly-only reading. Choose weekly once and reopen
Settings. Both the picker and the panel should stay on weekly when the
five-hour limit returns.
Move the open Settings page between monitors with different scales and
negative coordinates, then back. Check its height, focus and scroll position.
On a short work area, scroll Compact to the second limit and reset time
with and without visible scroll bars. Confirm the full height returns on
the larger display. Scroll down in Detailed, refresh, then open and close
Settings. Both actions should preserve the offset. Reopen Detailed from
Compact to start at the top.

Lock a disposable `detail-modules.txt` against replacement. Turn off
analysis, switch sources and rebuild Codex. Check that analysis stays off
and the retry remains available. Release the lock and test both **Retry
saving** and clean exit, then reopen and verify the selection.

With one invalid window and a valid weekly limit, expect a warning,
a visible reading, an invalid diagnostic and no manual or automatic reset.
Repeat with a null window. Expect normal weekly-only behavior. Reverse
two competing general buckets, try a duplicate duration and verify zero
mock sends. An exact week should remain selectable. A 30-day window
should show its own duration and no weekly reference.

Open **Run → Integration** and verify the session controls are available
only there. Opening General should perform no trust queries. Repeatedly
open Run directly and through General. Verify one initial query per open
and that unloaded pages are collectable even if a check returns late.
Expand hook details during a delayed start. Check
the transition, failure and retry, including a locked preference file.
Disable and re-enable with an unread result. Keep the commands, check that
the listener stops, and verify trust before resuming log recovery.

For the taskbar label, leave the widget running while switching between a
full-screen app and a maximized window at different scales. Verify that only
full screen hides the label, then wait for two positioning ticks. The label
should stay 102 × 40 DIPs for Codex on a horizontal taskbar with enough
space, without taking focus or covering an open menu. A 30-DIP bar should
trim vertical padding. A bar shorter than the measured content or a label
outside the primary screen should hide the label until it fits again. Check both a lower and a higher scale. A native
resize can overwrite WPF's measured size. Each tick uses the original XAML
dimensions for Codex or the measured source label width for Antigravity.
Check the longer shared-group label and the return to Codex width.
On Windows 10, move the taskbar to each side with a neighboring display.
A narrow bar stacks the dots above the reading. Hover over each part to
check the source. Widen the bar and verify that the full row returns.
Check auto-hide and a change of primary display at different DPI settings.
See [placement checks](../tests/StellaTide.Tests/TaskbarWindowInteropTests.cs).

The [usage preview](USAGE.md#build-and-test) simulates credits and skips token
workers, Bridge input and saved reminders. `EnableActivityPreview` exposes a
separate animation control in the taskbar menu. Display settings can still be
saved. Use an isolated test environment for startup, update and rollback checks.
For performance comparisons, hold the layout, session count and observation
period constant. Distinguish private working set, total working set and child
processes. Compare the visible panel with the taskbar-only state.

### Obsidian companion

[StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) has its own source, CI and release process.
The Windows build runs the [reader tests](ARCHITECTURE.md#test-boundaries)
without Node.js, Obsidian or the companion repository. For a shared protocol
change, also run `npm ci` and `npm run check` from a separate Bridge checkout
on Windows with Node.js 24. See the [plugin maintenance guide](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/docs/MAINTENANCE.md).

For changes to Claudian integration, use the [live check](https://github.com/XingHaiHuShen/StellaTide-Bridge#try-it-out)
in a test vault. The connection badge covers the adapter's observations.
Check the [protocol](ARCHITECTURE.md#bridge-protocol) and each affected path.

1. **Receipts.** Complete a background turn, restore its chat and observe
   the matching reminder clear while an unrelated one remains. Check that
   queued input defers acknowledgement. For failures, observe the run before
   it ends. Keep local receipts separate from Claudian's native read update.
2. **Titles.** Rename an open tab and hover again. Click the top-left dots
   and verify that the list includes the overflow rows and the new label.
   Press Esc to dismiss it. Neither action should acknowledge a result.
   Close the tab and verify
   the saved title or fallback. A missing title pipe can coexist with working
   receipts.
3. **Waits.** Check approval and question indicators independently. Settle
   one request while another remains. Confirm stale waits disappear after
   the heartbeat stops and saved receipts still work.
4. **Diagnostics.** Use the [settings fixtures](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/tests/settings.test.js)
   to test missing interfaces and recovery. An unrelated chat should keep
   working. Retry a title check by hovering over the affected chat.
5. **Temporary side chats.** Run one next to its parent. Collapse it and check
   its number, parent label and separate status. Exercise a generic request,
   approval and question, including overlapping requests. Check an early Stop,
   an unavailable thread, another turn and expiry. Only the live side dot should
   disappear. No result or receipt should appear for the fork.

For a protocol change, run the Node writer and title server against the
Windows readers with synthetic IDs, a temporary directory and a random vault
key. Check success and failure receipts, wait expiry after eight seconds and
two successive titles. Repeat with the last released peer on each side.
See the [distribution decision](DECISIONS.md#d11-distribute-bridge-independently).

In the PR or test notes, identify the commit, component versions and the
specific capability exercised. Label fixture results, live results and
untested paths separately. A passing connection check cannot replace a visit.

### Local installation and rollback

In a disposable profile, test an in-place update from a managed version folder
with the process temporary directory set to an ancestor of that folder. Check
that the shortcut still points to the original location and only one instance
reports ready. Simulate a failed handoff and verify that all three package
files are restored. Keep the temporary directory change local to the test.

To test distribution, first [build the portable ZIP](USAGE.md#build-a-portable-zip).
For the x64 build, choose an existing empty folder or a separate StellaTide
installation. Replace the placeholder with that folder. Close diagnostic
windows and choose **Exit** from the tray menu before running the script.
This releases the single-instance lock and saves automatic reset permissions.

```powershell
.\scripts\install-local.ps1 -PublishDirectory .\artifacts\release\win-x64 -InstallDirectory "<install-folder>"
```

The [installer](../scripts/install-local.ps1) backs up existing package files
under `backup\` in the target folder, installs the new files and starts the app.
It forcibly stops any StellaTide process still running from the target path.
If this happens, recheck [automatic resets](USAGE.md#auto-use-expiring-resets)
for each affected account after launch. The optional `-UpdateHooks`
switch also backs up an existing `hooks.json` and confirms the hook installation.
Review changed commands separately in Codex with `/hooks`.

To roll back, exit StellaTide and restore the previous package files from the
reported backup directory. Review any changes to `hooks.json` before restoring
individual entries so other applications keep their hooks. Preferences, pending
reset records and activity data live outside the package. For release work,
follow the [release process](RELEASING.md).

## Reviewing upstream changes

StellaTide grew out of [a personal branch](https://github.com/XingHaiHuShen/codex-usage-widget/commit/26f54ffc0e79f21f2c6cbde7284e783059090cee)
based on Codex Usage Widget 1.7.1, with selected changes from 1.8.0.
Keep `origin` pointed at `https://github.com/XingHaiHuShen/StellaTide.git`.
For a fresh clone, add the original repository once with
`git remote add --no-tags upstream https://github.com/ognjeeen/codex-usage-widget.git`.
The previous fork is available at [XingHaiHuShen/codex-usage-widget](https://github.com/XingHaiHuShen/codex-usage-widget/tree/fix/reliable-usage-and-activity).

Review upstream changes before importing them. Some fixes were already
backported in `203fdc5` and have different commit IDs here.

```powershell
git switch main
git fetch --no-tags upstream
git log --oneline main..upstream/master
git diff --stat main...upstream/master
```

Apply selected changes on a topic branch, then run the relevant
[validation checks](#validation-and-maintenance).

Keep upstream release tags out of StellaTide. Pushing a `v*` tag starts the release workflow.
