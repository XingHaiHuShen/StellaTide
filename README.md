<img src="assets/brand/StellaTide.svg" width="72" height="72" alt="StellaTide">

# StellaTide · 星汐

English | [简体中文](README.zh-CN.md)

StellaTide is a Windows desktop and taskbar widget for Codex. See how much of your
5-hour and weekly limits remains, compare weekly usage with an even pace, and
review 28 days of token activity. It runs locally through the official Codex CLI.

[XingHaiHuShen](https://github.com/XingHaiHuShen) maintains StellaTide independently.
It builds on [Codex Usage Widget](https://github.com/ognjeeen/codex-usage-widget)
by Ognjen Marinković under the [MIT License](LICENSE) and preserves the original
Git history. This project is unaffiliated with OpenAI.

> **StellaTide 1.0.0** is in development and has not been released yet.
> The screenshots below show the earlier Codex Usage Widget interface.

[Reliability notes](docs/LOCAL_FIXES.md) · [Build from source](#development)

![Codex Usage Widget showing 5-hour and weekly limits](docs/images/desktop-widget-limits.png)

## Quick start

StellaTide requires Windows 10 version 1809 or newer and a locally signed-in Codex CLI.
If the CLI is outside `PATH`, set `STELLATIDE_CODEX_PATH` to the full path of `codex.cmd`
or `codex.exe`.

1. Install the .NET SDK specified in [global.json](global.json).
2. Clone this repository and [run the widget from source](#development).
3. If usage does not appear, check `codex --version` and run `codex login` in PowerShell.
   For a custom CLI path, use `& $env:STELLATIDE_CODEX_PATH` in place of `codex`.

You can also [build a portable ZIP](#build-a-portable-release) and run
`StellaTide.exe` from the extracted folder. The build includes the .NET
runtime and is unsigned, so Windows may show an unknown-publisher warning.

When Windows starts the executable from a temporary ZIP location, StellaTide copies the
executable and license to `%LOCALAPPDATA%\StellaTide\app\<version>` and relaunches there.
An executable started from an extracted folder continues to run there.

### Switching from Codex Usage Widget

StellaTide has its own single-instance lock and leaves your previous installation intact.
On first launch, it imports up to eight display preferences from `%LOCALAPPDATA%\CodexUsageWidget`,
filling only missing settings. The two apps then keep their preferences separately.

Enable **Start with Windows** separately under **Settings → Run**. To use [activity dots](#activity-dots),
install StellaTide's hooks and approve them in Codex even if you trusted the earlier widget.

## What it shows

- Remaining percentage and reset time for every general Codex usage window
- A selectable displayed limit shared by the widget headline, taskbar label, and tray icon
- Compact and detailed desktop-widget layouts selected from Settings or the quick chevron,
  including credits, spend controls, earned-reset expiration and redemption, token activity,
  and model-specific limits when Codex returns them
- System, light, and dark themes with five preset accent colors selected from Settings
- Automatic Windows-language selection with English fallback, plus English and Simplified
  Chinese overrides in Settings
- Windows regional, 24-hour, and 12-hour time formats selected from Settings
- A movable, always-on-top desktop widget and a compact label beside the notification area
- Per-session activity dots with recovery for missed local Codex hooks
- Automatic refresh every two minutes, on rate-limit notifications and at general quota resets
- Fullscreen-aware taskbar behavior, per-monitor DPI support, and optional start with Windows
- Local logs for diagnostics, with no telemetry or remote backend

## Display modes and limit selection

**Desktop widget.** Shows the selected limit as the headline and keeps every general limit
visible below it. Compact mode focuses on limits; Details adds account and token activity.

**Taskbar label.** Shows the same selected percentage beside the Windows notification area.
The StellaTide tray icon shows a colored dot for the selected limit. Hover over it to see
the remaining percentage. The dot turns amber at 25% remaining and red at 10%.

Use **Settings → Plugins → Detail modules** to switch the three built-in plugins on or off.
The compact view, taskbar and tray keep showing fresh quota readings when you disable
Overview or Credits & Limits.
Turning off Token Activity stops both account token requests and local token scans.
Switching to Compact leaves enabled plugins running.

Under **Usage display**, choose `5h limit`, `Weekly limit`, or `Most constrained`.
The 5-hour window is the default. Available windows depend on the Codex account, so the
widget falls back to an available window when Codex does not return the selected one.

![Codex Usage Widget detailed preview](docs/images/detailed-widget.png)

Token activity shows the last 28 calendar days. Each day uses the account total when
available, with local Codex session counts filling missing days. StellaTide checks local
counts every five seconds. It queries the account when the plugin starts, when the local
date changes and on manual refresh, then closes that connection. If a request fails,
the last successful account reading stays available. Hover over a day to see its source.
The summary metrics come from the account. Token counts are informational.

In compact mode and the detailed Overview, the weekly limit shows a signed margin such as `Margin +15%`.
A positive margin means more quota remains than an even pace through the account's
seven-day cycle would leave. A negative margin means less remains. Diagonal stripes mark
the gap, and hovering over the progress bar shows the actual and reference usage.
The widget uses the account's reset time to calculate the reference and hides the margin
when cycle timing is missing or expired.

When earned rate-limit resets are available, expand **Rate-limit resets** in the detailed
widget to see each expiration time. **Use reset** always requires confirmation, consumes the
selected earned reset, and lets Codex apply it to an eligible rate-limit window.
If the earlier widget has a pending reset for the same credit, resolve it there before
trying again in StellaTide.

![Codex Usage Widget taskbar label preview](docs/images/taskbar-label.png)

Select the `−` button to move the widget to the taskbar. Left-click the taskbar label
to show or hide the panel. Right-click it to refresh, open Settings, check for updates,
or exit. The tray icon menu also lets you change the display mode.
The gear button opens Settings inside the widget. Language, time format,
theme, accent color, widget layout, displayed limit, and Start with Windows changes apply as
soon as they are selected.
Under **Settings → Interface → Display**, **Hide scroll bars** hides the bars in
both Details and Settings. The mouse wheel and touchpad still scroll the content.
Find **About** at the bottom of **Settings → Run**. **Check for updates** opens
[StellaTide releases](https://github.com/XingHaiHuShen/StellaTide/releases).

## Activity dots

The main panel shows one dot per local Codex session, up to six dots plus a `+N` count.
Pulsing blue means running. A solid amber dot means the state is uncertain. Purple means
Codex requested approval. Cyan means at least one question needs a reply. Approval
takes priority. For recognizable Desktop and CLI events, the widget matches individual
replies and keeps the dot cyan when an async tool only acknowledges delivery.
Green (completed) and red (failed) stay until Codex marks
the conversation read or a new turn starts in that session. Without a read receipt,
the next turn clears the result. Interruptions disappear. Hover over a dot to see its
title, originating client and time spent in the observed state. Hover over `+N` to
scroll through the other sessions. The widget requests titles and origins locally
on hover and discards them when the popup closes. Missing titles use stable numbers.
Unknown origins display as Codex. Chat previews never supply a title.

The optional [StellaTide Bridge](integrations/obsidian/README.md) for Obsidian reports
questions and approvals in Claudian's Codex main chats. Settings show the installed
Claudian version and connection status. Compatibility depends on the available
interfaces. Hovering over a dot or `+N` shows the current Claudian title for an
exactly matched thread. Viewing the matching reply in Claudian clears its
StellaTide reminder. By default, the plugin also marks
verified replies read in local Codex. Disable **Sync Codex read status** under
**Obsidian → Settings → StellaTide Bridge** for widget-only acknowledgements.

The taskbar shows a gray dot when idle, one dot per session up to 25, and the
exact number above 25. Running dots pulse in the taskbar text color. Approval
gets the first position, at the center when the pattern has one. Hover over
the indicator for counts by state.

StellaTide uses official hooks over a current-user-only named pipe. With the four lifecycle hooks
enabled and trusted, it also checks local Codex session logs for missed task events.
This check runs independently of Token Activity. The reader uses session and turn IDs,
event types and timestamps. It matches question IDs and reply status in memory only.
Missing events can hide a question or leave a skipped question pending until the turn ends.
The local Codex app-server confirms outcomes and read
status. The widget ignores chat previews and never changes read status or grants approval.

StellaTide uses `CODEX_HOME` for hook configuration and local session logs, defaulting
to `~/.codex`. To enable activity dots, follow these steps.

1. Open **Settings → Run → Codex integration** and find **Codex activity**.
2. Select **Review hooks**, review the proposed `hooks.json` change, then select **Install hooks**.
3. Select **Approve in Codex**, enter `/hooks`, and review StellaTide's
   `UserPromptSubmit`, `Stop`, `Interrupt`, `SessionEnd` and `PermissionRequest` hooks.
   If you already trusted the first four, only `PermissionRequest` needs approval.
4. Return to the widget and select **Check again**.

Installation is always explicit. The widget never installs hooks during normal startup.
See [Activity dots](docs/ACTIVITY_DOTS.md) for privacy details, command-line setup, removal,
and recovery behavior.

## Privacy and local data

The widget uses the locally installed Codex CLI. Activity dots and Token Activity
also read task events and token counts respectively from local session logs. It does not store
or send transcript content. It does not scrape a browser,
read authentication secrets, send telemetry, or use a remote backend. Codex remains the
owner of authentication.

StellaTide stores the following files under `%LOCALAPPDATA%\StellaTide`.

- `app\<version>\StellaTide.exe` and `LICENSE`: stable copy and license after a direct ZIP launch
- `.legacy-preferences-imported`: records completion of the one-time preference import
- `display-mode.txt`: desktop or taskbar display preference
- `widget-density.txt`: compact or detailed widget preference
- `scroll-bars.txt` stores the shared scroll bar preference for Details and Settings.
- `detail-modules.txt` records which built-in plugins you turned off. Existing selections carry over.
- `displayed-limit.txt`: selected summary limit
- `theme.txt`: system, light, or dark theme preference
- `accent-palette.txt`: selected preset accent color
- `language.txt`: system, English, or Simplified Chinese language preference
- `time-format.txt`: Windows regional, 24-hour, or 12-hour time preference
- `pending-rate-limit-reset.json`: an unfinished reset attempt kept until Codex returns a
  definitive outcome, so a retry cannot consume another reset
- `logs\stellatide-YYYYMMDD.log`: diagnostic logs retained for 14 days
- `activity-state\<session-id>.json`: latest minimal lifecycle state for local delivery recovery
- `activity-reminders.json` stores the last pending result per session until it clears.
- `token-activity.cache` speeds up local Token Activity after restart. It stores up to
  28 days of daily counts, file metadata and verification hashes. It contains no
  paths, titles or message text. Disabling the plugin pauses reads and writes.
  Delete this file while StellaTide is closed to rebuild the index on the next run.
- The optional `bridge-v1` folder contains bounded local receipt digests and transient waits from Obsidian.

The widget displays ChatGPT and Codex subscription limits. It does not display OpenAI API
billing or API-key usage.

## Uninstall

1. If you installed StellaTide's hooks, select **Remove hooks** under **Settings → Run → Codex integration**.
2. Turn off **Start with Windows** under **Settings → Run**.
3. Exit StellaTide and remove its extracted folder.
4. To discard StellaTide's local settings, logs and installed copy, remove `%LOCALAPPDATA%\StellaTide`.
   Codex Usage Widget keeps its own files and startup entry.

## Development

The repository pins the .NET SDK in `global.json`. Build `StellaTide.slnx` to produce
`StellaTide.exe` and the test assembly.

```powershell
dotnet restore .\StellaTide.slnx
dotnet test .\StellaTide.slnx -c Release
dotnet run --project .\src\StellaTide\StellaTide.csproj
```

To preview both general rate-limit windows without reading Codex usage, close any running
StellaTide instance and start a local preview build.

```powershell
dotnet run --project .\src\StellaTide\StellaTide.csproj -p:EnableUsagePreview=true -- --preview-usage
```

Preview data reports 80% remaining for the 5-hour limit and 15% remaining for the weekly
limit. This mode skips the legacy preference import. Standard release builds do not
accept the preview flag.

Warnings are treated as errors and the recommended .NET analyzers run during every build.

## Build a portable release

```powershell
.\scripts\publish.ps1 -Runtime win-x64
```

The script runs the complete test suite and creates
`artifacts/release/StellaTide-win-x64.zip`. It also supports `win-arm64` through the
`-Runtime` parameter. See [Releasing](docs/RELEASING.md) for the full maintainer workflow.

## Architecture

See [Architecture](docs/ARCHITECTURE.md) for module responsibilities, runtime flow, and
extension guidance.

## License

Released under the [MIT License](LICENSE). You may use, modify, fork, publish, redistribute,
sublicense, or sell copies of the software as long as you retain the copyright notice and
license text.
