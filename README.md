# StellaTide · 星汐

[简体中文](README.zh-CN.md) · English | [User guide](docs/USAGE.md) · [Session dots](docs/ACTIVITY_DOTS.md) · [Obsidian integration](https://github.com/XingHaiHuShen/StellaTide-Bridge)

**See your remaining Codex quota and session activity on the Windows taskbar.**

Open the panel to check your next reset and see how your weekly usage compares with an even pace. Switch to the detailed view for 28 days of token history. When several tasks are running, hover over the dots at the top of the panel to find the session waiting for your approval or reply.

![StellaTide in dark Detailed and light Compact layouts, with the Codex taskbar label](docs/images/stella-overview-en.png)

## Reading the panel

- **Remaining quota.** The `72%` in the screenshot is the share of the 5-hour limit you have left. You can also display the weekly limit or whichever limit has the lowest percentage remaining.
- **Weekly margin.** You have 55% left. At an even pace, you'd have 40% left. The panel shows the difference as `Margin +15%` and marks it with diagonal stripes on the bar.
- **Session dots.** Each dot represents one session. Purple means Codex needs approval, and cyan means it needs an answer. Green and red flag completed and failed tasks for you to review.

![The taskbar indicator when idle and with 3, 9, 25 and 26 sessions](docs/images/stella-taskbar-en.png)

The taskbar shows up to 25 dots, then switches to a count. The main panel shows up to six dots. Hover over `+N` to see the title, source and status of each additional session.

<p align="center">
  <img src="docs/images/stella-sessions-en.png" width="520" alt="Hovering over +3 shows sessions from Codex Desktop, Claudian and Codex CLI">
</p>

## Quick start

For the Apple silicon trial, see the [Mac preview guide](src/StellaTide.Mac/README.md).

**Development builds** let you choose Codex, Google Antigravity or both on first launch. Antigravity reads quota through Google's official `agy` CLI and works without Codex. See [data sources on Windows](docs/USAGE.md#data-sources-in-development-builds) or [on Mac](src/StellaTide.Mac/README.md#data-sources-in-development-builds) for supported CLI versions and how to pin a quota.

To get started with Codex in the Windows download, follow these steps.

1. On an x64 PC running Windows 10 version 1809 or later, install and sign in to the [Codex CLI](https://developers.openai.com/codex/cli/).
2. Download **`StellaTide-win-x64.zip`** from [GitHub Releases](https://github.com/XingHaiHuShen/StellaTide/releases/latest). The portable build includes the .NET runtime.
3. Extract the ZIP to a permanent folder and double-click `StellaTide.exe`.

A fresh installation opens the Compact panel on your desktop. Click **−** in the upper-right corner to move StellaTide to the taskbar. Click the **Codex** label to reopen the panel, then click the arrow in the upper-right corner to switch to Detailed.

If you're reading this file in the portable build, see the [project page on GitHub](https://github.com/XingHaiHuShen/StellaTide#readme) for screenshots and guides.

<details>
<summary>Run from source</summary>

Install a [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) compatible with [global.json](global.json). If you have Git, run these commands in PowerShell. You can also choose **Code → Download ZIP** on GitHub, extract the source and run just the last command from the repository root.

```powershell
git clone https://github.com/XingHaiHuShen/StellaTide.git
Set-Location .\StellaTide
dotnet run --project .\src\StellaTide\StellaTide.csproj -c Release
```

</details>

| To do this | Start here |
| --- | --- |
| Show the weekly limit on the taskbar | [Choose a limit](docs/USAGE.md#choose-a-limit) |
| Use a reset before it expires | [Auto-use expiring resets](docs/USAGE.md#auto-use-expiring-resets) (off by default) |
| Show only quota or review daily token counts | [Customize the panel](docs/USAGE.md#customize-the-panel) · [Token Activity](docs/USAGE.md#token-activity) |
| Track sessions on the taskbar | [Install and trust the Codex hooks](docs/ACTIVITY_DOTS.md#first-time-setup) |
| Clear reminders when you read Claudian replies in Obsidian | [Install the optional StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) |
| Check for and install a new version | [Settings → Run → Updates](docs/USAGE.md#software-update) |
| Troubleshoot a missing reading or session dot | [Run diagnostics](docs/USAGE.md#run-diagnostics) |
| Migrate from Codex Usage Widget, build a portable ZIP or troubleshoot missing usage | [User guide](docs/USAGE.md) |

## Data and privacy

StellaTide runs locally. The Codex CLI handles sign-in, usage queries and reset requests. Each day in the token chart uses the account total when available and local counts when the account has no entry.

By default, StellaTide checks GitHub anonymously once at startup for the latest stable release. Under **Settings → Run → Updates**, you can turn off the startup check or [use a personal GitHub token](docs/USAGE.md#update-channel) if you often hit a shared IP's rate limit. Downloads start only when you choose to update and never include your token.

StellaTide collects no telemetry and doesn't upload conversations, usage records or diagnostic logs. [See what stays on your computer](docs/USAGE.md#local-data-and-privacy).

## Project and license

[XingHaiHuShen](https://github.com/XingHaiHuShen) maintains StellaTide independently. It builds on [Codex Usage Widget](https://github.com/ognjeeen/codex-usage-widget) by Ognjen Marinković under the [MIT License](LICENSE) and preserves the original Git history and copyright notice. This project is unaffiliated with OpenAI.

[Build and test](docs/USAGE.md#build-and-test) · [Architecture](docs/ARCHITECTURE.md) · [Engineering decisions](docs/DECISIONS.md) · [Maintenance](docs/MAINTENANCE.md) · [Release process](docs/RELEASING.md)
