# StellaTide · Mac menu bar

[简体中文](README.zh-CN.md) · English

StellaTide runs on Apple silicon Macs with macOS 15 or later and includes .NET. Pin a Codex or Google Antigravity quota to the menu bar. Enable either source on its own or both together. If you're upgrading from a Mac preview, check the [upgrade steps for your version](#software-update).

## First launch

1. Download **`StellaTide-Mac-2.1.2-arm64.zip`** from the [Mac 2.1.2 stable release](https://github.com/XingHaiHuShen/StellaTide/releases/tag/mac-v2.1.2). GitHub's **Latest** link is for Windows. In Terminal, type `shasum -a 256`, add a space, drag in the ZIP and press Return. Compare the first field with the SHA-256 next to the asset on GitHub.
2. Extract the ZIP. In Finder, move **StellaTide.app** from the **`StellaTide-Mac/`** folder to a permanent folder you can write to, such as `~/Applications`. Keep its original name and open it from there to allow updates in place. Look for the menu bar icon. The app has no main window or Dock icon.
3. [Choose your data sources](#data-sources) and click **Done**. Click the menu bar icon to check your remaining quota and reset times. For a weekly limit, **Margin −1%** means you have one percentage point less quota left than you would at an even pace. Larger differences also appear as stripes on the bar.
4. Click the gear and open **Settings → General** to choose what appears in the menu bar, then **Back → Done**. Scroll inside the panel if space is limited. If the camera housing hides the item, double-click the installed app again to choose **Icon only** or quit. The power button at the bottom of the home panel quits StellaTide.

**If macOS blocks launch**, keep Gatekeeper enabled. The app has a local ad hoc signature covering the entire bundle. It has no Developer ID signature or Apple notarization. If the only issue is an unidentified developer, verify the source and checksum, understand the risk and consult [Apple’s instructions for a single app](https://support.apple.com/en-us/102445). Stop if the checksum differs or macOS reports damage or malware. To report a blocked launch, include `OPEN_BLOCKED`, the app version, macOS version and alert text.

## Data sources

To check quota, install and sign in to the CLI for each source.

- **Codex** uses the [Codex CLI](https://developers.openai.com/codex/cli/). Run `codex login` if needed. The panel shows quota, available resets and 28 days of token activity. A weekly limit alone is valid. The plan label appears only when recognized in the reply. StellaTide displays the older `team` plan name as **Business**. Turn on [session monitoring](#session-activity) to see the status of individual conversations.
- **Antigravity** uses Google's original [agy 1.6.4 for Apple silicon](#connect-google-antigravity) for read-only quota checks. It works without Codex. Token Activity and optional [Usage analysis](#usage-analysis) read local desktop app logs.

On a fresh installation, select **Codex**, **Antigravity** or both under **Choose data sources**. StellaTide connects only after you click **Done**. **Set up later** saves both sources as off. StellaTide looks for `agy` only when you enable Antigravity.

**Upgrading from a Codex-only version?** StellaTide keeps only Codex enabled if you update through the app or it recognizes your old settings. If you replace the app manually and StellaTide finds no previous settings, you may need to choose your sources again.

Change your choices in **Settings → Plugins → Data sources**. Disabling the pinned source switches the menu bar to the other enabled source. With both off, Settings and updates remain available.

**Session dots and resets belong to Codex.** Disabling Codex revokes automatic reset permission for every account. StellaTide keeps unread reminders and records of requests already sent to prevent duplicate use. If you want automatic resets again, re-enable them for each account.

Codex can still run installed hooks while the source is off. To stop these commands, [remove the hooks](#session-activity) before disabling the source.

### Connect Google Antigravity

1. Follow [Google's CLI installation guide](https://github.com/google-antigravity/antigravity-cli/blob/1.6.4/README.md#installation) and sign in through the CLI. StellaTide doesn't bundle or download `agy`. StellaTide checks the code signature and SHA-512 of the executable and accepts only Google's original **agy 1.6.4 for Apple silicon**. The installer may offer a newer version. If yours is unsupported, wait for a compatible StellaTide build.
2. Enable **Antigravity**. StellaTide checks `~/.local/bin/agy`, then local directories on `PATH`. For a custom installation, click **Choose agy…** and press ⌘⇧G to enter its folder. Select the executable directly, avoiding symbolic links. A manual choice limits checks to that file. If it moves, select it again or click **Automatic** to resume discovery.
3. Click **Recheck** after fixing a path or signing in. StellaTide uses `agy login --status` to check the existing sign-in and [`agy usage --json`](https://antigravity.google/docs/cli/commands/usage/) to request quota. Quota checks don't read credentials or conversations or change your sign-in. If the figures differ from the Antigravity app, check the account in each. API key mode and some plans may provide no quota.

### Pin a quota to the menu bar

With both sources enabled, switch tabs to check either source. The refresh button checks the tab you are viewing. The menu bar keeps showing the pinned quota. Close and reopen the panel to return to the pinned source. Hover over an available quota row or use Tab to reveal its pin. Activate the pin to change the quota, or open **Settings → General → Source**. For Antigravity, choose **Model group** and **Period** when available.

- Expand **Gemini** or **Third-party models** in **Overview** to see 5-hour and weekly balances as percentages or counts. Gemini opens by default. If Gemini has no usable readings and the third-party group does, that group opens instead. Refreshing keeps any groups you opened or closed. A reported zero stays visible, and `—` means unavailable. Without a reset time, you can still see the balance, but there is no countdown or weekly pace comparison.
- **Lowest remaining quota** compares available percentages within one group. If that group offers only a weekly limit, StellaTide can temporarily show it for a 5-hour selection. It keeps your preference and never switches groups automatically. A disabled or invalid 5-hour reading stays unavailable. If only one percentage is available, StellaTide shows it temporarily and resumes the comparison when both return.
- StellaTide checks pinned Antigravity quota about every five minutes or at an earlier reset. Otherwise, it checks on demand. A failed check clears the old reading. Repeated failures space out automatic retries.

## General settings

Open **Settings → General**. Theme, language and time format default to **System**. Changes take effect immediately and persist across launches.

- **Displayed limit.** For Codex, choose **5-hour remaining** (the default), **Weekly remaining** or **Lowest remaining quota**. Only an exact seven-day window is weekly. Other durations appear as reported. The choices depend on the limits Codex returns. You may see **Remaining percentage** before the first reading. If your preferred limit is missing, StellaTide temporarily shows an available one and remembers your preference. If Codex sends invalid data, duplicate general groups or a repeated duration within one general group, StellaTide hides conflicting numbers and keeps reliable readings. Diagnostics flag the reply as invalid. Manual and automatic resets require a fresh, valid reply.
- **Show only the menu bar icon.** Select this checkbox to hide the number while keeping your quota selection.
- **Theme.** Choose **System**, **Light** or **Dark** for the panel and StellaTide alerts. The menu bar icon follows macOS.
- **Language.** **System** uses the language macOS selects for StellaTide. Choose **简体中文** or **English** to override it in the app. Check the reset labels, weekly margin and **Token Activity → Summary** if the panel previously mixed languages.
- **Time format.** **System** uses the Mac’s regional clock settings independently of the app language. Choose **24-hour** or **12-hour** to change how local times appear.

Use **Open StellaTide at login** to add or remove the app for the current macOS user. If you see **Approval required**, choose **Open Login Items in System Settings…** and allow StellaTide, or choose **Cancel request** in StellaTide. Reopen **General** to check the status reported by macOS.

If the status is unavailable or the button fails, check **System Settings → General → Login Items & Extensions**. If the app is running from a temporary location, quit it, use Finder to put **StellaTide.app** in Applications and reopen it there before enabling this option.

## Home panel modules

Open **Settings → Plugins → MODULES** to control each home module. **Credits & Limits** requires Codex. The other modules work with both sources. By default, only **Usage analysis** is off. Choose **Back → Done** to return to the home panel. StellaTide remembers your choices. The switches leave menu bar quota, errors and [session monitoring](#session-activity) unchanged.

- **Overview** shows quota bars, the weekly margin and reset times. Quota checks continue when you hide it.
- **Credits & Limits** shows one line when Codex supplies extra information. Click the line, or the card icon on a short screen, for ChatGPT credits, personal spending limits, available resets and model limits. Each model period counts as one limit. Use the two sets of arrows to page through resets and models independently. **Back** returns to your selected day on the Codex tab.
- **Token Activity** opens with today selected. Hover over a day to preview its count. Move the pointer away to return to your selection. Click or drag and release to select a day, or use the date menu and arrows. Choose **Summary** for this source’s statistics. The home refresh button checks for new data.
- **[Usage analysis](#usage-analysis)** shows the local token breakdown, cache hit rate and estimated API costs. Turning it off clears the breakdown from memory.

### Token activity

**Token Activity** is on by default for all enabled sources. Upgrades keep your previous setting. After an upgrade, if the chart and Antigravity are both on, StellaTide also reads desktop app logs for the last 28 local calendar days.

**Token Activity** and **Usage analysis** each have one switch for all enabled sources. The chart alone skips cost estimates and keeps no extra breakdown. **Usage analysis** works with the chart off. When both are on, they share one scan per source. Turn both off to stop scanning for token usage, or disable a source to stop just its scan.

**Antigravity** counts only completed model responses in local desktop app logs. Its summary shows total tokens, peak daily tokens and active days (days with nonzero usage) over the last 28 days. There is no account lifetime total. The chart and analysis still work when **Overview** is off or the `agy` quota check fails. They exclude IDE and CLI activity, tools, checkpoints and cloud tasks missing from local logs.

<details>
<summary>Antigravity desktop app logs and counting rules</summary>

StellaTide reads only the [desktop app logs documented by Google](https://antigravity.google/docs/hooks/#common-input-fields) at `~/.gemini/antigravity/brain/<conversation UUID>/.system_generated/logs/transcript.jsonl`. It doesn't access private databases or install hooks. The internal log format can change between versions.

StellaTide counts completed model responses (`MODEL`, `PLANNER_RESPONSE`, `DONE`) by the local date of `created_at`. Input includes ordinary input, cache reads and explicitly reported writes. With no write count, input shows the known subtotal and writes show **—**. Output already includes thinking tokens.

Within one log, repeated step numbers at different times count separately and trigger **Partial data**. If entries for the same step and time conflict, StellaTide skips those entries. Across files it counts a matching step number, timestamp, model and usage once. This avoids counting inherited branch history twice but can merge rare independent records with identical values.

</details>

**Codex** uses account totals first, including an explicit zero. Missing dates use logs in `sessions` and `archived_sessions` under `CODEX_HOME` (default `~/.codex`). Zero and missing days both have empty bars. Selecting them shows **0 tokens** and **—**, respectively. **Summary** uses only account data for lifetime tokens, peak daily tokens, longest turn and usage streaks. Missing values show **—**. Turning off the chart stops account history queries.

When you resume an old session, StellaTide checks for new usage as soon as it sees the log grow, even if the file timestamp has yet to change. Counts and the incremental index stay in memory until quit. After relaunch, a large history may take several passes to load. Diagnostic reports omit token counts and log contents. StellaTide skips identifiable history copied into a fork. If account history identifies a different account, previous account totals and daily overrides are cleared, even when the new account has no totals yet. Local dates can fill the gaps.

If local Codex counts are missing, check that `CODEX_HOME` uses an absolute path without symbolic links. StellaTide skips symbolic links, hard-linked logs and files owned by another user or writable by a group or others.

### Usage analysis

Turn on **Usage analysis** under **Settings → Plugins → MODULES**. It's off by default. Each tab has its own range. Choose **Today** (the default), **7 days** or **28 days**. All include today and follow the local calendar. The breakdown appears below the chart when both are on. It uses only local logs, so it can differ from the Codex chart's account totals.

- **Cache hit rate** is the share of all input tokens read from cache over the period. Zero input gives **—**. Uncached input includes cache writes. Output includes reasoning tokens.
- **Est. API equivalent** uses verified standard rates in US dollars. Coverage counts Codex requests or Antigravity log records. With `8/10`, both amounts cover only the 8 that could be priced. StellaTide skips unknown rates and never guesses a model from an internal alias.
- **Est. net cache savings** subtracts the extra cost of writes from the discount on cache reads. Savings can be negative.

Estimates use public standard text rates as of December 28, 2026, based on the exact model ID and each request's input length.

- **Codex** uses [OpenAI rates](https://developers.openai.com/api/docs/pricing#text-tokens). For GPT-5.6 and later, StellaTide assumes the 30-minute cache write rate.
- **Antigravity** uses [Gemini rates](https://ai.google.dev/gemini-api/docs/pricing) and [Claude rates](https://www.anthropic.com/pricing). Claude estimates use the five-minute cache write rate. Records missing the Claude write count are left unpriced.

Estimates exclude storage, tool and speed surcharges. They don't reconstruct past bills or show actual subscription charges.

A dash (**—**) means a value is unavailable. **Partial data** means the scan is still running or some records lack key counts or couldn't be verified. The coverage denominator includes only requests or records counted so far. An invalid date can affect every range. A missing price alone only reduces coverage. Antigravity records with invalid or conflicting cache write counts keep their known totals and are excluded from both estimates.

### Viewing and using resets

Open **Credits & Limits** for dates in local time. The summary shows the earliest expiry only when Codex accounts for every available reset. Refresh after a known expiry. During a connection problem, reset details disappear. Other figures may show the last successful reading for an identified account. Viewing, paging and refreshing only read data.

- **Manual use.** Click **Use…** next to the reset you want and review its expiry and your remaining quota. If Codex supplies only a count, click **Use next reset…**. Codex chooses the reset and may pick one that expires later. The dialog defaults to **Cancel**. After confirmation, StellaTide checks the account, card and limits again. You need a valid general limit. A weekly limit alone is enough. If you switch accounts, even briefly, refresh and confirm again. Redemption is irreversible. If the button is missing, refresh or check in Codex.
- **Automatic use.** Turn on **Auto-use expiring resets** per account in **Settings → Plugins → USAGE**. It starts off. **Enable it on only one device per account.** Devices cannot check each other's settings. While running, StellaTide tries a specific reset only in its last 60 seconds and only if you have used general quota. Count-only and non-expiring resets are for manual use. Hiding the home module keeps the permission active. Turn it off under **USAGE**. The switch survives a normal quit or update. After an unexpected exit, enable it again for affected accounts.
- **Unconfirmed result.** Refresh or check in Codex. A manual retry needs confirmation. An automatic request may retry twice before expiry, waiting 5 and then 20 seconds after a failure. Restarting keeps the remaining retry limit and delay. Retries keep the original request ID and selection. A manual retry stops further background retries. StellaTide blocks conflicting requests while the outcome is unknown. If records are unavailable, keep them intact, check file access, refresh usage and check the switch for this account.

## Session activity

Session monitoring requires [Codex](#data-sources) and is off by default. Skip this section if you only want quota and token statistics. Open **Settings → Session monitoring**, or choose **Manage monitoring** from the session list. **Back** returns to the page you came from.

1. Put the app in its permanent location. Choose **Set up…** beside **Session monitoring**, then **Review installation…**. Check that the five proposed commands in `hooks.json` point to your copy of StellaTide.app before choosing **Install and enable**.
2. In the same Codex CLI, enter `/hooks`. Review and trust StellaTide's `UserPromptSubmit`, `Stop`, `Interrupt`, `SessionEnd` and `PermissionRequest` entries. The first four use `--activity-hook`. The last uses `--activity-permission` and leaves decisions to you.
3. Choose **Check again** under **Session monitoring** or wait for the automatic check. **Monitoring** appears once all five hooks are enabled and trusted. If you already installed and trusted the hooks, choose **Turn on monitoring**.

During activity the menu bar icon turns into the same pattern of dots as the Windows taskbar. Your quota display stays in place. Each session gets one dot. Above 25, the item shows the total. The StellaTide icon returns when idle. There are no system banners.

| Menu bar | Meaning |
| --- | --- |
| Pulsing dot in the menu bar text color | Running. The list uses a blue dot. Reduce Motion keeps the dots still. |
| Purple or cyan | Waiting for approval or an answer, respectively. Respond in Codex. |
| Amber | Unconfirmed. StellaTide is checking the turn. |
| Green or red | Completed or failed, respectively. Open the conversation to review the outcome. |

Open StellaTide from the menu bar. Click the dots at the top left to see Codex sessions, even while viewing Antigravity. Choose **Back** to return to the same tab. The list adjusts to the available height, with up to six sessions per page. The app looks up existing names for the visible page only. Unnamed sessions have local numbers. Opening the list leaves reminders intact. A read receipt from Codex or a new turn in the same session clears the result. An interruption leaves no result reminder. A late stop needs a verified end time to replace an earlier result. If the reminder file is busy, StellaTide retries on normal checks and on clean exit. A persistent lock may prevent it from saving new reminders.

- **Trust check delayed.** If a change was saved but the check timed out, check the five commands in Codex `/hooks` and select **Check again**. Monitoring waits for trust. After an installation, **Review removal…** remains available. A successful removal keeps monitoring off.
- **`MAC_ACTIVITY_PATH`.** The local listener path under your home folder exceeds 103 UTF-8 bytes. After shortening the path, select **Check again**. Changing only `CODEX_HOME` does not shorten this path.
- **Stop monitoring.** Open **On · Manage** or **View status** and choose **Turn off and keep hooks**. To remove the commands, choose **Review removal…** and confirm after checking the preview. If you move the app, review the hook update and check trust again.
- **No dots.** Check the monitoring status first. Make sure Finder and Terminal use the same CLI and the same absolute `CODEX_HOME` path without symbolic links. Check folder access, configuration and whether a second copy is listening. Session monitoring follows the executable used for quota checks. A change to the selected or automatically detected CLI triggers a fresh check of hook trust. Include the status, error code and versions in feedback. Keep previews, session names, paths and raw logs private.

## Software update

Check your version under **Settings → Software update**. Each download and installation requires your confirmation.

- **0.2.0 through 0.6.1** can find Mac previews only. Under **Settings → Software update**, install the [0.6.2 transition prerelease](https://github.com/XingHaiHuShen/StellaTide/releases/tag/mac-v0.6.2) first. After restarting, follow the next step.
- **0.6.2** can find the stable release. Open **Settings → Software update → Check now** again, then download and install the latest stable release. Confirm this update separately.
- **0.1.x** requires a manual upgrade. Follow the [first-launch steps](#first-launch) to download and verify the stable ZIP. Quit StellaTide and use Finder to replace **StellaTide.app** in its original folder under the same name.
- **2.0.0 and later** check for stable Mac updates directly.

By default, StellaTide checks GitHub anonymously at launch. Open the gear and find **Software update** to turn off **Check at launch** or use **Check now**. A failed update check leaves quota monitoring available.

1. When a dot appears on the gear, open Settings to read the changes in your language. Scroll for longer notes.
2. Click **Download ZIP**. You can cancel while downloading. StellaTide checks the version, source, size and SHA-256 and saves a new ZIP in Downloads. Existing files are preserved. You can keep using the current version.
3. StellaTide checks the running app’s location after downloading and again before restarting. If you see **Verify & Reveal**, [replace the app in Finder](#if-an-update-fails). Otherwise, click **Restart & Update** when ready and watch for a macOS prompt. Only StellaTide restarts. If you quit before installing, check and download again to resume the in-app update.
4. The old app waits up to 90 seconds for the new app to open and confirm its identity. It quits after the new app takes over. Opening another copy during normal use leaves the existing menu in place. To confirm installation, check for one StellaTide item in the menu bar and the new version number under **Settings → Software update**.

### Update channel

Starting with 0.3.1, the menu under **Software update** offers **GitHub (anonymous)** and **GitHub (personal)**. Anonymous checks share a quota by public IP address. If a shared network often hits that limit, use your GitHub account's API quota. Tokens for the same account share that quota. Changing channels only affects release checks. ZIP downloads use the same connection as before.

1. [Create a fine-grained personal access token on GitHub](https://github.com/settings/personal-access-tokens/new?name=StellaTide). Set an expiration date. Under **Repository access**, select **Public repositories** only and keep the default read-only permissions.
2. Choose **GitHub (personal)**, paste the token into StellaTide's secure field and click **Verify and save**. After verification, StellaTide saves the token in your local macOS keychain for future launches. The remaining API quota appears below the menu when GitHub provides it.
3. Switching to anonymous keeps the token. Choose **Replace token…** to change it. If verification or saving fails, the previous token stays in place. Confirm **Remove token…** to delete the local copy and switch to anonymous checks. To revoke a token, delete it in [GitHub's token settings](https://github.com/settings/personal-access-tokens).

After an upgrade, macOS may require fresh permission. Startup checks never prompt for keychain access. If the saved token is unreadable, invalid or cannot be verified, StellaTide explains why and tries once anonymously for that check. Use **Check now** to authorize access or replace the token. Rate limits, access denials and network errors require a later retry.

### If an update fails

- **An update is available but the download stalls.** GitHub uses different hosts for release checks and ZIP downloads. Starting with 0.2.2, the progress label distinguishes connecting, receiving less than 1% and reconnecting. After a transient interruption or 45 seconds without data, StellaTide retries once within the same download. It requests the remaining bytes and starts over if the server sends the entire file. Cancelling or quitting removes the partial file.
- **ZIP download failed.** Choose **Retry download** or **Use browser** to get the same ZIP from GitHub. For a browser download, check the SHA-256, quit StellaTide and follow the first-launch steps to replace the app manually. Versions 0.2.0 and 0.2.1 lack resume and the browser button. For the transition update, choose the arm64 ZIP on the [Mac 0.6.2 page](https://github.com/XingHaiHuShen/StellaTide/releases/tag/mac-v0.6.2). If the browser also fails, try another network.
- **Reporting a download problem.** Share the current and target versions, last progress shown and message under Software update. Keep temporary redirect links private. The exported diagnostic covers Codex connectivity only.
- **Verify & Reveal.** The current location may be read-only or unsupported. macOS can also run an app from a temporary `AppTranslocation` path even when the installed copy is in Applications. This button verifies the ZIP and reveals it in Finder without trying an in-place update.
- **Previous app restored.** The message distinguishes a failed launch request, launch timeout, missed connection between the two versions and an app location or identity mismatch. Choose **Show in Finder** to verify the ZIP again and locate it. If reporting the problem, include the exact message and both versions. Keep personal paths private.
- **Manual replacement.** When prompted to update manually, choose **Verify & Reveal** or **Show in Finder**. StellaTide checks the ZIP, app signature and download quarantine before revealing the file. Once it appears, quit StellaTide, extract the ZIP and use Finder to replace **StellaTide.app** in its original folder under the same name. Open the replacement from that folder. Check the menu bar and version as above. Keep Gatekeeper enabled and follow the [first-launch guidance](#first-launch) if macOS blocks launch.
- **Verification failed.** Stop using that package. Check for updates and download again.
- **Unconfirmed recovery, power loss or forced quit during installation.** Keep both copies. If recovery is unconfirmed, **Show in Finder** points to the recovery folder. To find it manually, press ⌘⇧. in the original app's folder and look for a hidden `.stellatide-update-…` folder. Use Get Info on both apps to identify the previous version. Only if you can identify it, quit StellaTide, move the current copy aside and move the previous app back into place. If unsure, keep both and report the message.

## Troubleshooting

- **Codex refresh.** Click the refresh icon on the Codex tab. StellaTide also checks Codex about every two minutes, at quota resets and when the Mac wakes. The panel remains accessible during an offline refresh. A temporary outage keeps the last reading with an exclamation mark and the last successful time. Refresh again after reconnecting.
- **Codex CLI discovery.** If `codex --version` works in Terminal but the app cannot find Codex, open the gear and select **Choose Codex…**. Only choose a trusted executable. Use ⌘⇧G to enter its folder. For npm installations also check `node --version`. If the version is missing, choose the same executable again to retry the version check. Select **Use automatic path** or relaunch to revert.
- **Antigravity quota.** Check the [CLI version, path and sign-in](#connect-google-antigravity) under **Settings → Plugins → Data sources** and click **Recheck**.
- **Feedback.** Describe the step, expected result and observed behavior. For a Codex connection problem, open the gear and choose **Export report…**. Review the preview and pick a folder. Finder reveals the new `StellaTide-MacCheck-*.json`. Share just the file or the result code in settings. If the panel never opens, report `MAC_START_FAILED` if shown, or the displayed error code and your major macOS version. Keep full Terminal output and screenshots containing personal paths private.

## Local data

Each enabled CLI handles its own sign-in and quota requests. Token Activity and [Usage analysis](#usage-analysis) read local Codex or Antigravity desktop app logs, which may span accounts. StellaTide remembers the switches and keeps these statistics in memory. StellaTide saves setup status, enabled and pinned sources, each source's selected window, the Antigravity group and any manually selected `agy` path in macOS preferences. Readings, the latest diagnostic and a manually selected **Codex** path stay in memory until quit.

StellaTide saves your menu bar display preference, theme, language, time format, startup update setting and channel selection. macOS manages the login item. The optional GitHub token is sent only to GitHub's releases list for the StellaTide repository. Downloads and redirects carry no token. Update requests carry no account or quota data from either source. Exported reports contain versions, architecture, CLI location category, environment flags, query stage, result, timings, quota window types and whether a reset time was present. They omit tokens, paths, accounts, exact quota, reset timestamps and raw errors. StellaTide never uploads reports.

StellaTide also remembers module switches and the monitoring switch. Once enabled and trusted, it checks local task events and read status. It keeps existing titles in memory for the visible page and drops them when you leave the list. To restore unread results it stores session and turn IDs, status and time under `~/.stellatide/`, separately for each Codex configuration directory. Approval requests, conversations and titles stay out of reminders and diagnostic reports.

The private folder `~/Library/Application Support/StellaTide/Resets` holds account fingerprints, automatic permissions and records to prevent duplicate use (credit and request IDs, deadlines and retry progress). Another running copy or a folder permission issue can restrict redemption. Reset records, balances, dates and model names stay out of the menu bar and diagnostic reports.

StellaTide Bridge for Obsidian is available on Windows only. To uninstall, turn off **Open StellaTide at login** or cancel a pending request, disable automatic resets, check any outstanding requests and remove saved GitHub tokens and StellaTide's hooks. If you already disabled the Codex source, re-enable it to access [Session activity](#session-activity) and choose **Review removal…**. Then quit and remove the app. Downloaded ZIPs, preferences, reset records, reminders and the bundled runtime’s extraction cache may remain.
