# 星汐使用指南

简体中文 · [English](USAGE.md)　｜　[星汐首页](../README.zh-CN.md) · [会话状态点与钩子](ACTIVITY_DOTS.zh-CN.md) · [StellaTide Bridge](../integrations/obsidian/README.zh-CN.md)

[首次启动](#首次启动) · [额度与重置](#额度与重置) · [Token 活动](#读懂-token-活动) · [自定义面板](#自定义面板) · [常见问题](#常见问题) · [构建便携版](#构建便携版) · [卸载](#卸载)

## 首次启动

星汐适用于 Windows 10 1809 及以上版本。它显示 Codex 订阅用量，不包含 OpenAI API 账单或 API Key 用量。

1. 安装 [Codex CLI](https://developers.openai.com/codex/cli/)，在 PowerShell 中运行 `codex --version` 确认命令可用。首次使用请运行 `codex login`，登录要查看用量的账号。
2. 从 [GitHub 发布页](https://github.com/XingHaiHuShen/StellaTide/releases/latest) 下载 `StellaTide-win-x64.zip`，解压到固定目录，双击 `StellaTide.exe`。同页的 `.sha256` 文件可用于校验下载的 ZIP。Windows on Arm 用户可[自行构建便携版](#构建便携版)。
3. 全新安装默认打开桌面紧凑面板。首次同步成功后，面板会显示 `Synced` 和剩余百分比。点击右上角的箭头切到详情，查看 **Token 活动**。
4. 点击右上角的 **−** 将面板收进任务栏。若已在任务栏模式，单击通知区域旁的 **Codex** 标签即可展开面板。

只查看额度和 Token 记录时，到这里就设置好了。想看到多会话状态点，请继续[配置 Codex 钩子](ACTIVITY_DOTS.zh-CN.md#首次启用)。使用 Obsidian 的 Claudian 时，还可以安装 [StellaTide Bridge](../integrations/obsidian/README.zh-CN.md)。

### 常用操作

| 想做什么 | 操作 |
| --- | --- |
| 展开或收起面板 | 左键单击任务栏的 **Codex** 标签。收起后星汐继续运行 |
| 固定在桌面 | 右键单击通知区域的**星汐托盘图标**，选择 **显示模式 → 桌面小组件**。拖动面板顶部空白处可移动位置 |
| 切换紧凑和详情布局 | 点击主面板右上角的折叠箭头 |
| 刷新用量 | 点击主面板右上角的刷新按钮，或右键单击任务栏标签，选择 **刷新** |
| 打开或离开设置 | 点击面板右下角的齿轮。点击左上角的返回箭头或按 `Esc` 返回。若下拉菜单已展开，第一次按 `Esc` 会先收起菜单 |
| 查看版本和项目说明 | 打开 **设置 → 运行**，滚动至 **关于** |
| 退出星汐 | 右键单击任务栏标签或托盘图标，选择 **退出** |

### 从 Codex Usage Widget 迁移

首次正常启动时，星汐从 `%LOCALAPPDATA%\CodexUsageWidget` 导入最多八项显示偏好，只补齐星汐缺少的设置。之后两款程序分别保存设置。旧版文件、启动项和钩子都会保留。

要让星汐接替旧版，可先在旧版关闭开机启动并退出，再到星汐的 **设置 → 运行** 打开 **开机启动**。两款程序同时使用任务栏模式时，标签可能重叠。会话监测也需要在 Codex 中单独信任星汐的钩子。

## 额度与重置

<p align="center">
  <img src="images/stella-compact-demo.png" width="390" alt="Plus 示例，5 小时限制剩余 72%，每周限制剩余 55%，余量 +15%">
</p>

**大号百分比表示选中周期的剩余量，彩色进度条的末端表示实际已用量。** 图中选中 5 小时限制，已用 28%，所以主面板和任务栏都显示 72%。

### 选择任务栏显示的额度

进入 **设置 → 插件 → 用量显示 → 显示的限制**。这项选择同时影响紧凑面板的大号数字、详情面板的概览数字、任务栏标签和托盘图标。

| 选项 | 以上图为例 |
| --- | --- |
| 5 小时限制 | 显示 72%，这是初始选项 |
| 每周限制 | 显示 55% |
| 剩余额度最少 | 显示 55%。星汐比较所有通用周期的剩余比例，比例相同时优先显示先重置的周期 |

**套餐和额度周期由 Codex 分别提供。** 图中使用 Plus 演示数据。如果 Codex 为你的 Pro 账号只返回每周限制，面板就会显示 `Codex · Pro · Synced`，只列出每周限制。设置里的「5 小时限制（不可用）」会变灰。原先选择的周期不可用时，星汐会改选可用项并记住这次选择。

托盘图标上的小圆点表示所选周期的剩余量。高于 25% 时为绿色，降至 25% 时变为橙色，降至 10% 时变为红色。任务栏文字旁的[会话点阵](ACTIVITY_DOTS.zh-CN.md#在任务栏看总体情况)另有含义。

### 怎样理解每周余量

星汐根据下次重置时间推算当前七天周期已经过去的比例，把它作为均匀使用时的参考值。将鼠标移到每周进度条上，可以看到「实际已用」和「参考已用」。

图中的周期已经过去 60%，均匀使用应剩 40%。实际只用了 45%，还剩 55%。两者相差 **55% − 40% = +15%**，所以右下角写着「余量 +15%」。斜纹标出的就是这段差额。

用得比参考进度慢时，余量为正，斜纹在彩条后方。用得更快时，余量为负，斜纹覆盖彩条末端。若缺少重置时间，或本周期已结束、正在等待新读数，星汐会暂时隐藏余量。

### 什么时候刷新

星汐每 2 分钟查询一次额度。收到 Codex 的额度变更通知，或任一通用周期到达重置时间时，也会主动查询。

距离重置不足一天时，紧凑面板和详情概览会同时显示倒计时和本地时间，例如「47 分钟后重置 · 18:40」。不足 1 分钟时会直接写明。若到点后仍显示「已到重置时间 · 等待更新」，表示 Codex 还没返回新周期。星汐会在重置后约 5 秒和 20 秒再次检查，收到新周期后按新时间安排刷新。

### 手动使用重置次数

如果 Codex 提供了可用重置，打开详情布局，在 **额度与限制** 中展开 **用量限制重置次数**，查看到期时间。选择 **使用重置** 或 **使用下一个重置** 后，核对弹窗再确认。Codex 会将这次重置应用于符合条件的限制，**确认使用后无法撤销**。

普通的 **刷新** 只会重新查询用量。若上次使用重置的结果尚未确认，请保留本机的待确认记录。遇到旧版重置提示时，先回到 Codex Usage Widget 核实上一次的结果。

## 读懂 Token 活动

<p align="center">
  <img src="images/stella-detail-demo.png" width="390" alt="深色详情布局中的概览、额度与限制、28 天 Token 活动和账号汇总">
</p>

图表按本机日期显示最近 28 天，最右侧是今天。把鼠标移到某一天上，可查看日期、Token 数、数据来源和相对于图表峰值的比例。这里的百分比用于比较不同日期的用量，订阅额度请看 **概览**。

| 悬停看到的来源 | 这一天怎么算 |
| --- | --- |
| 账号统计 | 采用 Codex 返回的当天总数。明确返回 0 时保留这个值，显示实心短柱 |
| 本机统计 | 账号缺少这一天时，采用本机 Codex 会话及已归档会话中的计数 |
| 暂无数据 | 两边都没有这一天的记录，显示空心短柱 |

例如，账号统计只到昨天，今天就先显示本机统计。下次查到今天的账号记录后，星汐直接用它替换本机数字。**同一天只取一个来源，两份数字不会相加。**

- **账号统计**在插件启动、本地日期变化和手动刷新时查询。查询失败时，插件保留本次运行中上一次成功的结果。
- **本机统计**约每 5 秒检查一次新增记录。如果今天已经有账号数据，本机新增的计数不会覆盖它。想更新今天的账号数字，可点击 **刷新**。
- **图表下方的汇总**来自账号，包括累计 Token、单日 Token 峰值、最长任务时长和连续天数。累计 Token 涵盖的时间可能长于图表的 28 天。

## 自定义面板

点击齿轮进入设置，选择后立即生效。

<p align="center">
  <img src="images/stella-appearance.png" width="365" alt="界面设置中的主题、强调色、布局、滚动条、语言和时间格式">
  <img src="images/stella-plugins.png" width="365" alt="插件设置中的三个详情模块和用量显示选项">
</p>

在 **界面** 中可以切换浅色、深色或跟随系统，选择五种强调色之一。语言和时间格式可以跟随系统，也可以固定使用简体中文或英语、12 小时制或 24 小时制。开启 **隐藏滚动条** 后，主面板和设置页仍可用滚轮或触控板滚动。

**插件 → 详情模块**可以分别开关三个模块。

| 模块 | 面板内容 | 关闭后的变化 |
| --- | --- | --- |
| 概览 | 通用额度、每周余量和重置时间 | 隐藏详情页的概览，紧凑面板、任务栏和托盘继续更新 |
| 额度与限制 | Codex 提供的 ChatGPT 额度、个人消费限制、重置次数及模型专属限制 | 隐藏对应信息和手动重置入口 |
| Token 活动 | 近 28 天用量与账号汇总 | 停止账号 Token 查询和本机 Token 统计，保留已有缓存。会话状态点继续工作 |

切换到紧凑布局或收起面板时，已开启的模块继续运行。

在 **运行** 中可以设置开机启动、配置 [Codex 运行状态](ACTIVITY_DOTS.zh-CN.md) 和查看 **关于**。若已开启自动启动，星汐每次正常启动时都会将启动项指向当前程序。试用源码版后，请先退出，再从日常使用的固定目录启动一次。

## 常见问题

### 额度同步状态

紧挨着 **Codex** 的这一行表示额度同步状态。它和上方每个会话的运行状态相互独立。

| 状态 | 含义 |
| --- | --- |
| `Connecting…` | 正在建立初始连接 |
| `Syncing…` | 正在查询用量 |
| `Synced` | 上次查询成功。面板底部显示更新时间 |
| `Update failed · last reading` | 这次更新失败，仍显示上一次成功的读数 |
| `Usage unavailable` | 当前没有可显示的额度读数，请按面板提示检查 |

### 看不到额度，或额度一直没变

1. 点击 **刷新**，查看同步状态和面板底部时间。若显示上次读数，检查网络，等 Codex 恢复后再刷新。
2. 在 PowerShell 运行 `codex --version`。如果星汐找不到 CLI，可把用户环境变量 `STELLATIDE_CODEX_PATH` 设为 `codex.cmd` 或 `codex.exe` 的完整路径，重新启动星汐。使用该路径时，可运行 `& $env:STELLATIDE_CODEX_PATH --version` 检查。
3. 若提示登录，请运行 `codex login`。指定了自定义路径时，请运行 `& $env:STELLATIDE_CODEX_PATH login`。登录完成后回到面板刷新。

### 为什么看不到 Token 活动？

切换到详情布局，在 **设置 → 插件 → 详情模块** 确认 **Token 活动** 已开启。账号和本机都没返回可用统计时，模块会暂时隐藏。若图表可见、数字没变，先悬停确认当天的[统计来源](#读懂-token-活动)。如果缺少的是面板顶部的会话点，按[钩子检查步骤](ACTIVITY_DOTS.zh-CN.md#常见问题)排查。

### 找不到面板，或者再次启动没有反应

星汐同一时间只运行一个实例。先在通知区域和隐藏图标中找到星汐托盘图标，右键选择 **打开**。想让面板一直留在桌面上，可在同一菜单选择 **显示模式 → 桌面小组件**。

## 本地数据与隐私

星汐通过本机 Codex CLI 查询用量，登录和账号联网请求由 Codex 处理。星汐从本机会话日志提取 Token 计数和任务事件，只在悬停时按需查询会话标题。星汐不读取登录密钥，不上传对话正文、用量记录或诊断日志。

[StellaTide Bridge](../integrations/obsidian/README.zh-CN.md) 是可选的 Obsidian 插件，默认会将核对过的 Claudian 回复同步为 Codex 已读。只想撤下星汐提醒时，可在 Obsidian 的插件设置里关闭 **同步 Codex 已读状态**。

<details>
<summary>查看 %LOCALAPPDATA%\StellaTide 中的文件用途</summary>

| 文件或目录 | 用途 |
| --- | --- |
| `display-mode.txt`、`widget-density.txt`、`scroll-bars.txt` | 显示模式、布局和滚动条偏好 |
| `detail-modules.txt`、`displayed-limit.txt` | 关闭的详情模块及选中的额度周期 |
| `theme.txt`、`accent-palette.txt`、`language.txt`、`time-format.txt` | 主题、强调色、语言和时间格式 |
| `.legacy-preferences-imported` | 记录旧版偏好已导入 |
| `token-activity.cache` | 近 28 天本机计数、文件元数据和校验摘要。缓存不含路径、会话标题或正文 |
| `activity-state\`、`activity-reminders.json` | 恢复会话状态和待查看的结果，记录标识、事件或状态及时间 |
| `bridge-v1\` | Bridge 的已读摘要和临时等待记录 |
| `pending-rate-limit-reset.json` | 重置请求尚未得到明确结果时用于防止重复使用 |
| `logs\stellatide-YYYYMMDD.log` | 本机诊断日志。星汐启动时会尝试清理超过 14 天的日志。 |
| `app\<version>\` | 从 ZIP 临时位置启动时创建的程序副本与许可证 |

退出星汐后，单独删除 `token-activity.cache` 即可让插件在下次启用时从现有日志重建本机统计。账号数据补齐后，本机缓存仍保留在滚动的 28 天范围内。关闭插件时缓存暂停更新，重新启用时清理过期记录。

</details>

## 构建与测试

在 Windows 上安装符合 [global.json](../global.json) 要求的 .NET 10 SDK，在仓库根目录打开 PowerShell。

```powershell
dotnet restore .\StellaTide.slnx
dotnet build .\StellaTide.slnx -c Release --no-restore
dotnet test .\StellaTide.slnx -c Release --no-build
```

如需预览模拟额度，先退出正在运行的实例，再执行以下命令。

```powershell
dotnet run --project .\src\StellaTide\StellaTide.csproj -p:EnableUsagePreview=true -- --preview-usage
```

内置预览显示 `Preview`，5 小时和每周额度分别剩余 80% 和 15%，重置操作也使用模拟数据。预览会跳过旧版偏好导入和 Token 统计。文档配图另用一组 Plus 示例数据展示完整界面。常规 Release 构建不启用此预览参数。

## 构建便携版

在仓库根目录执行以下命令。

```powershell
.\scripts\publish.ps1 -Runtime win-x64
```

脚本运行主程序和相关组件的 .NET 测试，生成包含 .NET 运行时的 `artifacts/release/StellaTide-win-x64.zip`。Windows on Arm 可将参数改为 `win-arm64`。使用 Claudian 时，可从同一发布页下载独立的 [Bridge 插件包](../integrations/obsidian/README.zh-CN.md#安装与更新)。

解压后从固定目录运行。当前程序未签名，Windows 可能提示发布者未知。如果直接从 ZIP 临时位置启动，星汐会将程序和许可证复制到 `%LOCALAPPDATA%\StellaTide\app\<version>` 后重新启动。菜单中的 **检查更新** 会打开 [GitHub 发布页](https://github.com/XingHaiHuShen/StellaTide/releases)。

## 卸载

1. 如果使用了 Bridge，先在各个 Obsidian 仓库中[停用或卸载插件](../integrations/obsidian/README.zh-CN.md#本机数据与卸载)。
2. 如果配置过会话监测，在星汐的 **设置 → 运行 → Codex 集成** 中[移除星汐的钩子](ACTIVITY_DOTS.zh-CN.md#移除钩子)。
3. 关闭 **开机启动**，从任务栏或托盘菜单选择 **退出**，再删除解压出的星汐程序目录。
4. 如需清除全部偏好、统计缓存、日志和程序副本，先确认没有待处理的重置请求，再删除 `%LOCALAPPDATA%\StellaTide`。旧版 Codex Usage Widget 的文件和设置会保留。
