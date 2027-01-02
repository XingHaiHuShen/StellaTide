# StellaTide user guide

[简体中文](USAGE.zh-CN.md) · English | [Home](../README.md) · [Session dots](ACTIVITY_DOTS.md) · [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge)

[First launch](#first-launch) · [Data sources](#data-sources) · [Limits and resets](#limits-and-resets) · [Token activity](#token-activity) · [Usage analysis](#usage-analysis) · [Customize the panel](#customize-the-panel) · [Software update](#software-update) · [Troubleshooting](#troubleshooting) · [Build a portable ZIP](#build-a-portable-zip) · [Uninstall](#uninstall)

## First launch

This guide covers Windows 10 version 1809 or later. For Apple silicon, see the [Mac guide](../src/StellaTide.Mac/README.md). You can use Codex, Google Antigravity or both. To check quota, install and sign in to the CLI for each source.

- **Codex** tracks subscription usage. OpenAI API billing and API key usage are outside its scope. Install the [Codex CLI](https://developers.openai.com/codex/cli/) and run `codex --version` in PowerShell to check that it works. If you haven't signed in yet, run `codex login` and choose the account you want to monitor.
- **Antigravity** supports read-only quota checks through Google's original [agy 1.6.4 for Windows x64](#connect-google-antigravity). It works without Codex. Token Activity and optional [Usage analysis](#usage-analysis) read local desktop app logs.

1. At the top of the [GitHub release notes](https://github.com/XingHaiHuShen/StellaTide/releases/latest), use the **Windows x64** link to download `StellaTide-win-x64.zip`. Extract it to a permanent folder and double-click `StellaTide.exe`. On Windows on Arm, you can [build a portable ZIP](#build-a-portable-zip) for your device.
2. On first launch, [choose your data sources](#data-sources) and click **Done**. With both enabled, switch tabs to check each source. Hover over a quota row and click its pin to [keep it on the taskbar](#pin-a-quota-to-the-taskbar).
3. Click **−** in the upper-right corner to move StellaTide to the taskbar. Click the taskbar label next to the notification area to reopen the panel.

On the Codex tab, click the upper-right arrow to switch from **Compact** to **Detailed** and see **Token Activity**. To see [session states](ACTIVITY_DOTS.md#session-states) for individual conversations, [set up the Codex hooks](ACTIVITY_DOTS.md#first-time-setup). If you use Claudian in Obsidian, you can also install [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge).

### Common actions

| Action | Steps |
| --- | --- |
| Show or hide the panel | Left-click StellaTide's taskbar label. StellaTide keeps running when the panel is hidden. |
| Keep the panel on your desktop | Right-click the **StellaTide tray icon** in the notification area and choose **Display mode → Desktop widget**. Drag an empty area at the top of the panel to move it. |
| Switch between Compact and Detailed in Codex | Click the arrow in the upper-right corner of the main panel. |
| Refresh usage | The panel's refresh button checks the source you're viewing. **Refresh** in the taskbar or tray menu checks the pinned source. |
| Open or leave Settings | Click the gear at the upper right. To go back, click the upper-left arrow or press `Esc`. If a menu is open, the first press closes it. |
| Find the version and project details | Open **Settings → Run → About**. |
| Restart StellaTide | Right-click the taskbar label and choose **Restart** to reopen the current version. To install a downloaded update, choose **Restart and update** in Settings instead. |
| Exit StellaTide | Right-click the taskbar label or tray icon and choose **Exit**. |

### Switching from Codex Usage Widget

On the first normal launch, StellaTide imports up to eight display preferences from `%LOCALAPPDATA%\CodexUsageWidget`. It fills in only missing settings. The two apps then save preferences separately. StellaTide leaves the original files, startup entry and hooks in place.

To switch to StellaTide, turn off **Start with Windows** in the old widget and exit it. In StellaTide, open **Settings → General → Startup** and turn on **Start with Windows**. The labels can overlap if both apps use taskbar mode. To monitor sessions, trust StellaTide's hooks separately in Codex.

## Data sources

On a fresh installation, select **Codex**, **Antigravity** or both under **Choose data sources**. StellaTide connects only after you click **Done**. **Set up later** saves both sources as off. StellaTide looks for Google's `agy` tool only when you enable Antigravity.

**Upgrading from a Codex-only version?** StellaTide keeps only Codex enabled if you update through the app or it recognizes your old settings. If you replace the app manually and StellaTide finds no previous settings, you may need to choose your sources again.

Change your choices under **Settings → Plugins → Data sources**. Disabling the pinned source moves the taskbar to the other enabled source. With both off, you can still open Settings and check for updates.

**Session dots and resets belong to Codex.** Disabling Codex revokes automatic reset permission for every account. StellaTide keeps unread reminders and records of requests already sent to prevent duplicate use. If you want automatic resets again, re-enable them for each account.

Codex can still run installed hooks while the source is off. To stop these commands, [remove the hooks](ACTIVITY_DOTS.md#remove-the-hooks) before disabling the source.

### Connect Google Antigravity

1. Follow [Google's CLI installation guide](https://github.com/google-antigravity/antigravity-cli/blob/1.6.4/README.md#installation) and sign in through the CLI. StellaTide doesn't bundle or download `agy`. StellaTide checks the executable's SHA-512 and accepts only Google's original **agy 1.6.4 for Windows x64**. The installer may offer a newer version. If yours is unsupported, wait for a compatible StellaTide build.
2. Enable **Antigravity**. StellaTide checks `%LOCALAPPDATA%\agy\bin\agy.exe`, then local directories on `PATH`. For a custom installation, click **Choose agy…** and select the executable directly. Avoid paths through symbolic links or junctions. A manual choice limits checks to that file. If it moves, select it again or click **Use default** to resume automatic discovery.
3. Click **Check again** after fixing a path or signing in. StellaTide uses `agy login --status` to check the existing sign-in and [`agy usage --json`](https://antigravity.google/docs/cli/commands/usage/) to request quota. Quota checks don't read credentials or conversations or change your sign-in. If the figures differ from the Antigravity app, check the account in each. API key mode and some plans may provide no quota.

### Pin a quota to the taskbar

With both sources enabled, switch tabs on the main panel to look at either one. The taskbar and tray keep showing your pinned quota. Hide and reopen the panel to return to the pinned source. Hover over an available quota row or use Tab to reveal its pin. For Codex, the pin appears just before the remaining percentage. Activate the pin to change the quota, or open **Settings → General → Display → Pinned source**. For Codex, use **Displayed limit**. For Antigravity, choose the **Model group** and **Quota window** when available. Compact and Detailed layouts apply to Codex. Antigravity shows expandable groups in Overview.

- Expand **Gemini** or **Shared quota for third-party models** in **Overview** to see 5-hour and weekly readings. Gemini opens by default. If Gemini has no usable readings and the third-party group does, that group opens instead. Refreshing keeps any groups you opened or closed. Antigravity bars show the percentage remaining. Some limits show a count. A reported zero stays visible, and `—` means unavailable. Without a reset time, you can still see the balance, but there is no countdown or weekly pace comparison.
- **Lowest remaining %** compares available percentages within one group. If that group offers only a weekly limit, StellaTide can temporarily show it for a 5-hour selection. It keeps your preference and never switches groups automatically. A disabled or invalid 5-hour reading stays unavailable. If only one percentage is available, StellaTide shows it temporarily and resumes the comparison when both return.
- StellaTide checks pinned Antigravity quota about every five minutes or at an earlier reset. Otherwise, it checks on demand. A failed check clears the old reading. Repeated failures space out automatic retries.

## Limits and resets

<p align="center">
  <img src="images/stella-compact-demo-en.png" width="390" alt="Plus example with 72% of the 5-hour limit and 55% of the weekly limit remaining, and a weekly margin of +15%">
</p>

**On the Codex panel, the large percentage shows how much of the selected limit remains. The end of the colored bar shows how much you've used.** In this example, you've used 28% of the selected 5-hour limit, so the panel and taskbar both show 72%.

### Choose a limit

With Codex pinned, go to **Settings → General → Display → Displayed limit**. Your selection applies to the large number in Compact, the Overview percentage in Detailed, the taskbar label and the tray icon.

| Option | What you see in the example |
| --- | --- |
| 5h limit | 72%. This is the default. |
| Weekly limit | 55%. |
| Most constrained | 55%. StellaTide picks the general limit with the lowest percentage remaining. If two limits tie, it picks the one that resets sooner. |

**Codex reports your plan and available limits separately.** StellaTide displays the older `team` plan name as **Business**. The screenshot uses sample Plus data. If Codex returns only a weekly limit for your Pro account, the panel shows `Codex · Pro · Synced` and lists only the weekly limit. The drop-down list in Settings shows **5-hour limit (unavailable)** in gray. The closed picker keeps your original selection while the panel uses an available limit. Select the temporary limit to keep it. Otherwise StellaTide returns to your selection when it becomes available again, even after a restart.

Only an exact seven-day window is weekly. Other durations appear as reported, such as a 1-day or 30-day limit. If neither the 5-hour nor the weekly window is available, the footer shows which limit is temporarily in use.

The dot on the tray icon shows how much of the selected limit remains. It's green above 25%, turns amber at 25% and turns red at 10%. The [dots beside the taskbar label](ACTIVITY_DOTS.md#taskbar) show session states.

On a narrow vertical Windows 10 taskbar, the dots sit above the remaining quota. Hover over the label or dots to see the source and full reading. Wider taskbars keep the single row. On a short horizontal taskbar, StellaTide trims the space above and below the label. The label hides if its contents won't fit or would cross the screen edge, then returns when there is room.

### Read the weekly margin

StellaTide uses the next reset time to calculate how much of the seven-day cycle has passed. That percentage is the reference for an even pace. Hover over the weekly bar to see **Actual used** and **Reference used**.

In the example, 60% of the cycle has passed. At an even pace, you'd have 40% left. You've used 45%, leaving 55%. The difference is **55% − 40% = +15%**, so the lower-right label reads `Margin +15%`. Diagonal stripes mark the gap.

When you use less than the reference, the margin is positive and the stripes extend beyond the colored bar. When you use more, the margin is negative and the stripes cover the end of the bar. StellaTide hides the margin if the reset time is missing or the cycle has ended and a new reading is pending.

### When limits refresh

StellaTide checks Codex limits every two minutes. It also checks when Codex reports a change or a general limit reaches its reset time. Changes reported during a check trigger one follow-up. Signing out or switching accounts cancels the previous account's scheduled checks.

With less than a day to go, the Compact panel and the Overview section in Detailed show a countdown and the local reset time, such as `Resets in 47m · 19:18`. The countdown switches to `Resets in under 1m` for the last minute.

If you see `Reset time reached · Awaiting update`, Codex hasn't returned the new cycle yet. StellaTide checks again about 5 and 20 seconds after the reset if needed, then uses the new cycle's reset time for future checks.

### Use a rate-limit reset

If Codex offers resets, switch to **Detailed** and expand **Rate-limit resets** under **Credits & Limits** to see when they expire. Click **Use reset** or **Use next reset**, review the dialog and confirm. Codex applies the reset to an eligible limit. **You can't undo a reset once you use it.**

After confirmation, StellaTide rechecks your account, card and limits. You need a valid general limit. A weekly limit alone is enough. If you switch accounts, even briefly, refresh and confirm again. When Codex reports only a count for resets, **Use next reset** lets it choose the card. Windows also offers this option for the unlisted balance when every listed card checks out. A count can remain visible even when there is no safe action.

**Refresh** only checks usage. If the outcome of an earlier reset is still unknown, keep the pending record on your computer. If StellaTide flags a pending reset from Codex Usage Widget, check the outcome in that app first.

### Auto-use expiring resets

**Settings → Plugins → Usage → Auto-use expiring resets** is off by default. **Enable it on only one device per account.** StellaTide can't check other devices' settings. You can't undo a reset.

The switch survives a normal exit or update. After a crash, forced stop or failed save, turn it on again for each affected account.

In the last 60 seconds before a credit expires, StellaTide checks your limits again. It asks Codex to use that specific credit only if the account still matches, the credit is valid and at least one general limit shows usage above zero. When these windows overlap, StellaTide prioritizes the earliest expiry. A successful manual or automatic reset suppresses automatic use in overlapping windows, even after a restart. If a request fails or times out, StellaTide can retry twice before expiry, after 5 and 20 seconds. Restarts preserve the original credit, request key and retry limit.

Count-only and explicitly non-expiring resets are for [manual use](#use-a-rate-limit-reset). If a card is missing required details or has conflicting records, refresh or check in Codex. StellaTide skips cards that expire while your computer is asleep or the app is closed.

Turning the switch off stops automatic requests that haven't been sent. If StellaTide can't read reset records at startup, it waits for a successful check before scheduling a reset. If Settings says **Automatic resets are paused**, release any lock on reset and consent files, check read and write access, choose **Refresh** and check the switch for this account. Keep the records intact.

## Token activity

**Token Activity** is on by default for all enabled sources. Upgrades keep your previous setting. After an upgrade, if the chart and Antigravity are both on, StellaTide also reads desktop app logs for the last 28 local calendar days.

**Antigravity** counts only completed model responses in local desktop app logs. Its summary shows total tokens, peak daily tokens and active days (days with nonzero usage) over the last 28 days. There is no account lifetime total. The chart and analysis still work when **Overview** is off or the `agy` quota check fails. They exclude IDE and CLI activity, tools, checkpoints and cloud tasks missing from local logs.

<details>
<summary>Antigravity desktop app logs and counting rules</summary>

StellaTide reads only the [desktop app logs documented by Google](https://antigravity.google/docs/hooks/#common-input-fields) at `~/.gemini/antigravity/brain/<conversation UUID>/.system_generated/logs/transcript.jsonl`. It doesn't access private databases or install hooks. The internal log format can change between versions.

StellaTide counts completed model responses (`MODEL`, `PLANNER_RESPONSE`, `DONE`) by the local date of `created_at`. Input includes ordinary input, cache reads and explicitly reported writes. With no write count, input shows the known subtotal and writes show **—**. Output already includes thinking tokens.

Within one log, repeated step numbers at different times count separately and trigger **Partial data**. If entries for the same step and time conflict, StellaTide skips those entries. Across files it counts a matching step number, timestamp, model and usage once. This avoids counting inherited branch history twice but can merge rare independent records with identical values.

</details>

### Codex

<p align="center">
  <img src="images/stella-detail-demo-en.png" width="390" alt="Detailed layout in dark mode showing Overview, Credits and Limits, 28 days of token activity and account totals">
</p>

The Codex chart covers the last 28 local calendar days, with today on the right. Hover over a bar to see the date, token count, source and percentage of the highest daily count in the chart. Use that percentage to compare days. For your remaining subscription limits, see **Overview**.

| Tooltip | How StellaTide counts that day |
| --- | --- |
| Account statistics | Uses the daily total from Codex. An explicit zero appears as a short solid bar. |
| Local statistics | If the account has no entry for the day, StellaTide uses counts from local and archived Codex sessions. |
| No data | Neither source has a record for the day. The chart shows a short hollow bar. |

For example, if account history ends yesterday, today's bar initially shows the local count. The next time Codex returns a total for today, it replaces the local count. **Each day uses a single source. StellaTide never adds the two totals together.**

- **Account statistics** refresh when the plugin starts, the local date changes, you refresh manually or StellaTide confirms an account switch. A temporary network outage keeps the last reading. If Codex requires sign-in again, the account changes or the quota and history responses identify different accounts, StellaTide clears the old statistics and shows available local data.
- **Local statistics** update about every five seconds. When you resume an old session, StellaTide checks for new usage as soon as it sees the log grow, even if the file timestamp has yet to change. Once the account reports a total for today, choose **Refresh** to request a newer account total.
- **The summary below the chart** comes from your account. It includes lifetime tokens, peak daily tokens, longest turn, current streak and longest streak. Lifetime tokens can cover more than the 28 days shown in the chart.

StellaTide skips identifiable history copied into a Codex fork. It rebuilds older chart caches on first use. If the file system cannot provide a reliable revision, the reader checks the affected logs in batches at each start. This can take several refreshes. Turning on analysis keeps a verified chart visible while the reader catches up with an unchanged or growing log.

## Usage analysis

Turn on **Usage analysis** under **Settings → Plugins → Modules**. It's off by default. On the Codex tab, switch to **Detailed**. Each tab has its own range. Choose **Today** (the default), **7 days** or **28 days**. All include today and follow the local calendar. The breakdown appears below the chart when both are on. It uses only local logs, so it can differ from the Codex chart's account totals.

- **Cache hit rate** is the share of all input tokens read from cache over the period. Zero input gives **—**. Uncached input includes cache writes. Output includes reasoning tokens.
- **Est. API equivalent** uses verified standard rates in US dollars. Coverage counts Codex requests or Antigravity log records. With `8/10`, both amounts cover only the 8 that could be priced. StellaTide skips unknown rates and never guesses a model from an internal alias.
- **Est. net cache savings** subtracts the extra cost of writes from the discount on cache reads. Savings can be negative.

Estimates use public standard text rates as of December 28, 2026, based on the exact model ID and each request's input length.

- **Codex** uses [OpenAI rates](https://developers.openai.com/api/docs/pricing#text-tokens). For GPT-5.6 and later, StellaTide assumes the 30-minute cache write rate.
- **Antigravity** uses [Gemini rates](https://ai.google.dev/gemini-api/docs/pricing) and [Claude rates](https://www.anthropic.com/pricing). Claude estimates use the five-minute cache write rate. Records missing the Claude write count are left unpriced.

Estimates exclude storage, tool and speed surcharges. They don't reconstruct past bills or show actual subscription charges.

A dash (**—**) means a value is unavailable. **Partial data** means the scan is still running or some records lack key counts or couldn't be verified. The coverage denominator includes only requests or records counted so far. An invalid date can affect every range. A missing price alone only reduces coverage. Antigravity records with invalid or conflicting cache write counts keep their known totals and are excluded from both estimates.

## Customize the panel

Click the gear to open **Settings**. Changes take effect immediately. If your first tab is **Interface** instead of **General**, look for **Displayed limit** under **Plugins → Usage** and **Start with Windows** under **Run → Startup**.

<details>
<summary>Earlier Windows layout with the Interface tab</summary>

<p align="center">
  <img src="images/stella-appearance-en.png" width="365" alt="Earlier Interface settings for theme, accent, layout, scroll bars, language and time format">
  <img src="images/stella-plugins-en.png" width="365" alt="Earlier Plugin settings for the three modules and the displayed limit">
</p>

</details>

Under **General**, choose a light, dark or system theme, one of five accent colors and the **Compact** or **Detailed** layout. You can also [choose the displayed limit](#choose-a-limit). Language and time format can follow Windows independently, or you can select English or Simplified Chinese and a 12-hour or 24-hour clock.

When you move the panel between displays, the current page stays open and adjusts to the available height. On a short screen, scroll within **Compact** to see the second limit and its reset time. You can still scroll the panel and Settings with the mouse wheel or touchpad when **Hide scroll bars** is on. Routine Codex refreshes preserve the scroll position in Detailed.

Under **General → Startup**, turn on **Start with Windows** to launch StellaTide when you sign in. Each normal launch updates the startup entry to point to the current executable. After trying a build from source, exit it and launch StellaTide once from your usual folder.

Under **Plugins → Modules**, you can switch each module on or off. **Credits & Limits** requires Codex. The other modules work with both sources.

| Module | What it shows | When turned off |
| --- | --- | --- |
| Overview | General Codex limits, Antigravity model group quotas, weekly margin and reset times | The overview disappears from both tabs. The Codex Compact panel, taskbar and tray keep updating. |
| Credits & Limits | ChatGPT credits, individual spend limit, resets and model-specific limits when Codex provides them | These details and the manual reset controls disappear. Hiding the module leaves [automatic resets](#auto-use-expiring-resets) enabled. Turn them off under **Plugins → Usage**. |
| Token Activity | A 28-day chart and summary for each source | Both charts and summaries disappear. Codex account history queries stop. The Codex chart cache stays on disk and stops updating. |
| [Usage analysis](#usage-analysis) | Local token breakdown, cache hit rate and estimated API costs | StellaTide stops calculating the breakdown and clears it from memory. |

**Token Activity** and **Usage analysis** each have one switch for all enabled sources. The chart alone skips cost estimates and keeps no extra breakdown. **Usage analysis** works with the chart off. When both are on, they share one scan per source. Turn both off to stop scanning for token usage, or disable a source to stop just its scan.

If a module change cannot be saved, it still applies across sources for this run. Release any lock on `detail-modules.txt`, then choose **Retry saving**. StellaTide tries again on normal exit. If the save still fails, the previous settings may return after restart.

Session monitoring has its own switch. Enabled modules keep running when you switch to Compact or hide the panel.

Open **Settings → Run → Integration** to [manage session monitoring, check its status and configure hooks](ACTIVITY_DOTS.md#session-monitoring). Turning monitoring off keeps installed hooks and saved unread reminders.

Under **Run**, use **Updates** to [check for new versions](#software-update) and **About** to see the installed version and project details.

## Software update

**Upgrading from v1.0.0?** Exit StellaTide, extract the new `StellaTide-win-x64.zip` into the original folder, replace the old files and launch `StellaTide.exe` again. Starting with v1.1.0, you can update from within the app.

Open **Settings → Run → Updates**, or right-click the taskbar label or tray icon and choose **Check for updates**. When an update is available or ready to install, this menu item shows its version and status.

Choose **Check again** to look for a newer version before downloading or after a failed download. The manual download link opens the verified Windows release. If StellaTide could not verify a version, it opens the release list.

When a newer version is available, expand **What’s new** to read the changes. Starting with v1.2.3, switching the app language updates this list immediately, even during a download. If the release has no list in your language, you can still download the update.

**Check for updates at startup** is on by default. StellaTide checks GitHub once in the background at each launch for the latest stable Windows release. You can turn it off and still check manually.

1. If a new version is available, click **Download update**. You can cancel the download.
2. StellaTide checks the package size and SHA-256 digest against GitHub's release details. Once verification succeeds, click **Restart and update** to install.
3. StellaTide saves the previous version in the `backup` folder inside the app directory, then installs and launches the new version in place. If the new version fails to start, StellaTide tries to restore the previous version.

If a file is in use, keep StellaTide running. Close the app using the file, then click **Restart and update**. StellaTide rechecks the saved package before installing. Choosing **Exit** or **Restart** discards the download.

Only the single-file Windows x64 portable build on a local drive supports in-place updates. If you run from source, visit [GitHub Releases](https://github.com/XingHaiHuShen/StellaTide/releases/latest) to check for new versions. StellaTide Bridge has its own [installation and update instructions](https://github.com/XingHaiHuShen/StellaTide-Bridge#install-and-update).

### Update channel

Open **Settings → Run → Updates** and choose an **Update channel** from the dropdown. Both options check the same stable Windows release on GitHub. Your Codex and Antigravity quotas stay unchanged.

- **GitHub (anonymous)** is the default. GitHub counts API requests by public IP address, so other people using the same network or proxy can use up the shared quota.
- **GitHub (personal)** uses your GitHub account's API quota. A new token draws on the same quota as other tokens for that account.

If anonymous checks often hit the rate limit, you can enable personal checks.

1. Choose **GitHub (personal)** and [create a fine-grained personal access token](https://github.com/settings/personal-access-tokens/new?name=StellaTide). Set an expiration date. Under **Repository access**, select **Public repositories** only and keep the default read-only permissions.
2. Paste the token into StellaTide and click **Verify and save** to enable personal checks. If StellaTide can't verify or save a replacement, it keeps the previous token.

Switching to anonymous keeps the saved token. Removing the token deletes the local copy and switches back to anonymous. To revoke the token, delete it in [GitHub's token settings](https://github.com/settings/personal-access-tokens).

If Windows can't decrypt the saved token, GitHub rejects it as invalid or the response doesn't confirm authenticated access, StellaTide explains why and tries one anonymous request for that check. It keeps your channel selection. If GitHub rate-limits a request, StellaTide won't retry automatically. Check again later.

## Troubleshooting

### Run diagnostics

With Codex enabled, open **Settings → Run → About → Run diagnostics**. For Antigravity, [check its CLI and sign-in](#connect-google-antigravity) in **Settings → Plugins → Data sources**.
If the widget won't open, run `.\StellaTide.exe --diagnose` in PowerShell
from the extracted folder to start diagnostics on its own.

1. Opening the window checks the installation, access to saved display
   settings, CLI source, proxy and hook configuration. **Multiple paths**
   means more than one launcher was found. They may point to the same
   installation. The local check does not start Codex. To run this
   check again without opening the widget, choose **Create desktop shortcut**.
   Keep the app in the same folder or recreate the shortcut after moving it.
2. **Check connection** starts your local CLI, checks its version, requests
   quota once and checks trust for configured hooks. Codex may go online.
   The check starts no model task and uses no reset. A weekly limit alone
   is valid. Trust does not confirm event delivery. Use a new task to
   [verify the dots](ACTIVITY_DOTS.md#troubleshooting).
3. **Preview report** shows the full JSON before you choose **Save report**.
   Save to a new file. The report includes versions, source categories,
   check results, timings and window types. It excludes paths, proxy addresses,
   account and session identifiers, prompts, credentials, exact usage and raw
   errors. Nothing is uploaded automatically.

Close the diagnostic window before **Restart and update**. The verified
download is retained for another attempt. If the executable itself is
damaged, extract a clean copy and start diagnostics from that folder.

### Sync status

The text beside **Codex** shows the sync status of your Codex limits. The dots at the top left track individual sessions independently. For Antigravity, [check the CLI and sign-in](#connect-google-antigravity).

| Status | Meaning |
| --- | --- |
| `Connecting…` | StellaTide is making its first connection. |
| `Syncing…` | StellaTide is checking usage. |
| `Synced` | The last check succeeded. The bottom of the panel shows your pinned quota. Hover over **Refresh** or the bottom label for the current tab's update time. |
| `Partial quota` | If Codex sends invalid data, duplicate general groups or a repeated duration within one general group, StellaTide hides conflicting numbers and keeps reliable readings. Diagnostics flag the reply as invalid. Manual and automatic resets require a fresh, valid reply. |
| `Update failed · last reading` | The latest check failed. The panel still shows the last successful reading. |
| `Usage unavailable` | There's no usable reading. Follow the instructions on the panel. |

### Limits are missing or haven't changed

1. Click **Refresh** on the Codex panel. Check the sync status and update time. If you see `Update failed · last reading`, check your network connection and refresh again when Codex is available.
2. In PowerShell, run `codex --version`. If StellaTide can't find the CLI, set the user environment variable `STELLATIDE_CODEX_PATH` to the full path of `codex.cmd` or `codex.exe` and restart StellaTide. To check the custom path, open a new PowerShell window and run `& $env:STELLATIDE_CODEX_PATH --version`.
3. If a quota check requires sign-in again, StellaTide clears the previous figures from the panel, taskbar and tray. Run `codex login` or, for a custom path, `& $env:STELLATIDE_CODEX_PATH login`. Return to the panel and refresh.

### Token Activity is missing

Open the Codex tab, switch to **Detailed** and check that **Token Activity** is on under **Settings → Plugins → Modules**. The module stays hidden until the account or local logs provide usable statistics. If the chart is visible but the numbers haven't changed, hover over today's bar to check the [source](#token-activity). If the session dots at the top of the panel are missing, [check the hooks](ACTIVITY_DOTS.md#troubleshooting).

The Antigravity chart needs local desktop app records. If you only use the CLI, IDE or cloud tasks, a successful quota check can still leave the chart empty.

### The panel is missing or a second launch does nothing

Only one instance of StellaTide runs at a time. Look for the StellaTide tray icon in the notification area, including the hidden icons. Right-click it and choose **Open**. To keep the panel on your desktop, choose **Display mode → Desktop widget** from the same menu.

StellaTide's taskbar label hides while a game or video is full screen on the primary display. It should return next to the notification area when you leave full screen. If the label shrinks to a dot on an older version, choose **Check for updates** from the tray menu and update to v1.3.1 or later.

## Local data and privacy

Each enabled CLI handles its own sign-in and online quota requests. Antigravity access is read-only. The Codex CLI also handles reset requests. StellaTide doesn't read sign-in credentials for either source or upload conversations, usage records or diagnostic logs.

Token Activity and [Usage analysis](#usage-analysis) read local Codex or Antigravity desktop app logs, which may span accounts. Only the Codex chart queries account history and caches local daily totals. Antigravity statistics and both sources’ analysis details stay in memory. Session monitoring independently checks task events and requests existing titles only when you hover over a dot or `+N`, or open the session list.

When [checking for updates](#software-update), StellaTide requests public release details from GitHub. To verify or use your personal token, it sends the token only to `https://api.github.com/repos/XingHaiHuShen/StellaTide/releases/latest`. Downloads start only after you click **Download update**. Downloads and redirects never carry the token. Update requests exclude accounts, quota, session data and CLI paths for both sources.

The optional [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) plugin provides main chat receipts, pending requests and live activity for temporary Codex side chats. Viewing session details requests the parent name for a side chat. Claudian handles Codex read status separately.

<details>
<summary>Files in %LOCALAPPDATA%\StellaTide</summary>

| File or folder | Purpose |
| --- | --- |
| `display-mode.txt`, `widget-density.txt`, `scroll-bars.txt` | Display mode, layout and scroll bar preferences |
| `detail-modules.txt`, `displayed-limit.txt` | Detail module switches and the previous Codex limit, used until you choose a new one |
| `data-sources.json` | Setup status, enabled and pinned sources, each source's selected window, the Antigravity group and any manually selected `agy.exe` path. |
| `theme.txt`, `accent-palette.txt`, `language.txt`, `time-format.txt` | Theme, accent color, language and time format |
| `.legacy-preferences-imported` | Marks the one-time import of legacy preferences as complete |
| `token-activity.cache` | Local Codex daily totals for up to 28 days, file metadata and validation hashes. The cache contains no usage breakdown, paths, session titles or message text. |
| `session-activity.txt` | Whether session monitoring starts with StellaTide |
| `activity-state\`, `activity-reminders.json` | IDs, events or states and timestamps used to restore session activity and pending results |
| `bridge-v1\` | Main chat receipt hashes, temporary requests and side chat activity from Bridge |
| `update-check.txt` | Whether to check for updates at startup |
| `update-token.bin` | Update channel selection and optional GitHub token. Windows DPAPI encrypts the token for the current user (`CurrentUser`). |
| `auto-reset-accounts.txt`, `auto-reset-accounts.txt.*.off` | Account fingerprints eligible for restoration. StellaTide removes an account before activating its permission and saves it again on clean exit. An `.off` marker can block a stale permission when the file is locked. |
| `pending-rate-limit-reset.json` | Account fingerprint, request key, credit ID when available, automatic attempt count and times for safe retries and overlap protection. The next read after a protection window ends clears the completed record. |
| `logs\stellatide-YYYYMMDD.log` | New diagnostics report Codex output problems by category and omit raw output and exception text. At startup, StellaTide tries to remove logs older than 14 days. |
| `app\<version>\` | A copy of the executable and license created when Windows launches StellaTide from a temporary ZIP location |

To rebuild local Codex counts from existing logs, exit StellaTide and delete only `token-activity.cache`. The plugin rebuilds the cache the next time it starts. Local counts stay in the rolling 28-day cache even after account totals arrive. Disabling Token Activity pauses cache updates. When you turn it back on, the plugin removes expired entries.

</details>

## Build and test

On Windows, install a .NET 10 SDK that meets the requirements in [global.json](../global.json). Open PowerShell at the repository root.

```powershell
dotnet restore .\StellaTide.slnx
dotnet build .\StellaTide.slnx -c Release --no-restore
dotnet test .\StellaTide.slnx -c Release --no-build
```

To preview sample limits, exit any running instance and run this command.

```powershell
dotnet run --project .\src\StellaTide\StellaTide.csproj -p:EnableUsagePreview=true -- --preview-usage
```

The built-in preview shows `Preview` with 80% of the 5-hour limit and 15% of the weekly limit remaining. It simulates resets and hook status, skips legacy preference imports and token statistics, and leaves your session monitoring preference and Codex hooks unchanged. The screenshots in this guide use separate Plus sample data to show the full interface. Standard Release builds ignore the preview flag.

## Build a portable ZIP

Run this command at the repository root.

```powershell
.\scripts\publish.ps1 -Runtime win-x64
```

The script runs the .NET tests for the app and its components, then creates `artifacts/release/StellaTide-win-x64.zip` with the .NET runtime included. For Windows on Arm, use `win-arm64`. If you use Claudian, download the optional plugin from [StellaTide Bridge releases](https://github.com/XingHaiHuShen/StellaTide-Bridge/releases/latest).

Extract the ZIP to a permanent folder and run StellaTide from there. The executable is unsigned, so Windows may show an unknown-publisher warning. If Windows launches the app from a temporary ZIP location, StellaTide copies the executable and license to `%LOCALAPPDATA%\StellaTide\app\<version>` and restarts there.

## Uninstall

1. If you use Bridge, [disable or uninstall the plugin](https://github.com/XingHaiHuShen/StellaTide-Bridge#local-data-and-removal) in each Obsidian vault first.
2. If you installed hooks, open **Settings → Run → Integration** to [preview and confirm their removal](ACTIVITY_DOTS.md#remove-the-hooks), even if monitoring is off. If the Codex source is already disabled, run `.\StellaTide.exe --uninstall-activity-hooks` in PowerShell from the app folder and review the proposed changes before confirming.
3. Under **Settings → General → Startup**, turn off **Start with Windows**. Close any diagnostic windows, choose **Exit** from the taskbar label or tray menu, then delete the folder where you extracted StellaTide.
4. To clear all preferences, cached counts, logs and installed copies, make sure no reset requests are pending before deleting `%LOCALAPPDATA%\StellaTide`. Codex Usage Widget keeps its own files and settings.
5. If you created a **StellaTide Diagnostics** desktop shortcut or saved a report, remove those separately when you no longer need them.
