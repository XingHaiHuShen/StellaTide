# StellaTide Mac Check

[简体中文](README.zh-CN.md) · English

Check whether an Apple silicon Mac can find the Codex CLI and read general quota. Sign in to your local CLI first. The tool can also report a missing CLI. It includes .NET and runs independently of the menu bar preview. No Xcode installation is required.

## Run the check

1. Verify the source of the ZIP. If you received a SHA-256 checksum, type `shasum -a 256 ` in Terminal with a trailing space, drag in the ZIP and press Return. Stop if the first string differs from the checksum.
2. Extract the ZIP to a writable local folder. Double-click **StellaTide-MacCheck** inside it to open Terminal.
3. Review the local Codex path. If it points to your own CLI, type **y** and press Return. Return alone cancels. If the CLI is missing, the tool goes directly to the result.
4. Review the JSON preview. To save it, type **y** and press Return to create a new `StellaTide-MacCheck-xxxxxxxx.json` beside the tool. Return alone skips saving.
5. Send only that JSON to the person who gave you the kit, or share just the result code. Keep screenshots and complete logs private because they can contain personal paths.

**Quota.Ready** confirms that the CLI returned general quota. A weekly limit alone or zero usage can pass. To check reconnection, run the tool again after waking the Mac. Mark the reports as before and after sleep. They use different filenames. This does not test a resident app surviving sleep.

## If it does not start

- **Blocked by macOS** — This test kit has no paid Developer ID signature or Apple notarization. If macOS cannot verify the developer, you can report `OPEN_BLOCKED`. Only if you trust the source, verify the file and understand the risk, consult [Apple’s instructions for an individual app](https://support.apple.com/en-us/102445). Stop for damage, malware or unknown provenance. Keep system protections in place.
- **No check title** — Report `START_FAILED`, the macOS major version, chip type and failing step. These first two codes are for manual reporting.
- **Locate.Missing / Initialize.Disconnected** — Try `codex --version` in Terminal. For npm installs, check `node --version` too. If these work, drag the extracted executable into that same Terminal window and press Return. Label different results as double-click and Terminal. Keep command output private.
- **Quota.SignIn** — Check your account and sign-in status in Codex. For connection failures or timeouts, try again once the network recovers.

## Data and privacy

The tool checks common local CLI locations. After confirmation it runs `codex --version`, starts the local `codex app-server` and requests quota once. Codex manages its own sign-in and may contact its service. The tool never reads login credentials, sessions or chats, changes hooks, starts model turns or spends reset credits.

The report contains tool, OS and CLI versions, architecture, CLI location category, stage, result, timings, quota window types and whether a reset time was available. Flags indicate multiple installations, whether PATH includes the selected CLI and whether CODEX_HOME and proxy variables are set. Paths, proxy addresses, accounts, exact usage, timestamps, credit IDs and raw errors stay out of it. Nothing is uploaded automatically. You can remove the test folder afterwards. The bundled .NET runtime may leave an extraction cache in your home folder.
