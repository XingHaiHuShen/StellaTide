# StellaTide Bridge

StellaTide Bridge is an optional Windows companion for Claudian's Codex main chats.
StellaTide works on its own when Obsidian is absent, closed or disabled.
Open **Obsidian → Settings → StellaTide Bridge** to see the installed Claudian
version and live connection status. The bridge checks the available interfaces
on each release. A version change alone does not disable the adapter.

- **Connected** means the bridge can observe Claudian. No open Codex chat is required.
  This status does not confirm that the Windows widget is running or that Codex
  accepted a read update.
- **Disconnected** means Claudian is missing or disabled.
- **Incompatible interface** means an expected interface is missing. The bridge
  suspends affected observations and cancels their pending read checks.
- **Temporarily unavailable** indicates a runtime or storage error. The bridge
  checks again automatically and treats existing visible history as a baseline
  when reconnecting.

## What changes

- Viewing a fully loaded, visible conversation in a focused Obsidian window clears
  the matching green or red StellaTide reminder. A reply that finishes in view also
  counts. Installing the plugin with old history already on screen does not
  acknowledge that history. Reopen the specific conversation to review it.
  If Claudian restores a background reply with a new local message number or
  releases its execution session, the bridge still checks the native thread and
  turn IDs against the confirmed success and the visible last reply.
- Hover over a Claudian dot or `+N` in StellaTide to see the custom label of the
  matching open tab. Renaming or resetting a tab takes effect on the next hover.
  The saved conversation title is used if the label is missing or conflicting.
  If the vault is closed or the thread cannot be matched, the widget keeps the
  Codex name or its local session number. A lookup never opens a tab or marks it read.
- A pending approval is purple. A question awaiting an answer is cyan. Purple takes
  precedence until the last approval settles. The cyan dot stays while any question
  for the turn remains open. A running turn then returns to its ordinary indicator.
- **Sync Codex read status** is on by default in **Obsidian → Settings → StellaTide Bridge**.
  Opening the latest reply can also mark the local Codex conversation read. Switch
  this off for StellaTide-only acknowledgements. The plugin never opens a
  conversation, sends a message or grants approval.
- An interrupted turn, an ambiguous identity, a different turn or a missing native
  failure result cannot acknowledge a reminder. A very short failed turn missed
  by the adapter can therefore leave a red dot. Side chats, fork previews and
  ephemeral sessions are outside the adapter's scope.

## Native read sync

The plugin borrows Claudian's existing Windows app-server connection. It requests
the local read revision with `thread/read` (without turns), checks the latest
result through `thread/turns/list` (without items), and submits that revision
once to the experimental `thread/readState/update` endpoint. If several replies
are unread, the loaded conversation must contain the complete range in order,
within one page of up to 100 turns. Explicit manual unread marks are preserved.

The view must stay visible, focused, fully loaded and bound to the same result.
A changed revision, missing connection, incomplete history or unsupported API
leaves the widget's local acknowledgement independent of native sync. There is no
automatic retry or replay from saved digests. Revisit the conversation to check
again. Other Codex processes can show a stale badge until their next refresh.
Turning the option off stops new requests. An update already sent may finish.

## Install locally

Use Node.js 24 or later to run the tests and package the plugin. Obsidian supplies
the runtime for the installed plugin. Run these commands at the repository root.

```powershell
node --test integrations/obsidian/tests/*.test.js
node integrations/obsidian/build.js
node --check artifacts/obsidian/stellatide-bridge/main.js
```

1. Install the StellaTide build that includes the bridge reader.
2. Copy the generated `artifacts/obsidian/stellatide-bridge` folder to
   `<vault>/.obsidian/plugins/` alongside the existing `realclaudian` folder.
3. Refresh the community plugin list in Obsidian and enable **StellaTide Bridge**.
   Keep Claudian's setting for other plugins to act on your behalf off unless
   another integration needs it. The bridge needs no new Codex hook.
4. For a manual check, let a Codex main chat finish in the background, then view
   it in Claudian. Check the corresponding StellaTide reminder and the local
   Codex badge after refresh. Repeat with sync off and a different reply. Only
   the StellaTide reminder should clear. Check that other chats remain unread.

Disable **StellaTide Bridge** in Obsidian to disconnect. This leaves Claudian,
the Codex hooks and the standalone widget available.

## Local data and timing

Each vault atomically replaces one bounded JSON file under
`%LOCALAPPDATA%\StellaTide\bridge-v1`. The filename uses a hash of the vault
identifier. The file contains a schema version, a timestamp, up to 256 recent
SHA-256 digests of thread ID, turn ID and outcome, and at most 64 transient wait
entries. Each wait carries only the native IDs, flags and an optional time when
the last approval closed. Different vaults can report the same turn.

The adapter observes local interaction events and samples changes every 300 ms.
It refreshes active wait entries every two seconds. StellaTide polls the local
directory twice a second and ignores waits after eight seconds without a refresh.
Closing the plugin clears waits. A crash can leave expired entries on disk until
the next launch. Read digests survive a restart to handle early and offline
delivery. They are capped by count and cannot clear a later turn.

Title lookups use a separate local Windows named pipe per vault. On hover,
StellaTide sends a fresh nonce and SHA-256 digests for the requested Claudian
threads. The bridge checks open chats and loaded conversation metadata and
returns only matching titles, up to 128 characters each. The popup drops these
titles on close. Neither side saves the lookup or changes the conversation name.
The read sync toggle controls only the native read update.

The bridge does not store chat text, prompt options, commands, tool results or
credentials. It has no network client. Obsidian stores only the sync preference
in the plugin's `data.json`. Activity snapshots stay outside the vault. To discard
the local bridge data for all vaults, disable the plugin in each vault and remove
only the `bridge-v1` folder. Removing snapshots does not undo Codex read updates.
