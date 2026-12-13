# StellaTide activity dots

Activity dots show whether Codex is working without estimating activity from rate-limit
changes. The widget receives lifecycle signals from official local Codex hooks and keeps the
state in memory, with minimal per-session delivery recovery files.

[Back to the README](../README.md)

## What the widget tracks

- The compact and detailed panel headers show up to six dots and a count of additional sessions.
- A session pulses blue on the panel while running. Solid amber means uncertain.
  Hover labels show the existing Codex title, originating client and observed state
  duration. The scrollable `+N` popup lists exactly the sessions without a visible dot.
  Session numbers remain stable while tracked and replace missing titles. Hover
  queries use specific thread IDs. For Claudian chats, a connected StellaTide
  Bridge prefers a matching open tab's custom label over the saved conversation
  title. Renames appear on the next hover. Titles stay in memory only while displayed.
- A purple dot means Codex requested approval. Only Codex handles the decision.
  Cyan indicates an unanswered question in Codex Desktop, the CLI or Claudian.
  An approval takes priority over questions on the same turn.
- Confirmed success appears in green and failure in red until the conversation is marked read.
  An interrupted turn disappears without either alert. A new turn replaces the previous result.
- The taskbar shows a single gray dot when idle. Up to 25 sessions each get a dot
  in a 16 × 16 DIP slot. A pending approval takes the first position. Other special
  states follow in session order, from the center outward and clockwise on each ring.
  Running dots fill the remaining positions and pulse in the taskbar text color.
  At 25 sessions the pattern has a center, eight inner dots and sixteen outer dots.
  From 26 onward the count takes the first position's color. Hover for a breakdown.

The monitor combines hook signals with local task events and queries the official local
app-server with turn items omitted. It extracts session and turn IDs, event types and
timestamps. Request IDs and question indices are matched in memory only. The widget
does not store or upload prompts, responses or model output.

## Set up in the widget

StellaTide uses the `hooks.json` file in `CODEX_HOME`, which defaults to `~/.codex`.
If you already use Codex Usage Widget, its handlers stay in place. Install and approve
StellaTide's definitions separately. Look for `StellaTide.Activity.v1` in the commands.

1. Open **Settings** from the desktop widget, taskbar-label menu, or tray menu, then find
   **Codex activity** under **Run → Codex integration**.
2. Select **Review hooks**.
3. Review the proposed `hooks.json` content and select **Install hooks**.
4. Select **Approve in Codex**.
5. Paste `/hooks` into Codex. Review `UserPromptSubmit`, `Stop`, `Interrupt`, `SessionEnd`
   and `PermissionRequest`. Upgrades preserve the first four definitions and their trust.
6. Return to Settings and select **Check again**.

Codex owns hook trust. New or changed definitions require approval in Codex. The widget only
reads the reported trust state.

To remove the handlers, return to **Codex activity** under **Settings → Run → Codex integration** and
select **Remove hooks**. The widget preserves unrelated hooks and unknown configuration fields.

## Command-line setup and removal

From PowerShell in the directory containing `StellaTide.exe`, run the following command,
review the proposed changes and confirm. Then approve the new definitions in Codex with `/hooks`.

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
- `activity-reminders.json` stores session ID, turn ID, outcome and timestamp for
  pending results only. The widget checks them against Codex on startup.

Hook installation is always explicit. Normal widget startup does not create or modify hook
configuration.

## Runtime behavior and recovery

The bridge writes the latest event per session and sends a pipe message. The widget
checks its recovery files every 500 ms. A recovered start predating launch is uncertain
until Codex confirms it. A fresh event or a matching `inProgress` restores the running dot.

With the four lifecycle hooks active and trusted, the widget checks `CODEX_HOME/sessions` once
per second for newly appended task events. This runs independently of Token Activity.
Startup looks back ten minutes in recently updated sessions. A newer historical end
retires a saved reminder for an older turn without replaying past notifications.
The reader matches the file's session ID, skips subagent copies, and handles
`task_started`, `item_completed`, `task_complete`, `turn_aborted` and their supported
turn equivalents. It reads up to 1 MiB of events per file per pass within an 8 MiB
total budget. Very large lines and sessions with no lifecycle evidence can be missed.
Removing or disabling the hooks stops this extra log check.

For Desktop and CLI sessions, the reader pairs an asynchronous `AgentMessage`
with the system reply envelope in the same rollout and turn. The call ID and
zero-based question index identify each reply. A legacy group receipt resolves
its entire call. An `accepted` tool response only confirms delivery. Synchronous
`request_user_input` calls resolve on their matching `function_call_output`.
The widget tracks up to 32 questions per call and 128 calls per turn, keeping
open calls ahead of settled IDs. The last matching reply clears the cyan dot.
Regular tool progress leaves questions pending. A new turn, interruption or
confirmed outcome supersedes the wait. Some clients omit question events or
skip receipts, so a question can be missed or stay visible until the turn ends.
Startup recovery is limited to the same recent log window as other activity.

`PermissionRequest` adds a live signal to the same pipe. It returns no approval
decision and stores no tool input. The four lifecycle hooks work while this fifth
hook awaits trust. The approval hook has no tool ID and a separate app-server does
not receive the host's approval decisions. The monitor pairs the thread and turn
in a local `token_usage_record` with the following `token_count` event that Codex
emits after draining the batch. It reads no token values for this check. A single
parallel tool finishing cannot clear the wait. The dot can remain purple after
approval until the batch finishes, or until the turn ends if the marker is missing.

The widget checks pending results with the local experimental `thread/list`
`readStates` map, filtering for the tracked session IDs only. It ignores the
accompanying previews and never changes Codex read state. The Codex reader requires
`firstUnread: null` on a valid receipt to clear a result. Missing receipts and
unavailable servers keep the dot until a new turn or a confirmed read.
Opening or hiding the widget does not acknowledge a conversation.
The optional [StellaTide Bridge](../integrations/obsidian/README.md) supplies a
second, local receipt source for Claudian. Its receipt must match the thread,
turn and confirmed outcome. An approval takes priority over a pending question.
By default the Obsidian plugin can also mark a verified visible reply read
through Claudian's local Codex connection. Its **Sync Codex read status** toggle
is independent of widget reminders. Stored snapshots never trigger native writes.
Disconnecting the bridge leaves the underlying Codex signals in control.

While a turn is tracked, StellaTide checks its status every three seconds with
`thread/turns/list` and `itemsView: "notLoaded"`. Each request has a five-second timeout.
A stop removes the running indicator immediately and triggers a result check. If history
is still being written, the widget retries briefly. Only an exact turn match with
`completed`, `failed` or `interrupted` and a positive completion timestamp counts as a
confirmed outcome. A separate app-server can report a running turn as `interrupted`
without that timestamp. A failed lookup never triggers a red or green alert.

If Codex explicitly reports an unloaded thread for a restored start or repeatedly for
an uncorroborated live start, the widget hides the unresolved dot and checks once a
minute. Fresh events can restore it. Other uncertain turns stay visible. No task is
marked complete just because time has passed.

A new turn replaces the previous one in the same session. A delayed stop for the
old turn cannot mask a newer start or clear its result. Confirmed outcomes update
the bridge's saved start only when its session,
turn and timestamp still match, so restarts do not replay old results.

If the widget is closed, the hook bridge saves minimal recovery state and exits successfully
after bounded connection retries. Codex continues normally.
