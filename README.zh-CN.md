# 星汐 · StellaTide

简体中文 · [English](README.md)　｜　[Windows 指南](docs/USAGE.zh-CN.md) · [Mac 指南](src/StellaTide.Mac/README.zh-CN.md) · [会话状态点](docs/ACTIVITY_DOTS.zh-CN.md) · [Obsidian 联动](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/README.zh-CN.md)

**在 Windows 任务栏或 Mac 菜单栏查看 Codex 和 Google Antigravity 的剩余额度。**

两个来源可以单独使用，也可以同时启用。固定一项常显额度后，切换面板标签就能临时查看另一个来源，常显项保持不变。打开面板，还可以查看各项额度的重置时间，以及本周用量与均匀进度的差距。

两个来源都可查看近 28 天的 Token 记录。**Codex** 还会显示可用重置卡，并通过状态点提示正在等你授权或回答的会话。**Antigravity** 可独立使用。星汐通过 Google 官方原版 **`agy` 1.6.4** 只读查询额度，分开显示 Gemini 额度和第三方模型共享额度。

| 系统 | 正式版下载 | 安装与升级 |
| --- | --- | --- |
| Windows 10 1809 或更高版本，x64 | [StellaTide-win-x64.zip](https://github.com/XingHaiHuShen/StellaTide/releases/latest) | [Windows 指南](docs/USAGE.zh-CN.md#首次启动) |
| macOS 15 或更高版本，Apple 芯片 | [StellaTide-Mac-2.1.2-arm64.zip](https://github.com/XingHaiHuShen/StellaTide/releases/tag/mac-v2.1.2) | [Mac 指南](src/StellaTide.Mac/README.zh-CN.md#第一次运行) · [从预发布版升级](src/StellaTide.Mac/README.zh-CN.md#软件更新) |

## 看懂 Windows 面板

下图使用 Codex 示例数据，2.0 版部分按钮的位置已有调整。

![星汐的深色详情面板、浅色紧凑面板和任务栏标签](docs/images/stella-overview.png)

- **剩余额度。** 图中的 `72%` 是 5 小时额度的剩余比例。你也可以让任务栏显示每周额度，或始终显示剩余比例最低的一项。
- **每周余量。** 图中每周额度还剩 55%，按时间均匀使用应剩 40%，面板就显示「余量 +15%」。进度条上的斜纹标出这段差额。
- **会话状态。** 一个点对应一个会话。紫点提示等待授权，青点提示等待回答或 Claudian 侧聊有请求待处理。绿点或红点会提醒你查看完成或报错的任务。

![任务栏空闲及显示 3、9、25、26 个会话时的样子](docs/images/stella-taskbar.png)

任务栏最多显示 25 个点，超过后改为数字。主面板最多显示 6 个点，把鼠标移到 `+N` 上，可以逐条查看其余会话的标题、来源和状态。点击点阵可查看完整列表，切到 Antigravity 时也能查看。

<p align="center">
  <img src="docs/images/stella-sessions.png" width="520" alt="悬停在 +3 上，查看来自 Codex 桌面端、Claudian 和 CLI 的三个会话">
</p>

## Windows 快速开始

1. 安装并登录 [Codex CLI](https://developers.openai.com/codex/cli/) 或 [Antigravity CLI](docs/USAGE.zh-CN.md#连接-google-antigravity)，也可以同时使用两者。
2. 将 [Windows 便携包](https://github.com/XingHaiHuShen/StellaTide/releases/latest)解压到固定目录，双击 `StellaTide.exe`。便携包已包含 .NET 运行时。
3. 全新安装首次启动时，[选择数据来源](docs/USAGE.zh-CN.md#数据来源)并点击 **完成**。以后可在 **设置 → 插件 → 数据来源** 更改选择。

把鼠标移到额度行，点击图钉即可让任务栏常显这一项。点击 **−** 收起面板，单击任务栏标签重新展开。在 Codex 页点击右上角的箭头，可以切换**紧凑**和**详情**布局。

<details>
<summary>从源码运行</summary>

安装符合 [global.json](global.json) 要求的 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。如果已安装 Git，在 PowerShell 中执行以下命令。也可以从 GitHub 的 **Code → Download ZIP** 下载源码，解压后在仓库根目录执行最后一行。

```powershell
git clone https://github.com/XingHaiHuShen/StellaTide.git
Set-Location .\StellaTide
dotnet run --project .\src\StellaTide\StellaTide.csproj -c Release
```

</details>

| 想做什么 | 从这里开始 |
| --- | --- |
| 在任务栏固定一项额度 | [设置常显额度](docs/USAGE.zh-CN.md#设置任务栏常显额度) · [选择 Codex 额度](docs/USAGE.zh-CN.md#选择任务栏显示的额度) |
| 自动使用即将到期的重置卡 | [临期自动重置](docs/USAGE.zh-CN.md#临期自动重置)（默认关闭） |
| 只看额度，或查看每天用了多少 Token | [自定义面板](docs/USAGE.zh-CN.md#自定义面板) · [Windows](docs/USAGE.zh-CN.md#读懂-token-活动) 和 [Mac](src/StellaTide.Mac/README.zh-CN.md#token-活动) 的 Token 活动 |
| 分来源查看缓存命中率、输入输出 Token 和 API 等值费用估算 | 在 [Windows](docs/USAGE.zh-CN.md#用量分析) 或 [Mac](src/StellaTide.Mac/README.zh-CN.md#用量分析) 上开启 **用量分析** |
| 让任务栏显示会话状态点 | [安装并信任 Codex 钩子](docs/ACTIVITY_DOTS.zh-CN.md#首次启用) |
| 在 Obsidian 里跟踪 Claudian 侧聊、读完主会话回复后清除提醒 | [安装可选的 StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/README.zh-CN.md) |
| 检查并安装星汐新版 | [设置 → 运行 → 更新](docs/USAGE.zh-CN.md#软件更新) |
| 排查额度读取或会话提醒问题 | [运行诊断](docs/USAGE.zh-CN.md#运行诊断) |
| 从旧版迁移、构建便携版或排查用量问题 | [星汐使用指南](docs/USAGE.zh-CN.md) |

## 数据与隐私

星汐在本机运行。各来源的登录和额度查询由相应的 CLI 处理，重置请求由 Codex CLI 提交。「Token 活动」默认开启，升级时沿用原开关。Codex 图表优先采用账号每日总数，缺失的日期用本机记录补齐。Antigravity 图表只使用桌面 App 的本机日志。「用量分析」默认关闭，明细仅保留在内存中。

星汐默认在启动时匿名向 GitHub 查询当前平台的更新。你可以在 [Windows](docs/USAGE.zh-CN.md#更新渠道) 或 [Mac](src/StellaTide.Mac/README.zh-CN.md#更新渠道) 上关闭启动检查。若共用网络出口经常触发限流，也可改用 GitHub 个人令牌。只有你选择下载时才会获取更新包，下载请求不携带令牌。

星汐不收集遥测，也不上传对话内容、用量记录或诊断日志。可分别查看 [Windows](docs/USAGE.zh-CN.md#本地数据与隐私) 和 [Mac](src/StellaTide.Mac/README.zh-CN.md#本机数据) 在本机保存的数据。

## 项目与许可

星汐由 [XingHaiHuShen](https://github.com/XingHaiHuShen) 独立维护，基于 Ognjen Marinković 的 [Codex Usage Widget](https://github.com/ognjeeen/codex-usage-widget) 开发，保留原项目的 Git 历史与版权声明，采用 [MIT 许可证](LICENSE)。本项目与 OpenAI 和 Google 均无隶属关系。

[构建与测试](docs/USAGE.zh-CN.md#构建与测试) · [架构说明](docs/ARCHITECTURE.md) · [技术决策](docs/DECISIONS.md) · [维护指南](docs/MAINTENANCE.md) · [发布流程](docs/RELEASING.md)
