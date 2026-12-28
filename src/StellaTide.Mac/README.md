# StellaTide · Mac menu bar preview

[简体中文](README.zh-CN.md) · English

For Apple silicon Macs running macOS 15 or later. The preview includes .NET and uses your signed-in local Codex CLI. The home panel shows quota and 28 days of token activity by default. Turn on [session activity](#session-activity) to see session status in the menu bar.

This guide follows the Mac preview source. Some controls may be newer than the latest downloadable build. Check your version under **Settings → Software update**.

## First launch

1. Choose a Mac preview tagged `mac-v0.` on the [releases page](https://github.com/XingHaiHuShen/StellaTide/releases) and download its `-arm64.zip` file. In Terminal, type `shasum -a 256`, add a space, drag in the ZIP and press Return. Compare the first field with the SHA-256 shown next to the asset or supplied with your test build.
2. Extract the ZIP. In Finder, move **StellaTide.app** to a permanent folder you can write to, such as your own Applications folder (`~/Applications`). Keep the original name and open it from there to allow future updates in place. Look for the menu bar icon and give the first quota check a few seconds to replace `--%`. The app has no main window or Dock icon.
3. Click the icon to check the remaining percentage and reset time. A weekly limit alone is valid. The plan label appears only when recognized in the reply. **Margin −1%** means you have one percentage point less quota left than you would at an even pace throughout the week. For small differences, the bar shows your actual balance. Larger differences also appear as stripes on the bar.
4. Click the gear to open **Settings**. Use **General → Displayed limit** to choose a quota or **Icon only**, then **Back → Done**. Scroll inside the panel if space is limited. If the camera housing hides the item, double-click the installed app again to choose **Icon only** or quit. The power button at the bottom of the home panel quits StellaTide.

**If macOS blocks launch**, report `OPEN_BLOCKED`, the preview version, macOS version and alert text. This test build has an ad hoc signature covering the whole app. It has no Developer ID signature or Apple notarization. If the only issue is an unidentified developer, verify the source and checksum, understand the risk and consult [Apple’s instructions for a single app](https://support.apple.com/en-us/102445). Stop if the checksum differs or macOS reports damage or malware. Leave system protections enabled.

## General settings

Open **Settings → General**. Theme, language and time format default to **System**. Changes to the four menus take effect immediately and persist across launches.

- **Displayed limit.** Choose **5-hour remaining** (the default), **Weekly remaining**, **Lowest remaining quota** or **Icon only**. The choices depend on the limits Codex returns. You may see **Remaining percentage** before the first reading. If your preferred limit is missing, StellaTide temporarily shows an available one and remembers your preference.
- **Theme.** Choose **System**, **Light** or **Dark** for the panel and StellaTide alerts. The menu bar icon follows macOS.
- **Language.** **System** uses the language macOS selects for StellaTide. Choose **简体中文** or **English** to override it in the app. Check the reset labels, weekly margin and **Token Activity → Summary** if the panel previously mixed languages.
- **Time format.** **System** uses the Mac’s regional clock settings independently of the app language. Choose **24-hour** or **12-hour** to change how local times appear.

Use **Open StellaTide at login** to add or remove the app for the current macOS user. If you see **Approval required**, choose **Open Login Items in System Settings…** and allow StellaTide, or choose **Cancel request** in StellaTide. Reopen **General** to check the status reported by macOS.

If the status is unavailable or the button fails, check **System Settings → General → Login Items & Extensions**. If the app is running from a temporary location, quit it, use Finder to put **StellaTide.app** in Applications and reopen it there before enabling this option.

## Home panel modules

Open **Settings → Plugins → MODULES** to control three home modules independently. All three start enabled. Choose **Back → Done** to return to the home panel. StellaTide remembers your choices. The switches leave menu bar quota, errors and [session monitoring](#session-activity) unchanged.

- **Overview** shows quota bars, the weekly margin and reset times. Quota checks continue when you hide it.
- **Credits & Limits** shows one line when Codex supplies extra information. Click the line, or the card icon on a short screen, for ChatGPT credits, personal spending limits, available resets and model limits. Each model period counts as one limit. Use the two sets of arrows to page through resets and models independently. **Back** returns to your token selection and session list.
- **Token Activity** starts on today. Hover over a day to preview its count. Move the pointer away to return to your selection. Click or drag and release to select a day, or use the date menu and arrows. Choose **Summary** for lifetime tokens, peak daily tokens, the longest turn and usage streaks. The home refresh button checks for new data. Turning off this module stops collection.

For each day, the account count takes priority, including an explicit zero. Local Codex logs fill missing dates and may include other accounts that share the same Codex folder. Zero and missing days both have empty bars. Selecting them shows **0 tokens** and **—**, respectively. Summary uses only account data and shows **—** for missing values.

While enabled, Token Activity reads usage events in `sessions` and `archived_sessions` under `CODEX_HOME` (default `~/.codex`), even without session hooks. When you resume an old session, StellaTide checks for new usage as soon as it sees the log grow, even if the file timestamp has yet to change. Counts and the incremental index stay in memory until quit. After relaunch, a large history may take several passes to load. Diagnostic reports omit token counts and log contents.

If local counts are missing, check that `CODEX_HOME` uses an absolute path without symbolic links. StellaTide skips symbolic links, hard-linked logs and files owned by another user or writable by a group or others.

### Viewing and using resets

Open **Credits & Limits** for dates in local time. The summary shows the earliest expiry only when Codex accounts for every available reset. Refresh after a known expiry. During a connection problem, reset details disappear. Other figures may show the last successful reading for an identified account. Viewing, paging and refreshing only read data.

- **Manual use.** Click **Use…** next to the reset you want and review its expiry and your remaining quota. If Codex supplies only a count, click **Use next reset…**. Codex chooses the reset and may pick one that expires later. The dialog defaults to **Cancel**. After confirmation, StellaTide checks the account and available resets again. Redemption is irreversible. If the button is missing, refresh or check in Codex.
- **Automatic use.** Turn on **Auto-use expiring resets** per account in **Settings → Plugins → USAGE**. It starts off. **Enable it on only one device per account.** Devices cannot check each other's settings. While running, StellaTide tries a specific reset only in its last 60 seconds and only if you have used general quota. Count-only and non-expiring resets are for manual use. Hiding the home module keeps the permission active. Turn it off under **USAGE**. The switch survives a normal quit or update. After an unexpected exit, enable it again for affected accounts.
- **Unconfirmed result.** Refresh or check in Codex. A manual retry needs confirmation. An automatic request may retry twice before expiry, waiting 5 and then 20 seconds after a failure. Restarting keeps the remaining retry limit and delay. Retries keep the original request ID and selection. A manual retry stops further background retries. StellaTide blocks conflicting requests while the outcome is unknown. If records are unavailable, keep them intact, check file access, refresh usage and check the switch for this account.

## Session activity

Monitoring is off by default. Skip this section if you only want quota and token activity. **Settings → Session monitoring** and **Settings → Plugins → MODULES → Session monitoring** open the same controls. **Back** returns to the page you came from.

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

Click StellaTide to see sessions. The list adjusts to the available space, with up to six sessions per page. The app looks up existing names for the visible page only. Unnamed sessions have local numbers. Opening the list leaves reminders intact. A read receipt from Codex or a new turn in the same session clears the result. An interruption leaves no result reminder. A late stop needs a verified end time to replace an earlier result. If the reminder file is busy, StellaTide retries on normal checks and on clean exit. A persistent lock may prevent it from saving new reminders.

- **Stop monitoring.** Open **On · Manage** or **View status** and choose **Turn off and keep hooks**. To remove the commands, choose **Review removal…** and confirm after checking the preview. If you move the app, review the hook update and check trust again.
- **No dots.** Check the monitoring status first. Make sure Finder and Terminal use the same CLI and the same absolute `CODEX_HOME` path without symbolic links. Check folder access, configuration and whether a second copy is listening. Changing CLI triggers a fresh check. Include the status, error code and versions in feedback. Keep previews, session names, paths and raw logs private.

## Software update

**Moving to the stable channel.** Versions 0.2.0 through 0.6.1 can see Mac previews only. Install 0.6.2, restart, then go to **Settings → Software update → Check now** again to get version 2.0 or later once available. Confirm each update separately. For 0.1.x, install a newer build manually in Finder.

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

- **A preview is available but the download stalls.** GitHub uses different hosts for release checks and ZIP downloads. Starting with 0.2.2, the progress label distinguishes connecting, receiving less than 1% and reconnecting. After a transient interruption or 45 seconds without data, StellaTide retries once within the same download. It requests the remaining bytes and starts over if the server sends the entire file. Cancelling or quitting removes the partial file.
- **ZIP download failed.** Choose **Retry download** or **Use browser** to get the same ZIP from GitHub. For a browser download, check the SHA-256, quit StellaTide and follow the first-launch steps to replace the app manually. Versions 0.2.0 and 0.2.1 lack resume and the browser button. Choose the matching Mac arm64 ZIP on the [releases page](https://github.com/XingHaiHuShen/StellaTide/releases). If the browser also fails, try another network.
- **Reporting a download problem.** Share the current and target versions, last progress shown and message under Software update. Keep temporary redirect links private. The exported diagnostic covers Codex connectivity only.
- **Verify & Reveal.** The current location may be read-only or unsupported. macOS can also run an app from a temporary `AppTranslocation` path even when the installed copy is in Applications. This button verifies the ZIP and reveals it in Finder without trying an in-place update.
- **Previous app restored.** The message distinguishes a failed launch request, launch timeout, missed connection between the two versions and an app location or identity mismatch. Choose **Show in Finder** to verify the ZIP again and locate it. If reporting the problem, include the exact message and both versions. Keep personal paths private.
- **Manual replacement.** When prompted to update manually, choose **Verify & Reveal** or **Show in Finder**. StellaTide checks the ZIP, app signature and download quarantine before revealing the file. Once it appears, quit StellaTide, extract the ZIP and use Finder to replace the original **StellaTide.app** in its permanent folder. Open the replacement from that folder. Check the menu bar and version as above. Keep Gatekeeper enabled and follow the [first-launch guidance](#first-launch) if macOS blocks launch.
- **Verification failed.** Stop using that package. Check for updates and download again.
- **Unconfirmed recovery, power loss or forced quit during installation.** Keep both copies. If recovery is unconfirmed, **Show in Finder** points to the recovery folder. To find it manually, press ⌘⇧. in the original app's folder and look for a hidden `.stellatide-update-…` folder. Use Get Info on both apps to identify the previous version. Only if you can identify it, quit StellaTide, move the current copy aside and move the previous app back into place. If unsure, keep both and report the message.

## Things to try

- **Refresh.** Click the refresh icon. StellaTide also checks about every two minutes, at quota resets and when the Mac wakes. The panel remains accessible during an offline refresh. A temporary outage keeps the last reading with an exclamation mark and the last successful time. Refresh again after reconnecting.
- **CLI discovery.** If `codex --version` works in Terminal but the app cannot find Codex, open the gear and select **Choose Codex…**. Only choose a trusted executable. Use ⌘⇧G to enter its folder. For npm installations also check `node --version`. Select **Use automatic path** or relaunch to revert.
- **Feedback.** Describe the step, expected result and observed behavior. Open the gear and choose **Export report…**. Review the preview and pick a folder. Finder reveals the new `StellaTide-MacCheck-*.json`. Share just the file or the result code in settings. If the panel never opens, report `MAC_START_FAILED` if shown, or the displayed error code and your major macOS version. Keep full Terminal output and screenshots containing personal paths private.

## Local data

StellaTide reads quota through your local Codex CLI. Codex handles sign-in and quota requests. StellaTide saves your menu bar display preference, theme, language, time format, startup update setting and channel selection. macOS manages the login item. The optional GitHub token is sent only to GitHub's releases list for the StellaTide repository. Downloads and redirects carry no token. Update requests carry no Codex data. Readings, the latest diagnostic and the manually selected path stay in memory until quit. Exported reports contain versions, architecture, CLI location category, environment flags, query stage, result, timings, quota window types and whether a reset time was present. They omit tokens, paths, accounts, exact quota, reset timestamps and raw errors. StellaTide never uploads reports.

StellaTide also remembers module switches and the monitoring switch. Once enabled and trusted, it checks local task events and read status. It keeps existing titles in memory for the visible page and drops them when you leave the list. To restore unread results it stores session and turn IDs, status and time under `~/.stellatide/`, separately for each Codex configuration directory. Approval requests, conversations and titles stay out of reminders and diagnostic reports.

The private folder `~/Library/Application Support/StellaTide/Resets` holds account fingerprints, automatic permissions and records to prevent duplicate use (credit and request IDs, deadlines and retry progress). Another running copy or a folder permission issue can restrict redemption. Reset records, balances, dates and model names stay out of the menu bar and diagnostic reports.

Bridge is outside this preview. To uninstall, turn off **Open StellaTide at login** or cancel a pending request, disable automatic resets, check any outstanding requests and remove saved GitHub tokens and StellaTide's hooks. Then quit and remove the app. Downloaded ZIPs, preferences, reset records, reminders and the bundled runtime’s extraction cache may remain.
