# StellaTide · Mac menu bar preview

[简体中文](README.zh-CN.md) · English

For Apple silicon Macs running macOS 15 or later. The preview includes .NET and uses your signed-in local Codex CLI. It reads quota only and leaves Windows and Bridge installations alone.

## First launch

1. Verify the source and SHA-256. In Terminal, type `shasum -a 256`, add a space, drag in the ZIP and press Return. Compare the first field with the checksum you received.
2. Extract the ZIP into a fresh folder and double-click the new **StellaTide.app** in Finder. Look for its icon in the menu bar. Allow a few seconds for the first background check to replace `--%`. The app has no main window or Dock icon.
3. Click the icon to check the remaining percentage and reset time. A weekly limit alone is valid. The plan label appears only when recognized in the reply. The striped segment shows the gap between your weekly balance and an even pace.
4. Use the gear to select a quota or **Icon only**, then click **Done**. If the camera housing hides the item, double-click the app again to choose icon only or quit. The power button at the bottom of the panel quits StellaTide.

**If macOS blocks launch**, report `OPEN_BLOCKED`, the preview version, macOS version and alert text. This test build has an ad hoc signature covering the whole app. It has no Developer ID signature or Apple notarization. If the only issue is an unidentified developer, verify the source and checksum, understand the risk and consult [Apple’s instructions for a single app](https://support.apple.com/en-us/102445). Stop if the checksum differs or macOS reports damage or malware. Leave system protections enabled.

## Things to try

- **Refresh.** Click the refresh icon. StellaTide also checks about every two minutes, at quota resets and when the Mac wakes. The panel remains accessible during an offline refresh. A temporary outage keeps the last reading with an exclamation mark and the last successful time. Refresh again after reconnecting.
- **CLI discovery.** If `codex --version` works in Terminal but the app cannot find Codex, open the gear and select **Choose Codex…**. Only choose a trusted executable. Use ⌘⇧G to enter its folder. For npm installations also check `node --version`. Select **Use automatic path** or relaunch to revert.
- **Feedback.** Describe the step, expected result and observed behavior. Open the gear and choose **Export report…**. Review the preview and pick a folder. Finder reveals the new `StellaTide-MacCheck-*.json`. Share just the file or the result code in settings. If the panel never opens, report `START_FAILED` or the displayed error code and your major macOS version. Keep full Terminal output and screenshots containing personal paths private.

## Local data

StellaTide reads quota through your local Codex CLI. Codex handles sign-in and network access. StellaTide saves only the menu bar display preference. Readings, the latest diagnostic and the manually selected path stay in memory until quit. Exported reports contain versions, architecture, CLI location category, environment flags, query stage, result, timings, quota window types and whether a reset time was present. They omit paths, accounts, exact quota, reset timestamps and raw errors. StellaTide never uploads reports.

Session tracking, history charts, credit redemption, Bridge and automatic updates are outside this preview. Quit and remove the app to uninstall it. System preferences and the bundled runtime’s extraction cache may remain.
