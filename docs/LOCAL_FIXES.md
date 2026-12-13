# StellaTide reliability fixes

StellaTide grew out of [a personal branch](https://github.com/XingHaiHuShen/codex-usage-widget/commit/26f54ffc0e79f21f2c6cbde7284e783059090cee)
based on Codex Usage Widget 1.7.1, with selected changes from 1.8.0.
The local Codex CLI handles authentication. The widget does not change account
credentials, redeem credits automatically, or send lifecycle data to a remote service.

## Usage refresh

- Quota reads run independently of Token Activity. While enabled, Token Activity checks
  local counts every five seconds. Account statistics refresh at plugin startup, when the
  local date changes (including after sleep), and on manual refresh. Each request has an
  eight-second timeout and closes its own connection. An empty or failed read keeps the
  last successful account snapshot until the next trigger. Manual refresh wakes both
  workers. Turning the plugin off stops both workers.
- Quota refreshes retry transient transport failures once, with an extra retry for a
  failed rate-limit request caused by a connection error. Cancelled or unresponsive
  app-server connections are discarded, and closed output streams fail pending
  requests instead of leaving them waiting forever.
- Windows system proxy settings are applied to child CLI processes when there is
  no explicit proxy environment variable. System proxy configuration is unchanged.
- `STELLATIDE_CODEX_PATH` overrides inside the managed Codex installation follow the newest
  installed executable, so a desktop update does not leave the widget on an old CLI.
- Failed refreshes retain the last successful percentages and timestamp with a
  visible stale-data warning. Earned-reset controls are withheld until a successful
  refresh. Changing display preferences does not turn stale readings into live data.

## Lifecycle delivery

StellaTide's bridge handles `UserPromptSubmit`, `Stop`, `Interrupt` and `SessionEnd`.
It retries short local connections to `StellaTide.Activity.v1` and saves only the latest
event kind, session id, turn id and timestamp per session under
`%LOCALAPPDATA%\StellaTide\activity-state`. Prompts, answers and transcript
contents are excluded. Files are overwritten with current state, not appended as
conversation history. The widget checks for changed state files every 500 ms,
deduplicates live/recovered signals and can recover delivery after a brief outage
or a widget restart. A late stop cannot overwrite the state of a newer turn.

The main panel and taskbar track each session independently. The panel shows up
to six dots plus overflow and the taskbar switches to a count above 25 sessions.
When hooks are enabled and trusted, StellaTide checks local session
logs for missed task events, including progress on a turn that predates launch.
The activity connection checks exact turn metadata every three seconds and
immediately after a stop. A positive running result clears uncertainty.
Verified terminal turns are acknowledged in the recovery file only if the
session, turn and original timestamp still match. Historical results do not
replay completion alerts. See [activity recovery](ACTIVITY_DOTS.md#runtime-behavior-and-recovery).

[Hook setup](ACTIVITY_DOTS.md) uses `hooks.json` in `CODEX_HOME` (default `~/.codex`).
Approve StellaTide's five definitions through `/hooks` even if you trusted Codex Usage
Widget. For an existing four-hook StellaTide setup, only the new `PermissionRequest`
handler needs trust. Both apps can keep their own handlers. Only Codex manages trust.

## Validation and maintenance

Run the repository restore/build/test checks and `.\scripts\publish.ps1 -Runtime win-x64`
to build `artifacts/release/StellaTide-win-x64.zip`.
`scripts/diagnose-local.ps1 -CodexPath <path>` performs read-only
checks of quotas, hook trust and recent turn metadata without starting a model
turn or printing credentials or conversation text.

Choose an existing empty directory or a StellaTide installation separate from Codex
Usage Widget. Replace `<install-folder>` with that directory.

```powershell
.\scripts\install-local.ps1 -PublishDirectory .\artifacts\release\win-x64 -InstallDirectory "<install-folder>"
```

The script backs up existing package files, stops only `StellaTide.exe` running from
that path, installs the new build and starts it. The optional `-UpdateHooks` switch
backs up any existing `hooks.json` and confirms the hook installation automatically.
Trust new definitions separately in Codex with `/hooks`.

## Reviewing upstream changes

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

Apply selected commits on a topic branch, then run the checks below.

```powershell
dotnet restore .\StellaTide.slnx
dotnet build .\StellaTide.slnx -c Release --no-restore
dotnet test .\StellaTide.slnx -c Release --no-build
```

Keep upstream release tags out of StellaTide. Pushing a `v*` tag starts the release workflow.
