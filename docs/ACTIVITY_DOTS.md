# StellaTide activity dots

Activity dots show whether Codex is working without estimating activity from rate-limit
changes. The widget receives lifecycle signals from official local Codex hooks and keeps the
state in memory, with minimal per-session delivery recovery files.

[Back to the README](../README.md)

## What the widget tracks

- One quiet dot while Codex is idle and a three-dot wave while work is active
- Start and completion events for parallel Codex sessions
- One active turn per session, so one completed session cannot hide another active session
- A completion animation after the final active turn finishes

The activity monitor accepts only the lifecycle event type and the session and turn identifiers
provided by Codex hooks. While activity is present, it also checks turn completion metadata
through the official local app-server protocol, with turn items omitted. It does not collect
prompts, responses, transcript contents, transcript paths, or model output.

## Set up in the widget

StellaTide uses the `hooks.json` file in `CODEX_HOME`, which defaults to `~/.codex`.
If you already use Codex Usage Widget, its handlers stay in place. Install and approve
StellaTide's four definitions separately. Look for `StellaTide.Activity.v1` in the commands.

1. Open **Settings** from the desktop widget, taskbar-label menu, or tray menu, then find
   **Codex activity** under **Run → Codex integration**.
2. Select **Review hooks**.
3. Review the proposed `hooks.json` content and select **Install hooks**.
4. Select **Approve in Codex**.
5. Paste `/hooks` into Codex and trust the new `UserPromptSubmit`, `Stop`, `Interrupt`, and `SessionEnd`
   definitions.
6. Return to Settings and select **Check again**.

Codex owns hook trust. New or changed definitions require approval in Codex. The widget only
reads the reported trust state.

To remove the handlers, return to **Codex activity** under **Settings → Run → Codex integration** and
select **Remove hooks**. The widget preserves unrelated hooks and unknown configuration fields.

## Command-line setup and removal

From PowerShell in the directory containing `StellaTide.exe`, run the following command,
review the proposed changes and confirm. Then approve the four definitions in Codex with `/hooks`.

```powershell
.\StellaTide.exe --install-activity-hooks
```

To remove StellaTide's handlers, run the following command and confirm the changes.

```powershell
.\StellaTide.exe --uninstall-activity-hooks
```

Only exact matches for StellaTide's hook definitions are removed. Definitions from
Codex Usage Widget and other applications stay in place.

## Privacy and local transport

- Hook signals use the current-user-only named pipe `StellaTide.Activity.v1`.
- A small PowerShell bridge sends the signal without starting the WPF widget for each event.
- Only the latest event kind, session id, turn id and timestamp per session are saved in
  `%LOCALAPPDATA%\StellaTide\activity-state` for delivery recovery. Prompt text,
  responses and transcript contents are excluded.
- The widget does not read Codex authentication data.
- No hook data is sent to telemetry, analytics, or a remote backend.

Hook installation is always explicit. Normal widget startup does not create or modify hook
configuration.

## Runtime behavior and recovery

Activity state can be recovered from the bridge's latest per-session state files, checked
every 500 ms. A start from before widget launch is shown as uncertain until confirmed.
Tasks that began before these hooks were installed cannot be reconstructed.

Each session owns at most one active turn. A later `UserPromptSubmit` replaces an orphaned
turn in that session, and a late `Stop` for the old turn cannot clear the new one. Duplicate
events are harmless. `SessionEnd` removes only the matching session.

While activity is present, the widget checks every three seconds whether each tracked turn has
finished. It uses `thread/turns/list` with `itemsView: "notLoaded"`, follows pagination, and
clears a turn only when its exact identifier has a terminal status and an explicit completion
timestamp. A late result cannot clear a newer turn in the same session. No checks are sent
while idle, and each turn's check has a five-second request timeout.

This requires a Codex CLI that supports `thread/turns/list` and completion timestamps, verified
with CLI 0.154.0. Unsupported requests, unavailable history, missing turns, and failed checks
preserve tracked turns; failed checks show uncertainty when no confirmed running turn remains.
In particular, a separate app-server can reconstruct a running
turn as `interrupted` without a completion timestamp; that is not evidence of completion.

If Codex terminates without recording completion or sending a final lifecycle event, a later
turn in the same session replaces the stale turn. Restarted widgets recover old starts as
uncertain rather than asserting that they are still running. The widget never expires activity solely because a task has run
for a long time.

If the widget is closed, the hook bridge saves minimal recovery state and exits successfully
after bounded connection retries. Codex continues normally.
