# StellaTide · Mac menu bar preview

[简体中文](README.zh-CN.md) · English

For Apple silicon Macs running macOS 15 or later. The preview includes .NET and uses your signed-in local Codex CLI. It reads quota only and leaves Windows and Bridge installations alone.

## First launch

1. Choose a Mac preview tagged `mac-v0.` on the [releases page](https://github.com/XingHaiHuShen/StellaTide/releases) and download its `-arm64.zip` file. In Terminal, type `shasum -a 256`, add a space, drag in the ZIP and press Return. Compare the first field with the SHA-256 shown next to the asset or supplied with your test build.
2. Extract the ZIP. In Finder, move **StellaTide.app** to a permanent folder you can write to, such as your own Applications folder (`~/Applications`). Keep the original name and open it from there to allow future updates in place. Look for the menu bar icon and give the first quota check a few seconds to replace `--%`. The app has no main window or Dock icon.
3. Click the icon to check the remaining percentage and reset time. A weekly limit alone is valid. The plan label appears only when recognized in the reply. **Margin −1%** means you have one percentage point less quota left than you would at an even pace throughout the week. For small differences, the bar shows your actual balance. Larger differences also appear as stripes on the bar.
4. Use the gear to select a quota or **Icon only**, then click **Done**. If the camera housing hides the item, double-click the app again to choose icon only or quit. The power button at the bottom of the panel quits StellaTide.

**If macOS blocks launch**, report `OPEN_BLOCKED`, the preview version, macOS version and alert text. This test build has an ad hoc signature covering the whole app. It has no Developer ID signature or Apple notarization. If the only issue is an unidentified developer, verify the source and checksum, understand the risk and consult [Apple’s instructions for a single app](https://support.apple.com/en-us/102445). Stop if the checksum differs or macOS reports damage or malware. Leave system protections enabled.

## Software update

If you have 0.1.x, install 0.2.0 or a newer preview manually once. StellaTide then checks GitHub anonymously for Mac previews at launch. Open the gear and find **Software update** to turn off **Check for updates at launch** or use **Check now** at any time. A failed update check leaves quota monitoring available.

1. When a dot appears on the gear, open Settings to read the changes in your language. Scroll for longer notes.
2. Click **Download ZIP**. You can cancel while downloading. StellaTide checks the version, source, size and SHA-256 and saves a new ZIP in Downloads. Existing files are preserved. You can keep using the current version.
3. Click **Restart & Update** when ready and watch for a macOS prompt. Only StellaTide restarts. The previous version quits once the new menu bar app confirms it is ready. Check the version in Settings. If you quit before installing, check and download again after reopening.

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

StellaTide reads quota through your local Codex CLI. Codex handles sign-in and quota requests. StellaTide saves the menu bar preference and the startup update setting. Update requests carry no Codex data or GitHub token. Readings, the latest diagnostic and the manually selected path stay in memory until quit. Exported reports contain versions, architecture, CLI location category, environment flags, query stage, result, timings, quota window types and whether a reset time was present. They omit paths, accounts, exact quota, reset timestamps and raw errors. StellaTide never uploads reports.

Session tracking, history charts, credit redemption and Bridge are outside this preview. Quit and remove the app to uninstall it. Downloaded ZIPs, system preferences and the bundled runtime’s extraction cache may remain.
