# Activity dots and Codex hooks

[简体中文](ACTIVITY_DOTS.zh-CN.md) · English | [Home](../README.md) · [User guide](USAGE.md) · [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge)

This guide covers Windows. For the menu bar, see [Mac session activity](../src/StellaTide.Mac/README.md#session-activity).

Session dots track **Codex** conversations. [Enable Codex](USAGE.md#data-sources) under **Settings → Plugins → Data sources**. You can keep Antigravity quota pinned while the dots show Codex activity.

The taskbar shows how many sessions StellaTide is tracking. Open the panel and hover over a dot or `+N` to see session details. Click the dots at the top left to open the full list. The separate dot beside **Codex** shows [quota sync status](USAGE.md#sync-status).

You can skip hook setup if you only want to see quota and token usage. Already set up? Jump to [session states](#session-states) or [troubleshooting](#troubleshooting).

## Session monitoring

Open **Settings → Run → Integration** to check the status and expand **View hook configuration**.

On Windows, **Session monitoring** defaults to on when Codex is enabled. Turning it off hides the session dots and stops StellaTide from listening for events, checking session logs for tasks and polling for read receipts. Quota and Token Activity keep their own settings.

StellaTide keeps saved unread reminders and installed hooks. Codex can still run those hooks and update local recovery records. To stop the commands too, [review and remove the hooks](#remove-the-hooks). Turning monitoring back on rechecks hook trust and the read status of saved reminders.

## First-time setup

1. Click the gear on the main panel, or right-click the taskbar label and select **Settings**.
2. Open **Run → Integration**. Make sure **Session monitoring** is on. Expand **View hook configuration** under **Codex activity**.
3. Select **Review hooks**, check the proposed changes to `hooks.json`, then select **Install hooks**.
4. Select **Approve in Codex**. In the Codex CLI window that opens, paste or type `/hooks`. Compare the commands with the preview and trust only the matching StellaTide entries.
5. Return to StellaTide and look for **Activity dots are ready**. If the status hasn't refreshed, select **Check again**.

<details>
<summary>Hook setup in the earlier Windows layout without a monitoring switch</summary>

<p align="center">
  <img src="images/stella-hooks-demo-en.png" width="390" alt="Earlier Run settings with View hook configuration expanded. Select Review hooks when the status reads Setup required.">
</p>

</details>

StellaTide's hook commands contain `StellaTide.Activity.v1`. If you used Codex Usage Widget, you can keep its hooks and approve StellaTide's five entries separately.

| Entry in `/hooks` | What it tells StellaTide |
| --- | --- |
| `UserPromptSubmit` | You sent a message. Start tracking the new turn. |
| `Stop` | The turn stopped. Check the outcome. |
| `Interrupt` | You interrupted the turn. Clear the running dot. |
| `SessionEnd` | The session ended. Check any turn still being tracked. |
| `PermissionRequest` | Codex needs your approval. Show a purple dot. |

The next time you send a message, look for a blue dot on the panel. If you're already viewing the conversation when the reply arrives, Codex may mark it read immediately and the green dot may disappear right away.

### Updating existing hooks

If your hooks were installed with StellaTide for Windows 1.3.2 through 2.1.0, review the four updated commands for `UserPromptSubmit`, `Stop`, `Interrupt` and `SessionEnd`. They now replace the recovery record in one step and can recover from a damaged file. The `PermissionRequest` command is unchanged. Earlier installations may also need the UTF-8 input update for that command.

1. Open **Settings → Run → Integration → View hook configuration**. Under **Update available**, select **Review update**, check the preview, then select **Install hooks**.
2. In Codex CLI, open `/hooks`. Match the changed commands to the preview and trust each updated command. Return to StellaTide and check the status again.

If an update or removal would shift other commands in the same hook group, StellaTide leaves the file unchanged. Check that group in `hooks.json` before trying again. Review the new preview before confirming.

If only `PermissionRequest` changes and the other four hooks are current and trusted, review just the permission hook. The other four keep working while approval is pending.

## Session states

Each dot represents one local session, even when several commands run in parallel in that session.

| On the panel | What it means and what to do |
| --- | --- |
| Purple | **Waiting for approval**. Return to the conversation to review the request and decide whether to allow it. |
| Cyan | **Waiting for an answer**, or **Waiting for action** when a Claudian side chat needs your input but the request type is unclear. |
| Pulsing blue | **Running**. Codex is still working. |
| Solid amber | **Unconfirmed**. StellaTide is checking the turn's status. Give it a moment or check the conversation. |
| Green | **Completed**. Open the conversation to see the result. |
| Red | **Failed**. Open the conversation to see the error Codex reported. |

When a turn needs both approval and an answer, the dot turns purple first. Once the approval clears, the dot turns cyan if a question is still open. Interrupting a turn clears its dot.

### Find a session on the panel

Both **Compact** and **Detailed** layouts show up to six dots. StellaTide reserves one spot for each color currently present. With seven sessions running and one waiting for approval, you'll see five blue dots, one purple dot and `+2`. Hover over `+2` to see the other two sessions. Use the mouse wheel to scroll longer lists.

Click any dot or `+N` to see **all tracked Codex sessions**. You can also press Tab to focus the group, press Enter to open it and use the arrow keys or Page Up and Page Down to scroll. Click the group again or press Esc to close the list. The list still shows Codex sessions while you view Antigravity quota.

<p align="center">
  <img src="images/stella-approval-en.png" width="520" alt="Hovering over a purple dot shows Update the docs | Codex CLI | Waiting for approval for 2m">
</p>

In this example, **Update the docs** is a **Codex CLI** session. **2m** means StellaTide first saw the approval request two minutes ago. If the title is missing, StellaTide shows a label such as **Session 01**. An unknown source appears as **Codex**.

Green and red dots show how long ago the turn ended. Restarting StellaTide preserves the original end time. Even after you close a conversation, the reminder stays until StellaTide receives a read receipt or a new turn starts in that session.

For a Claudian session, [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) gives the open tab's custom label priority over the saved conversation title. Hover again after renaming a tab to see the new label.

**Temporary side chats in Claudian** need Windows 2.1.4 and Bridge 0.5.0 or later. [Update Bridge separately](https://github.com/XingHaiHuShen/StellaTide-Bridge#install-and-update). Existing hooks work unchanged. A label such as **Side chat 02 · Weekly report** uses the parent chat name. If no name is available, only the number appears. The side chat title and opening question stay in Claudian.

Even a collapsed side chat has its own dot while running. Confirmed permission requests take priority over questions. Ending the side chat or losing its signal for eight seconds clears the dot without an unread reminder. Main chats and Codex Desktop side chats keep their usual read receipts.

### Taskbar

![Taskbar indicators when idle, with 3, 9 and 25 sessions, and with a numeric count for 26 sessions](images/stella-taskbar-en.png)

- **Idle.** The taskbar shows one steady gray dot. The panel hides its session dots.
- **1–25 sessions.** Each session gets a dot. Running dots pulse in sequence in the taskbar text color. The pattern fills from the center outward when there is a center dot, moving clockwise around each ring.
- **Order.** The first approval request leads, followed by the first cyan dot. The remaining non-running sessions keep their session order. Running sessions fill the remaining spots.
- **26 or more sessions.** The exact count takes the color of the first dot.

Hover over the dots or the number for a breakdown by state, including unread results.

## Troubleshooting

### Why is a green or red dot still there after I read the reply?

Check the title and source, then open the latest reply in the corresponding client. Viewing a dot or the full list in StellaTide leaves the conversation's read status unchanged.

StellaTide clears the reminder when it receives a read receipt. Side chats in Codex Desktop have their own titles and read receipts. Open the side chat itself to review its reply. Reading the main chat alone leaves the side chat's reminder in place.

If several side chats respond slowly, StellaTide takes turns checking their receipts in the background. Hover again to request missing titles. Each hover reads the current names.

Some temporary sessions have no receipts. In that case the next turn in the same session clears the reminder. If you read the reply in Claudian, check that [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) is connected and open the reply with Obsidian in the foreground.

### Why hasn't the color changed after I approved a request or answered a question?

**Still purple?** Check the conversation for another request. In Codex Desktop or the CLI, the dot can stay purple after you approve a long command until all tools in the same batch finish.

**Still cyan?** Check that you've answered every question. StellaTide matches each question event to a reply. Ordinary questions in chat text don't trigger a dot. A client that omits the question event can cause StellaTide to miss it. If you skip a question and the client sends no receipt, the dot can stay cyan until the turn ends.

### Does an amber dot after a restart mean the task failed?

StellaTide is checking a turn it recovered after restarting. The tooltip shows how long the dot has been amber. The dot turns blue when Codex reports progress or confirms the turn is running. Only a confirmed failure turns it red.

If Codex marks the turn as interrupted but gives no end time, StellaTide checks whether another turn started later in the same conversation. If so, it clears the old amber dot. It keeps tasks confirmed to be running or waiting for approval or an answer.

### Why didn't a dot appear when I sent a message?

Open **Settings → Run → Integration** and check **Codex activity**. Expand **View hook configuration** for details.

| Status | What to do |
| --- | --- |
| Monitoring off | Turn on **Session monitoring**. If the change fails, try again. A save warning means the change took effect for now. Check the switch again after restarting StellaTide. |
| Setup required | Follow [first-time setup](#first-time-setup). |
| One step left / Review required | Select **Approve in Codex** or **Review in Codex**. Use `/hooks` to review untrusted or changed commands. |
| Installed · status unavailable | Select **Open hooks in Codex**. Use `/hooks` to verify that StellaTide's hooks are enabled and trusted, then return and select **Check again**. |
| Hooks are disabled in Codex | To enable hooks, change `hooks = false` to `hooks = true` under `[features]` in the Codex `config.toml` file. |
| Setup unavailable | Check the error details and file permissions. Run `codex --version` in PowerShell to check that the CLI is available. |
| Activity dots are ready | Check that StellaTide and the client you used share the same Codex home directory. Short tasks may show a dot only briefly. |

The default directory is `%USERPROFILE%\.codex`. If you set `CODEX_HOME`, StellaTide looks there for `hooks.json`, `config.toml` and session logs.

## Remove the hooks

You can remove hooks while monitoring is off. If you already disabled the Codex source, use the PowerShell steps below. Open **Settings → Run → Integration → View hook configuration** and select **Remove hooks**. If StellaTide finds matching entries, review the proposed changes to `hooks.json` and select **Remove hooks** again to confirm. StellaTide removes only exact matches for its own definitions and leaves other applications' hooks in place. You can disable the optional Bridge plugin separately in Obsidian.

<details>
<summary>Install or remove hooks in PowerShell</summary>

Open PowerShell in the folder containing `StellaTide.exe`. Choose one of the commands below, review the proposed changes and enter `y` to confirm. Press Enter without typing anything to cancel.

To install the hooks, run this command and then use `/hooks` in the Codex CLI to review and trust the entries.

```powershell
.\StellaTide.exe --install-activity-hooks
```

To remove StellaTide's hooks, run this command.

```powershell
.\StellaTide.exe --uninstall-activity-hooks
```

</details>

## Local data and privacy

StellaTide requests existing titles and sources only when you hover over a dot or `+N`, or open the list. It discards them when the popup closes. It matches questions and replies by ID in memory without saving or uploading conversation text. Codex manages its own sign-in credentials, read state and approval decisions.

The optional [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) plugin sends a local receipt for the exact turn you viewed, so StellaTide can dismiss its green or red dot. Claudian handles Codex read status independently. If the latest turn failed, open the conversation in Codex to clear its unread badge.

### Runtime behavior and recovery

<details>
<summary>How StellaTide recovers missed events and reminders</summary>

**Local delivery.** The first four hooks use a small PowerShell script to send events over the Windows named pipe `StellaTide.Activity.v1`, restricted to the current user. They retry brief connection failures. `PermissionRequest` sends a live signal only, with no retry, recovery file or approval decision.

StellaTide keeps two kinds of recovery records under `%LOCALAPPDATA%\StellaTide`.

- `activity-state` holds the latest lifecycle event for each session, including the session and turn IDs, event type and timestamp. StellaTide checks for changes every 500 ms while monitoring is on. It waits up to 30 seconds between retries of the same damaged record. A change in size or modification time prompts a new check on the next poll.
- `activity-reminders.json` holds the latest unread outcome per session. StellaTide rechecks read status when monitoring starts. If the file is busy, StellaTide retries on normal checks and on clean exit. If the file stays locked, reminders seen only in memory may be lost on exit.

**Missed events.** With monitoring on and the four lifecycle hooks enabled and trusted, StellaTide checks `CODEX_HOME/sessions` every second for new task events. Turn off both Token Activity and Usage analysis to stop token counting. Session monitoring keeps its own setting. Disabling or removing the lifecycle hooks stops this log check. After you re-enable them, the reader starts from a new baseline. A brief lock on `hooks.json` or `config.toml`, or a temporary failure to verify trust, pauses reading. StellaTide resumes from the previous position after trust is verified, even if the optional permission hook still needs an update.

The reader looks for starts (`task_started` or `turn_started`), progress (`item_completed`) and endings (`task_complete`, `turn_complete` or `turn_aborted`).

When monitoring starts, the reader looks back ten minutes in recently updated logs. For older logs, it initially records only the filename, size and creation time in memory. Later growth triggers a check even if Windows has yet to update the modification time. The reader checks the first ID in the filename against the session ID in the log header. An optional second ID never creates a separate dot.

The reader skips subagent copies and reads up to 1 MiB of events per file within an 8 MiB budget per pass. Very long lines or missing events can leave gaps. A newer historical end can retire an older reminder without replaying past notifications.

**Questions.** For asynchronous `AgentMessage` events, the reader matches the call ID and zero-based question index within the same session log and turn. An `accepted` response confirms delivery only. A legacy group receipt resolves the entire call. Synchronous `request_user_input` calls resolve on the matching `function_call_output`. The reader tracks up to 32 questions per call and 128 calls per turn, keeping open calls ahead of settled ones.

**Approvals.** The hook provides no tool ID. StellaTide matches the thread and turn in a local `token_usage_record` to the following `token_count` event to detect the end of a batch, without reading any token values. A single parallel tool finishing cannot clear the wait. If the marker is missing, the dot may stay purple until the turn ends.

**Outcomes.** StellaTide normally checks tracked turns every three seconds through `thread/turns/list`, with `itemsView` set to `notLoaded` and a five-second request timeout. A stop hides the running dot immediately and triggers a check. StellaTide retries for up to eight seconds while Codex saves history. A confirmed outcome requires the exact turn ID, a status of `completed`, `failed` or `interrupted`, and a positive completion timestamp. If the start was missed, the existing reminder stays visible until Codex confirms a later result. A delayed stop alone cannot clear it.

If Codex reports an unloaded thread for a recovered start, or repeatedly for a live start with no other evidence, StellaTide hides the unresolved dot and checks again once a minute. Fresh events can restore the dot. A confirmed completion or failure of an observed turn can still produce a reminder after this delay.

**Read receipts.** StellaTide checks tracked thread IDs in the experimental `readStates` map from `thread/list`. If a tracked thread is missing from the list, StellaTide checks its ID with `thread/read` without loading turns. For an attached side chat it uses that chat's own `readState`. It ignores previews and requires a valid revision and a null `firstUnread` value to confirm a read. A Bridge receipt must match the thread, turn and confirmed outcome. Saved receipts never trigger a write to Codex. A live Bridge wait for another turn can appear in place of the reminder without marking it read.

</details>
