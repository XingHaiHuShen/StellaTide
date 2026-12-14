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
| Today's bar is missing or looks low | Hover over the date to identify the source. Check **Settings → Plugins → Modules**. | Refresh account history. For local counts, verify the Codex home and let the [incremental scan](#token-history-and-cache) finish. |
| No running dot | Check hook status, trust and the Codex home used by each client. | Follow the [hook checks](ACTIVITY_DOTS.md#troubleshooting). A successful quota read says nothing about hook delivery. |
| A green or red dot remains | Hover to identify the client and open the latest reply there. | For Claudian, check [Bridge status](../integrations/obsidian/README.md#troubleshooting). For other clients, check whether Codex supplied a read receipt. |
| Update check fails | Check the [channel and retry time](USAGE.md#update-channel). | Distinguish a quota limit from an unreadable or rejected token. A download failure is a separate stage. |

### Read-only diagnostics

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

## Maintenance queue

Open items are in work order. IDs remain stable when priority changes.
The evidence below applies to `v1.2.0`. The simulations use synthetic inputs.
They establish local behavior only. Recheck against the target commit before
changing code. Close an item with a regression test or a documented manual check.

| Item | Evidence and impact | Check before closing |
| --- | --- | --- |
| **TD-002 · Saving an opt-out** | Simulated. Enable automatic reset, reject preference writes, then disable it. The current process stops scheduling. A fresh [service](../src/StellaTide/Application/AutoResetService.cs) reads the old opt-in. | Exercise a failed write, re-login and restart. Distinguish temporary suppression from a saved opt-out. Verify a successful retry survives restart and cannot change another account. |
| **TD-003 · Account change during confirmation** | Simulated. Switch accounts while a manual confirmation is open. A changed, previously known fingerprint blocked the request. After a failed quota read the [use case](../src/StellaTide/Application/RateLimitResetUseCase.cs) kept the old fingerprint and called a mock consumer. Server behavior is unverified. | Assert zero submissions from a stale dialog. Cover a failed read, an initially [missing fingerprint](../src/StellaTide/Infrastructure/Codex/CodexRateLimitsParser.cs) followed by a known account, and a request without a card ID. |
| **TD-004 · Account token history** | [TokenActivityMonitor](../src/StellaTide/Application/TokenActivityMonitor.cs) retains a successful account snapshot on failed reads. A same-day account switch can leave the new quota beside the previous account's totals. | Switch accounts with a failed or delayed query. Exclude old totals and late responses. Keep local gap filling, authoritative zeros and the normal low-frequency schedule. |
| **TD-005 · Diagnostic output** | Synthetic markers in stderr and malformed stdout reached [diagnostic events](../src/StellaTide/Infrastructure/Codex/JsonRpcConnection.cs). The usage path forwards them to the local logger. | Inject markers into both streams and check the logged output. Preserve a bounded error category and stage without raw content. |
| **TD-006 · Release checks** | The [workflow](../.github/workflows/release.yml) checks tag equality. The [updater](../src/StellaTide/Infrastructure/Updates/GitHubUpdateSource.cs) also rejects a fourth component, leading zeros and prerelease suffixes. Main-branch CI provenance and final ZIP acceptance rely on [manual checks](RELEASING.md). | Verify automatic rejection of invalid tags, ineligible commits and incompatible archives before publication. Accept the two valid packages with their independent versions. |

**Deferred TD-001 · Overlapping reset windows.** With two credits expiring
30 seconds apart and fresh positive usage, the mock consumer received only A
in one run, but A then B when the service was recreated after A succeeded.
The second case requires a restart inside a short overlap. Revisit when
changing redemption or if overlapping grants become common. Verify one
redemption across that restart, an independent window at a full minute, and
same-card retries after unknown outcomes. Keep the [persistence tests](../tests/StellaTide.Tests/RateLimitResetAttemptPersistenceTests.cs)
separate from [in-process scheduling tests](../tests/StellaTide.Tests/AutoResetServiceTests.cs).

## Compatibility and regression checks

Verify the affected capability before retiring a fallback. A client version
alone cannot establish compatibility.

| Boundary | Why it exists and how to check it |
| --- | --- |
| Previous widget | [Import only missing display preferences](../tests/StellaTide.Tests/LegacyPreferenceMigrationTests.cs). Keep existing hooks and handle conflicting pending redemptions separately. A completed import says nothing about an outstanding credit. |
| Codex CLI | [Legacy quota responses](../tests/StellaTide.Tests/CodexRateLimitsParserTests.cs) and [older group replies](../tests/StellaTide.Tests/LocalQuestionMarkerTests.cs) have distinct parsers. Verify both payload shapes. A successful quota read does not establish support for questions or receipts. |
| Short-lived hooks | A client can disconnect before the server accepts a buffered message. [Pipe tests](../tests/StellaTide.Tests/CodexActivityPipeTests.cs) must keep complete frames and reject partial ones. Replay a late stop after another turn starts. |
| Desktop side chats | [Test the side chat's own ID](../tests/StellaTide.Tests/CodexAttachedThreadTests.cs). Absence from a list, a missing receipt and a read parent are different cases. Claudian support covers its main chats. |
| Claudian internals | A provider can appear connected after its run fields change. Check the [adapter fixtures](../integrations/obsidian/tests/claudian.test.js), then [test the affected features separately](#obsidian-companion). A missing field should suspend the affected observation. |
| Desktop UI | Check the idle dot and single-session center, a mixed group with an approval, six versus seven panel sessions, and 25 versus 26 taskbar sessions. Retain keyboard focus, taskbar interaction and the selected scale. |

When changing session tracking, isolate one transition at a time and preserve
late-event and restart tests. When changing settings, keep window activation
in the shell and check whether a focused controller already owns the action.
File length alone is a poor reason to split either path.

## Usage refresh

[`UsageMonitor`](../src/StellaTide/Application/UsageMonitor.cs) requests limits at
startup, about every two minutes, on quota notifications and on manual refresh.
Each general window also schedules checks at its reset time and, if still needed,
5 and 20 seconds later. Coincident deadlines share a request. A successful
snapshot replaces the schedule.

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
  is unknown. Resolve any conflicting request in Codex Usage Widget there.
  A definitive outcome triggers a fresh quota read after any read in progress.
  Preserve the short-lived guard for overlapping credits after a confirmed reset.

## Software updates

Check **Settings → Run → Updates**. A local build ahead of the public
release stays on its current version. For a missing download, check the release tag,
the exact `StellaTide-win-x64.zip` filename and its GitHub asset digest.
If verification fails, check for updates again to fetch fresh metadata.

In-place installation requires write access to the portable app directory and space
for a backup and staged files. If the new app fails to start, the helper tries to
restore the previous version. A locked document may leave its original copy in
`backup\`. To restore manually, exit StellaTide and copy the previous executable
and its accompanying files back to the original directory. Start that copy there
so the Windows startup entry points to the right path.

## Token history and cache

[`TokenActivityMonitor`](../src/StellaTide/Application/TokenActivityMonitor.cs)
runs two workers while **Token Activity** is enabled. Hiding the panel leaves
them running. Disabling the plugin stops both and preserves the local index.

| Source | When it runs | What survives a failed read |
| --- | --- | --- |
| Account | Plugin startup, a change of local date including after sleep, manual refresh and a confirmed account change. Each request has an eight-second timeout and closes its own app-server session. | The last successful snapshot for the same account. A switch clears it immediately. |
| Local | About every five seconds and on manual refresh. The reader scans `sessions` and `archived_sessions` under `CODEX_HOME` (default `%USERPROFILE%\.codex`). | The reader can continue in memory if the disk cache is unavailable. A large backlog can take several passes. |

For each of the last 28 local calendar dates, an account entry wins even when it
is zero. Only dates missing from the account use local counts. The two sources
are never added for the same date. The account summary uses account data alone.
Local counts are independent of the signed-in account.

### Rebuilding local counts

[`LocalTokenUsageSource`](../src/StellaTide/Infrastructure/Codex/LocalTokenUsageSource.cs)
counts an increment when the change in cumulative tokens matches the last reported
usage. It skips duplicates and context estimates. Each scan processes up to
128 MiB of events, with a 16 MiB limit per file. Cache validation reads samples
separately.
The [cache](../src/StellaTide/Infrastructure/Codex/LocalTokenUsageCache.cs) stores
daily counts for fully indexed files, file metadata and validation hashes. Its
limits are 4 MiB and 4,096 entries. It contains no paths, titles or message text.

The reader checks the cache format, checksum, Codex home, time zone and date
range. A changed file that fails validation is rescanned. For growing files the
reader samples the indexed prefix under Codex's append-only convention. A rewrite
outside those samples followed by an append may escape detection.

If the original logs were edited or local counts still look wrong after the scan,
exit StellaTide, remove only `%LOCALAPPDATA%\StellaTide\token-activity.cache`
and restart with Token Activity enabled. Check the source on the affected date.
A rebuild uses the logs still present on this machine. It cannot restore deleted
logs, change account totals or clear session reminders.

## Lifecycle delivery

The four lifecycle hooks (`UserPromptSubmit`, `Stop`, `Interrupt`, `SessionEnd`)
retry brief failures on the current-user pipe `StellaTide.Activity.v1`.
`PermissionRequest` only signals a live approval request. Review trusted
commands through [Codex hook setup](ACTIVITY_DOTS.md#first-time-setup).

| Recovery input | What it does |
| --- | --- |
| `activity-state\` | Keeps the latest event type, IDs and timestamp per session. The widget checks for changes every 500 ms and deduplicates pipe and file signals. |
| Local session logs | With the four lifecycle hooks enabled and trusted, the activity reader checks for missed events about once a second, even with Token Activity off. Question and answer IDs are paired in memory. |
| Codex turn status | The monitor normally checks tracked turns every three seconds. A stop hides the running dot immediately and starts a short confirmation window. Only a verified completion or failure can produce a result reminder. |
| `activity-reminders.json` | Keeps at most one pending outcome per session across restarts. A matching read receipt or newer turn supersedes it. Ending a session alone leaves the reminder intact. |
| `bridge-v1\` | Holds optional Bridge receipt hashes and temporary waits. Waits expire after eight seconds without an update. The widget requests titles separately on hover. |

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

[CI](../.github/workflows/ci.yml) also checks the Windows x64 package contents,
launches the executable from a regular folder and a temporary ZIP location on
a clean runner, and uploads the portable build as a workflow artifact.
For visual changes, run the app on Windows and check the affected layout, DPI,
taskbar position and auto-hide behavior.

The [usage preview](USAGE.md#build-and-test) simulates credits and skips token
workers, Bridge input and saved reminders. `EnableActivityPreview` exposes a
separate animation control in the taskbar menu. Display settings can still be
saved. Use an isolated test environment for startup, update and rollback checks.
For performance comparisons, hold the layout, session count and observation
period constant. Distinguish private working set, total working set and child
processes. Compare the visible panel with the taskbar-only state.

### Obsidian companion

CI and the release workflow both run [the Bridge packaging script](../scripts/package-bridge.ps1).
For a local check without packaging, run the following commands with Node.js
24 or later. Run both suites when changing the shared snapshot format or title protocol.

```powershell
node --test integrations/obsidian/tests/*.test.js
node integrations/obsidian/build.js
node --check artifacts/obsidian/stellatide-bridge/main.js
```

For changes to Claudian integration, use the [live check](../integrations/obsidian/README.md#try-it-out)
in a test vault. The connection badge covers the adapter's observations.
Check the [protocol](ARCHITECTURE.md#bridge-protocol) and each affected path.

1. **Receipts.** Complete a background turn, restore its chat and observe
   the matching reminder clear while an unrelated one remains. Check that
   queued input defers acknowledgement. For failures, observe the run before
   it ends. Keep local receipts separate from Claudian's native read update.
2. **Titles.** Rename an open tab and hover again. Close the tab and verify
   the saved title or fallback. A missing title pipe can coexist with working
   receipts.
3. **Waits.** Check approval and question indicators independently. Settle
   one request while another remains. Confirm stale waits disappear after
   the heartbeat stops and saved receipts still work.

In the PR or test notes, identify the commit, component versions and the
specific capability exercised. Label fixture results, live results and
untested paths separately. A passing connection check cannot replace a visit.

### Local installation and rollback

To test distribution, first [build the portable ZIP](USAGE.md#build-a-portable-zip).
For the x64 build, choose an existing empty folder or a separate StellaTide
installation. Replace the placeholder with that folder. Exit any instance
running from another directory first so it releases the single-instance lock.

```powershell
.\scripts\install-local.ps1 -PublishDirectory .\artifacts\release\win-x64 -InstallDirectory "<install-folder>"
```

The [installer](../scripts/install-local.ps1) backs up existing package files
under `backup\` in the target folder, stops only the executable running from
that path, installs the new files and starts the app. The optional `-UpdateHooks`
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
