# StellaTide Bridge

[简体中文](README.zh-CN.md) · English | [Home](../../README.md) · [User guide](../../docs/USAGE.md)

View a Codex reply in Claudian and StellaTide clears its reminder. StellaTide also shows your custom tab names and flags conversations waiting for your approval or an answer.

Bridge is an optional Obsidian plugin for **main Codex chats in Claudian on Windows**. It skips side chats, fork previews and temporary sessions. If you only use Codex Desktop or the CLI, StellaTide works on its own.

> **Sync Codex read status is on by default.** To keep unread badges in the Codex sidebar, turn this off in **Obsidian → Settings → StellaTide Bridge**. Viewing a reply in Claudian will still clear its StellaTide reminder.

## Install and update

Run StellaTide and Obsidian 1.13.0 or later under the same Windows account. Enable Claudian in your vault, confirm you can use Codex there, then [set up StellaTide's activity hooks](../../docs/ACTIVITY_DOTS.md#first-time-setup).

Bridge requires no extra hooks. You can keep Claudian's permission for other plugins to act on your behalf disabled. Bridge never sends messages or approves requests for you.

### Add it to your vault

1. Download **`StellaTide-Bridge-<version>.zip`** from [GitHub Releases](https://github.com/XingHaiHuShen/StellaTide/releases/latest). Bridge has its own ZIP and version number, separate from the Windows widget.
2. Extract the ZIP. It contains one folder, `stellatide-bridge/`, with `main.js`, `manifest.json` and `LICENSE`. Copy that folder into your vault's `.obsidian/plugins/` directory, alongside `realclaudian`. If you use a custom configuration folder, substitute it for `.obsidian`.
3. In **Obsidian → Settings → Community plugins**, refresh the list and enable **StellaTide Bridge**.
4. Open **Settings → StellaTide Bridge**. Look for **Connected** next to the Claudian version and choose whether to sync read status.

**To update**, disable Bridge in Obsidian, copy the three files from the extracted folder into the existing `stellatide-bridge/` folder and enable Bridge again. Keep the existing `data.json` to preserve your sync preference.

### Build the plugin

You need Node.js 24 or later only if you build Bridge from source. Open PowerShell at the root of the StellaTide repository and run these commands.

```powershell
node --test integrations/obsidian/tests/*.test.js
node integrations/obsidian/build.js
node --check artifacts/obsidian/stellatide-bridge/main.js
```

These commands run the tests and generate `main.js` and `manifest.json` in `artifacts/obsidian/stellatide-bridge/` for local installation. To build a distributable ZIP with the license included, run `.\scripts\package-bridge.ps1` in PowerShell 7 instead.

## Try it out

Let a Codex task in Claudian finish in the background. On StellaTide's main panel, hover over the green dot or `+N` to find the conversation. Return to Obsidian, open that conversation and wait for the latest reply to load. Its reminder should disappear while the others stay in place.

| What happens in Claudian | What you see in StellaTide |
| --- | --- |
| Codex asks for approval | A purple dot takes priority over unanswered questions. Review the request in Claudian. |
| A question remains after all approvals are resolved | The dot stays cyan until you answer the last question. If the task is still running, the dot on the main panel pulses blue again. |
| A turn finishes or fails | Green means completed and red means failed. A reply that finishes while you're looking at the chat counts as viewed. |
| You rename a tab | Move the pointer away and hover again to see the new name. |

### Which name appears?

When Codex confirms that Claudian created the conversation, StellaTide asks Bridge for its name. It checks these names in order and displays the first one it finds.

**Custom label on the open tab → Saved Claudian title → Codex title → Session number**

For example, rename the **Organize notes** tab to **Weekly report**. The new label appears the next time you hover.

<p align="center">
  <img src="../../docs/images/stella-claudian-en.png" width="520" alt="Hovering over the green dot shows Weekly report | Claudian | Completed · 3m ago">
</p>

Reset the label or close the tab and StellaTide shows **Organize notes** again if Claudian still has that saved title. Hovering never opens a conversation, marks it as read or changes its title.

### When does Codex mark a conversation as read?

StellaTide clears the reminder for a single turn. **Codex marks the entire conversation as read**, so Bridge checks a few more things before syncing.

- Obsidian has focus, the conversation is visible and fully loaded, and the last reply matches the latest result.
- Claudian's local Windows connection to Codex is active. The latest reply and read status stay the same throughout the check.
- All unread turns are among the latest 100 and have loaded in order. Every unread turn before the latest one must have completed successfully.

**If you manually mark a chat as unread, Bridge leaves that mark in place.** Keep the chat visible if a turn is still finishing, the connection is temporarily unavailable or a query times out. Bridge can recheck up to twice within eight seconds. It submits at most one read update per visit. Turning sync off cancels further checks, though a request already sent may finish. Turning it back on takes effect the next time you view the conversation.

## Troubleshooting

Start in **Obsidian → Settings → StellaTide Bridge**. Bridge checks the interfaces Claudian provides, so a version change alone won't disable it.

| Connection status | What to check |
| --- | --- |
| Connected | Bridge can observe Claudian even with no chats open. This status doesn't tell you whether StellaTide is running or Codex accepted a read update. |
| Disconnected | Make sure Claudian is installed and enabled in this vault. |
| Incompatible interface | A required interface is missing. Bridge pauses the affected features. Check for a compatible plugin update. |
| Temporarily unavailable | Bridge encountered a runtime or storage error and will retry automatically. Revisit the conversation once it reconnects. |

**The green or red dot is still there after I read the reply.** Bridge skips replies already on screen when it starts or reloads. Switch tabs and come back, then keep the chat visible while Claudian finishes loading and saving. If a task failed too quickly for Bridge to verify it, the red dot can stay until Codex marks the chat as read or you start a new turn in it.

**The green dot is gone but Codex still shows an unread badge.** Check that sync is on. Claudian and Codex Desktop usually run separate local servers. Even after the read position changes, the badge may stay until the desktop app refreshes its list. To review the result immediately, open that conversation in Codex.

If the badge persists, switch to another Claudian tab and back. Keep the chat visible while the latest reply loads and saves. A new reply during the check, incomplete history or an earlier unread turn that failed or was interrupted can prevent the Codex update. StellaTide can still clear its reminder for the individual turn.

**I still see the old title or a number.** Make sure the right vault is open. If two windows use different tab labels for the same chat, Bridge falls back to the saved Claudian title. If multiple vaults return conflicting titles, StellaTide uses the Codex title or session number.

## Local data and removal

Bridge supplies titles on demand through a local Windows named pipe. StellaTide discards them when the popup closes. Bridge has no network client and never stores chat text, prompt options, commands, tool results or credentials.

Each vault keeps one file under `%LOCALAPPDATA%\StellaTide\bridge-v1` with up to 256 read receipt hashes and 64 temporary records for pending approvals and questions. The hashes let StellaTide check reminders after a restart. They can't trigger a Codex read update. Temporary records contain thread and turn IDs, status flags and timing information. They expire after eight seconds without a refresh.

**Bridge can keep syncing read status after you quit StellaTide.** To disconnect it, disable or uninstall **StellaTide Bridge** in Obsidian's **Community plugins** settings. Once it's disabled in every vault, you can delete the `bridge-v1` folder to clear the local records for all vaults. StellaTide, Claudian, your Codex hooks and previous Codex read updates stay intact.

<details>
<summary>Technical details for maintainers</summary>

- **Read receipts.** Bridge matches the native thread ID, turn ID and outcome. For a confirmed success it can match the final visible reply even if Claudian has renumbered the messages or released the execution session. Failures require a verified live session. An interruption or an ambiguous match never clears a reminder.
- **Codex read sync.** Bridge uses Claudian's existing Windows app-server connection. It gets the read revision with `thread/read` (without turns), verifies the unread range with `thread/turns/list` (without items), then supplies that revision to the experimental `thread/readState/update` endpoint. A transient failure before submission allows rechecks after 300 ms and then 1,200 ms. Once Bridge observes an unread range, the first unread turn and revision must stay the same. A conflict or timeout on the update ends the attempt.
- **Storage and timing.** Bridge atomically replaces a JSON file named after a hash of the vault ID. Each receipt is a SHA-256 digest of the thread ID, turn ID and outcome. Bridge listens for interaction events, checks for changes every 300 ms and refreshes active waits every two seconds. StellaTide checks the directory twice a second.
- **Title lookups.** Each vault has its own pipe. StellaTide sends a fresh nonce and SHA-256 digests for the requested threads. Bridge checks open tabs and loaded conversation metadata and returns only matching titles, up to 128 characters each.

</details>
