# StellaTide · Mac menu bar preview

[简体中文](README.zh-CN.md) · English

For Apple silicon Macs running macOS 15 or later. The preview includes .NET and uses your signed-in local Codex CLI. The home panel shows quota and 28 days of token activity by default. Turn on [session activity](#session-activity) to see session status in the menu bar.

## First launch

1. Choose a Mac preview tagged `mac-v0.` on the [releases page](https://github.com/XingHaiHuShen/StellaTide/releases) and download its `-arm64.zip` file. In Terminal, type `shasum -a 256`, add a space, drag in the ZIP and press Return. Compare the first field with the SHA-256 shown next to the asset or supplied with your test build.
2. Extract the ZIP. In Finder, move **StellaTide.app** to a permanent folder you can write to, such as your own Applications folder (`~/Applications`). Keep the original name and open it from there to allow future updates in place. Look for the menu bar icon and give the first quota check a few seconds to replace `--%`. The app has no main window or Dock icon.
3. Click the icon to check the remaining percentage and reset time. A weekly limit alone is valid. The plan label appears only when recognized in the reply. **Margin −1%** means you have one percentage point less quota left than you would at an even pace throughout the week. For small differences, the bar shows your actual balance. Larger differences also appear as stripes on the bar.
4. Use the gear to select a quota or **Icon only**, then click **Done**. If the camera housing hides the item, double-click the app again to choose icon only or quit. The power button at the bottom of the panel quits StellaTide.

**If macOS blocks launch**, report `OPEN_BLOCKED`, the preview version, macOS version and alert text. This test build has an ad hoc signature covering the whole app. It has no Developer ID signature or Apple notarization. If the only issue is an unidentified developer, verify the source and checksum, understand the risk and consult [Apple’s instructions for a single app](https://support.apple.com/en-us/102445). Stop if the checksum differs or macOS reports damage or malware. Leave system protections enabled.

## Home panel modules

Open **Settings → Plugins → Modules** to control three modules independently. All three start enabled. Choose **Back → Done** to return to the home panel. StellaTide remembers your choices. Menu bar quota, errors and session monitoring stay active.

- **Overview** shows quota bars, the weekly margin and reset times. Quota checks continue when you hide it.
- **Credits & Limits** shows one line when Codex supplies extra information. Click the line, or the card icon on a short screen, for ChatGPT credits, personal spending limits, available resets and model limits. Each model period counts as one limit. Use the two sets of arrows to page through resets and models independently. **Back** returns to your token selection and session list.
- **Token Activity** starts on today. Hover over a day to preview its count. Move the pointer away to return to your selection. Click or drag and release to select a day, or use the date menu and arrows. Choose **Summary** for lifetime tokens, peak daily tokens, the longest turn and usage streaks. The home refresh button checks for new data. Turning off this module stops collection.

For each day, the account count takes priority, including an explicit zero. Local Codex logs fill missing dates and may include other accounts that share the same Codex folder. Zero and missing days both have empty bars. Selecting them shows **0 tokens** and **—**, respectively. Summary uses only account data and shows **—** for missing values.

While enabled, Token Activity reads usage events in `sessions` and `archived_sessions` under `CODEX_HOME` (default `~/.codex`), even without session hooks. Counts and the incremental index stay in memory until quit. After relaunch, a large history may take several passes to load. Diagnostic reports omit token counts and log contents.

### Viewing and using resets

Open **Credits & Limits** for dates in local time. The summary shows the earliest expiry only when Codex accounts for every available reset. Refresh after a known expiry. During a connection problem, reset details disappear. Other figures may show the last successful reading for an identified account. Viewing, paging and refreshing only read data.

- **Manual use.** Click **Use…** next to the reset you want and review its expiry and your remaining quota. If Codex supplies only a count, click **Use next reset…**. Codex chooses the reset and may pick one that expires later. The dialog defaults to **Cancel**. After confirmation, StellaTide checks the account and available resets again. Redemption is irreversible. If the button is missing, refresh or check in Codex.
- **Automatic use.** Turn this on per account in **Settings → Plugins → Usage**. It starts off. **Enable it on only one device per account.** Devices cannot check each other's settings. While running, StellaTide tries a specific reset only in its last 60 seconds and only if you have used general quota. Count-only and non-expiring resets are for manual use. Hiding the home module keeps the permission active. Turn it off under **Usage**. The switch survives a normal quit or update. After an unexpected exit, enable it again for affected accounts.
- **Unconfirmed result.** Refresh or check in Codex. A manual retry needs confirmation. Automatic use allows at most two retries before expiry. Retries keep the original request ID and selection. A manual retry stops further background retries. StellaTide blocks conflicting requests while the outcome is unknown. Keep your local reset records intact.

## Session activity

Monitoring is off by default. Skip this section if you only want quota and token activity.

1. Put the app in its permanent location. Open the gear and choose **Set up…** beside **Session activity**, then **Review installation…**. Check that the five proposed commands in `hooks.json` point to your copy of StellaTide.app before choosing **Install and enable**.
2. In the same Codex CLI, enter `/hooks`. Review and trust StellaTide's `UserPromptSubmit`, `Stop`, `Interrupt`, `SessionEnd` and `PermissionRequest` entries. The first four use `--activity-hook`. The last uses `--activity-permission` and leaves decisions to you.
3. Choose **Check again** under **Session activity** or wait for the automatic check. **Monitoring** appears once all five hooks are enabled and trusted. If you already installed and trusted the hooks, choose **Turn on monitoring**.

During activity the menu bar icon turns into the same pattern of dots as the Windows taskbar. Your quota display stays in place. Each session gets one dot. Above 25, the item shows the total. The StellaTide icon returns when idle. There are no system banners.

| Menu bar | Meaning |
| --- | --- |
| Pulsing dot in the menu bar text color | Running. The list uses a blue dot. Reduce Motion keeps the dots still. |
| Purple or cyan | Waiting for approval or an answer, respectively. Respond in Codex. |
| Amber | Unconfirmed. StellaTide is checking the turn. |
| Green or red | Completed or failed, respectively. Open the conversation to review the outcome. |

Click StellaTide to see sessions. The list adjusts to the available space, with up to six sessions per page. The app looks up existing names for the visible page only. Unnamed sessions have local numbers. Opening the list leaves reminders intact. A read receipt from Codex or a new turn in the same session clears the result. An interruption leaves no result reminder.

- **Stop monitoring.** Choose **Turn off and keep hooks** under **Session activity**. To remove the commands, choose **Review removal…** and confirm after checking the preview. If you move the app, review the hook update and check trust again.
- **No dots.** Check the monitoring status first. Finder and Terminal may use different executables or `CODEX_HOME` directories. Check folder access, configuration and whether a second copy is listening. Changing CLI triggers a fresh check. Include the status, error code and versions in feedback. Keep previews, session names, paths and raw logs private.

## Software update

If you have 0.1.x, install 0.2.0 or a newer preview manually once. By default, StellaTide checks GitHub anonymously for Mac previews at launch. Open the gear and find **Software update** to turn off **Check at launch** or use **Check now**. A failed update check leaves quota monitoring available.

1. When a dot appears on the gear, open Settings to read the changes in your language. Scroll for longer notes.
2. Click **Download ZIP**. You can cancel while downloading. StellaTide checks the version, source, size and SHA-256 and saves a new ZIP in Downloads. Existing files are preserved. You can keep using the current version.
3. Click **Restart & Update** when ready and watch for a macOS prompt. Only StellaTide restarts. The previous version quits once the new menu bar app confirms it is ready. Check the version in Settings. If you quit before installing, check and download again after reopening.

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
- **Show in Finder with a manual installation message.** The location may be read-only, or the previous version was restored after a failed launch. Click the button to locate the ZIP. Quit StellaTide, extract the ZIP, replace the app following the first-launch steps and reopen it. Follow the security guidance above if macOS displays a warning.
- **Verification failed.** Stop using that package. Check for updates and download again.
- **Unconfirmed recovery, power loss or forced quit during installation.** Keep both copies. In Finder, press ⌘⇧. in the original app's folder and look for a hidden `.stellatide-update-…` folder. Use Get Info on both apps to identify the previous version. Only if you can identify it, quit StellaTide, move the current copy aside and move the previous app back into place. If unsure, keep both and report the message.

## Things to try

- **Refresh.** Click the refresh icon. StellaTide also checks about every two minutes, at quota resets and when the Mac wakes. The panel remains accessible during an offline refresh. A temporary outage keeps the last reading with an exclamation mark and the last successful time. Refresh again after reconnecting.
- **CLI discovery.** If `codex --version` works in Terminal but the app cannot find Codex, open the gear and select **Choose Codex…**. Only choose a trusted executable. Use ⌘⇧G to enter its folder. For npm installations also check `node --version`. Select **Use automatic path** or relaunch to revert.
- **Feedback.** Describe the step, expected result and observed behavior. Open the gear and choose **Export report…**. Review the preview and pick a folder. Finder reveals the new `StellaTide-MacCheck-*.json`. Share just the file or the result code in settings. If the panel never opens, report `START_FAILED` or the displayed error code and your major macOS version. Keep full Terminal output and screenshots containing personal paths private.

## Local data

StellaTide reads quota through your local Codex CLI. Codex handles sign-in and quota requests. StellaTide saves the menu bar preference, startup update setting and channel selection. The optional GitHub token is sent only to GitHub's releases list for the StellaTide repository. Downloads and redirects carry no token. Update requests carry no Codex data. Readings, the latest diagnostic and the manually selected path stay in memory until quit. Exported reports contain versions, architecture, CLI location category, environment flags, query stage, result, timings, quota window types and whether a reset time was present. They omit tokens, paths, accounts, exact quota, reset timestamps and raw errors. StellaTide never uploads reports.

StellaTide also remembers module switches and the monitoring switch. Once enabled and trusted, it checks local task events and read status. It keeps existing titles in memory for the visible page and drops them when you leave the list. To restore unread results it stores session and turn IDs, status and time under `~/.stellatide/`, separately for each Codex configuration directory. Approval requests, conversations and titles stay out of reminders and diagnostic reports.

The private folder `~/Library/Application Support/StellaTide/Resets` holds account fingerprints, automatic permissions and records to prevent duplicate use (credit and request IDs, deadlines and retry progress). Another running copy or a folder permission issue can restrict redemption. Reset records, balances, dates and model names stay out of the menu bar and diagnostic reports.

Bridge is outside this preview. To uninstall, disable automatic resets, check any outstanding requests and remove saved GitHub tokens and StellaTide's hooks. Then quit and remove the app. Downloaded ZIPs, preferences, reset records, reminders and the bundled runtime’s extraction cache may remain.
