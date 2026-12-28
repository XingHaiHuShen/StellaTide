# AGENTS.md

## Project

StellaTide is a .NET 10 quota monitor for Codex and Google Antigravity. The Windows WPF widget displays quota and Codex session activity on the desktop and taskbar. The local CLIs own account access. The optional Obsidian companion runs separately. Both apps check GitHub for updates.

The [Apple silicon Mac app](src/StellaTide.Mac/README.md) uses AppKit for the menu bar. Both apps use `main` and release independently. Follow the [Mac validation steps](docs/MAINTENANCE.md#apple-silicon-menu-bar-app) for that target. Run both platforms' tests for shared code.

Before changing code, read [README.md](README.md), [the architecture](docs/ARCHITECTURE.md) and the affected files and tests. Consult [decisions](docs/DECISIONS.md) for trade-offs and [maintenance](docs/MAINTENANCE.md) for known issues and verification. For release work, read [the release process](docs/RELEASING.md).

## Scope and decision discipline

- The maintainer decides product direction, UX and scope. Own the engineering assessment. Flag costly or fragile designs early, explain the trade-off and suggest a simpler alternative.
- Make the smallest complete change and preserve unrelated behavior. Follow established patterns. Keep speculative features, configuration, dependencies and unrelated cleanup out of the change.
- Introduce an abstraction only for a current problem, an existing boundary or a necessary test seam. Refactor when the structure prevents a safe change. Split by responsibility, never by line count alone.
- Before removing a workaround, identify the failure it prevents, check supported clients and verify the regression case. Keep compatibility code only while its premise holds.
- Resolve discoverable, reversible, in-scope implementation details by inspecting the repository and following its existing patterns. Do not stop for minor choices that do not materially affect the result.
- Ask before making a choice that materially changes UX, architecture, public behavior, data handling, packaging, supported platforms, or dependencies.

## Review and knowledge retention

- Review your own diff, including failure paths and unrelated changes. For an independent review, check each finding against current code, history and a reproduction where possible. Explain the evidence for accepting, deferring or rejecting it. Identify what remains unverified.
- Update the relevant guide with a behavior change. Keep English and Simplified Chinese user instructions aligned. Record durable design trade-offs in `docs/DECISIONS.md` and current contracts in `docs/ARCHITECTURE.md`.
- Keep confirmed risks and their exit criteria in the [maintenance queue](docs/MAINTENANCE.md#maintenance-queue). When a risk is resolved, retire the entry and retain the regression test or a short explanation near the safeguard. Keep product ideas and private discussions out of the queue.
- Make the reasoning recoverable from a clone. Prefer a focused test and a short explanation of the constraint over a transcript, an audit dump or duplicate documentation.

## Authorization and repository safety

- Treat existing uncommitted changes as user-owned. Do not overwrite, revert, reformat, stage, or include them unless they are explicitly part of the task.
- Do not commit, push, create, update or merge a pull request, tag, publish a release, rewrite history, or otherwise change remote state unless the user explicitly requests that action.
- When the user asks for a local implementation or preview, stop after local validation and wait for approval before any Git or GitHub publishing action.
- Flag useful commit points as work becomes reviewable. When authorized, separate independent changes into focused commits with their tests and documentation. Explain non-obvious reasons in the commit body. Several commits can share a PR. Merging and releasing are separate decisions.
- Never use destructive Git or filesystem commands to resolve an unrelated workspace problem.
- Keep personal machine paths, usernames, credentials, tokens, and environment-specific values out of tracked files. Use repository-relative paths in documentation and configuration.

## Architecture boundaries

- Put shared quota, token, protocol and download rules in `src/StellaTide.Core`. Keep it on `net10.0` without a desktop framework or a reference to an executable. Platform projects choose their CLI, storage, UI, version and installer. Test shared behavior in `tests/StellaTide.Core.Tests` on Windows and macOS.
- `Domain/` contains models and domain rules. It must not depend on WPF, Windows Forms, process management, JSON transport details, or Win32 APIs.
- `Application/` coordinates use cases and depends on domain types and ports such as `IUsageProvider`.
- `Infrastructure/` owns Codex protocol integration, process lifetime, settings persistence, logging, and Windows/Win32 integration.
- `Views/` owns WPF rendering and interaction. Do not parse Codex protocol payloads or perform persistence and process-management work in view code-behind.
- Keep Win32 interop in `Infrastructure/Windows/` and UI presentation in `Views/`.
- Preserve the explicit composition root in `App.xaml.cs`. Do not add a dependency-injection package without a concrete requirement.
- Prefer the existing .NET, WPF, and Win32 stack. Add a NuGet dependency only when it solves a concrete current requirement, and verify that its license is compatible with this public repository.
- Maintain the optional [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) in its own repository. The desktop app must work without Obsidian. Check both ends of any change to their [local protocol](docs/ARCHITECTURE.md#bridge-protocol).

## Windows UI changes

- Reproduce interaction bugs before changing focus, activation, hit-testing, z-order, window ownership, or fullscreen behavior.
- Preserve normal taskbar and notification-area behavior; a fix for one Windows shell state must not make the overlay steal focus or block unrelated input.
- When relevant to the change, verify behavior with DPI scaling, multiple monitors, different taskbar positions, and taskbar auto-hide rather than assuming the primary-monitor default.
- Validate visual and interaction changes by running the app on Windows. Do not claim that GUI behavior was verified if only automated tests were run.
- For user-visible UI changes, let the user verify the local build before committing or publishing when the workflow allows it.

## Validation

Start with the narrowest relevant test. For Windows code changes, run the solution checks from the repository root.

```powershell
dotnet restore .\StellaTide.slnx
dotnet build .\StellaTide.slnx -c Release --no-restore
dotnet test .\StellaTide.slnx -c Release --no-build
```

- Add or update regression tests for changed domain, application, parsing, settings, or testable Windows-integration behavior.
- For a bug fix, verify both the original failure scenario and the corrected behavior.
- For shared protocol changes, run both projects’ suites and [check interoperability](docs/MAINTENANCE.md#obsidian-companion) with their released versions. State which live checks were performed and which were simulated.
- Use synthetic accounts, credits and credentials in tests. Never spend a real credit to verify redemption.
- If Windows shell behavior cannot be covered reliably by an automated test, state that limitation and document the manual check performed.
- Documentation-only changes do not require a full build unless they alter commands, packaging, or release instructions.
- Use `scripts/publish.ps1` only when validating distribution or release-sensitive changes; it creates artifacts and is not required for ordinary edits.

## Privacy and product boundaries

- Use the official local Codex app-server flow and verified Google `agy` for read-only Antigravity checks. Never read, copy or log either client's sign-in secrets. Keep conversations, usage and diagnostics local. Do not add scraping, telemetry, analytics or a remote backend.
- Send the optional GitHub token only to this repository's fixed release metadata endpoints on `api.github.com`. Windows uses `releases/latest` and current-user DPAPI. The [Mac app](docs/ARCHITECTURE.md#apple-silicon-mac) uses numbered `releases` pages and the current user's local keychain. Keep downloads and redirects credential-free.
- Minimize diagnostics. Never log secrets or full sensitive payloads. Use synthetic fixtures and redact paths, IDs, titles and raw output before sharing evidence.

## Release discipline

- The Windows version comes from `src/StellaTide/StellaTide.csproj`. Windows releases use `vX.Y.Z` tags and contain only the Windows x64 ZIP. Bridge has its own [manifest and release process](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/docs/MAINTENANCE.md#release).
- [Mac releases](docs/RELEASING.md#mac-releases) use the Mac project version, `mac-vX.Y.Z` tags and only the tested arm64 ZIP. Both platforms publish stable releases from 2.0.0 onward. Keep Latest reserved for Windows and preserve the 0.6.2 transition prerelease. Approval to produce a trial build does not authorize publication.
- Follow `docs/RELEASING.md` and keep a single release path.
- Create or publish a release only after the requested changes are approved and the required CI checks pass.
- Never reuse or move an existing release tag.
