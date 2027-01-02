# StellaTide · 星汐

[简体中文](README.zh-CN.md) · English | [Windows guide](docs/USAGE.md) · [Mac guide](src/StellaTide.Mac/README.md) · [Session dots](docs/ACTIVITY_DOTS.md) · [Obsidian integration](https://github.com/XingHaiHuShen/StellaTide-Bridge)

**Track Codex and Google Antigravity quota on the Windows taskbar or Mac menu bar.**

Use either source on its own or enable both. Pin the quota you want to keep in sight, then switch tabs to check the other source without changing the pin. Open the panel to see when each limit resets and how your weekly usage compares with an even pace.

Both tabs show 28 days of token activity. **Codex** also shows available resets and session dots for tasks waiting for your approval or reply. **Antigravity** works without Codex. Read-only quota checks for Gemini and the shared allowance for third-party models require Google's original **`agy` 1.6.4**.

| Platform | Stable download | Setup |
| --- | --- | --- |
| Windows 10 version 1809 or later, x64 | [StellaTide-win-x64.zip](https://github.com/XingHaiHuShen/StellaTide/releases/latest) | [Windows guide](docs/USAGE.md#first-launch) |
| macOS 15 or later, Apple silicon | [StellaTide-Mac-2.1.2-arm64.zip](https://github.com/XingHaiHuShen/StellaTide/releases/tag/mac-v2.1.2) | [Mac guide](src/StellaTide.Mac/README.md#first-launch) · [Upgrade from a preview](src/StellaTide.Mac/README.md#software-update) |

## Reading the Windows panel

These screenshots show Codex with sample data. Some controls have moved in version 2.0.

![StellaTide in dark Detailed and light Compact layouts, with the Codex taskbar label](docs/images/stella-overview-en.png)

- **Remaining quota.** The `72%` in the screenshot is the share of the 5-hour limit you have left. You can also display the weekly limit or whichever limit has the lowest percentage remaining.
- **Weekly margin.** You have 55% left. At an even pace, you'd have 40% left. The panel shows the difference as `Margin +15%` and marks it with diagonal stripes on the bar.
- **Session dots.** Each dot represents one session. Purple means approval is needed. Cyan marks a question or a Claudian side chat waiting for input. Green and red flag completed and failed tasks for you to review.

![The taskbar indicator when idle and with 3, 9, 25 and 26 sessions](docs/images/stella-taskbar-en.png)

The taskbar shows up to 25 dots, then switches to a count. The main panel shows up to six dots. Hover over `+N` to see the title, source and status of each additional session. Click the dots to see the full list, even while viewing Antigravity.

<p align="center">
  <img src="docs/images/stella-sessions-en.png" width="520" alt="Hovering over +3 shows sessions from Codex Desktop, Claudian and Codex CLI">
</p>

## Windows quick start

1. Install and sign in to the [Codex CLI](https://developers.openai.com/codex/cli/), [Antigravity CLI](docs/USAGE.md#connect-google-antigravity) or both.
2. Extract the [Windows ZIP](https://github.com/XingHaiHuShen/StellaTide/releases/latest) to a permanent folder and double-click `StellaTide.exe`. The portable build includes .NET.
3. On first launch, [choose your data sources](docs/USAGE.md#data-sources) and click **Done**. To change them later, open **Settings → Plugins → Data sources**.

Hover over a quota row and click its pin to keep that quota on the taskbar. Click **−** to hide the panel and click the taskbar label to reopen it. On the Codex tab, the arrow in the upper-right corner switches between **Compact** and **Detailed**.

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
| Keep a quota on the taskbar | [Pin a quota](docs/USAGE.md#pin-a-quota-to-the-taskbar) · [Choose a Codex limit](docs/USAGE.md#choose-a-limit) |
| Use a reset before it expires | [Auto-use expiring resets](docs/USAGE.md#auto-use-expiring-resets) (off by default) |
| Show only quota or review daily token counts | [Customize the panel](docs/USAGE.md#customize-the-panel) · Token Activity on [Windows](docs/USAGE.md#token-activity) or [Mac](src/StellaTide.Mac/README.md#token-activity) |
| Check cache hits, input and output tokens, and estimated API costs by source | Turn on **Usage analysis** on [Windows](docs/USAGE.md#usage-analysis) or [Mac](src/StellaTide.Mac/README.md#usage-analysis) |
| Track sessions on the taskbar | [Install and trust the Codex hooks](docs/ACTIVITY_DOTS.md#first-time-setup) |
| Track live Claudian side chats and clear main chat reminders in Obsidian | [Install the optional StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) |
| Check for and install a new version | [Settings → Run → Updates](docs/USAGE.md#software-update) |
| Troubleshoot a missing reading or session dot | [Run diagnostics](docs/USAGE.md#run-diagnostics) |
| Migrate from Codex Usage Widget, build a portable ZIP or troubleshoot missing usage | [User guide](docs/USAGE.md) |

## Data and privacy

StellaTide runs locally. Each CLI handles its own sign-in and quota requests. The Codex CLI also handles resets. **Token Activity** is on by default and keeps your setting across upgrades. The Codex chart uses account totals where available and local counts for missing days. Antigravity uses only local desktop app logs. **Usage analysis** is off by default and keeps its breakdown in memory.

By default, StellaTide checks GitHub anonymously at startup for updates to your platform. You can turn off the startup check or use a personal GitHub token on [Windows](docs/USAGE.md#update-channel) or [Mac](src/StellaTide.Mac/README.md#update-channel) if you often hit a shared IP's rate limit. Downloads start only when you choose to update and never include your token.

StellaTide collects no telemetry and doesn't upload conversations, usage records or diagnostic logs. See what stays on your [Windows PC](docs/USAGE.md#local-data-and-privacy) or [Mac](src/StellaTide.Mac/README.md#local-data).

## Project and license

[XingHaiHuShen](https://github.com/XingHaiHuShen) maintains StellaTide independently. It builds on [Codex Usage Widget](https://github.com/ognjeeen/codex-usage-widget) by Ognjen Marinković under the [MIT License](LICENSE) and preserves the original Git history and copyright notice. This project is unaffiliated with OpenAI or Google.

[Build and test](docs/USAGE.md#build-and-test) · [Architecture](docs/ARCHITECTURE.md) · [Engineering decisions](docs/DECISIONS.md) · [Maintenance](docs/MAINTENANCE.md) · [Release process](docs/RELEASING.md)
