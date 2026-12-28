# 星汐 · StellaTide

简体中文 · [English](README.md)　｜　[使用指南](docs/USAGE.zh-CN.md) · [会话状态点](docs/ACTIVITY_DOTS.zh-CN.md) · [Obsidian 联动](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/README.zh-CN.md)

**在 Windows 任务栏查看 Codex 剩余额度和会话状态。**

点开面板，查看下次重置时间和本周用量进度。切到详情，还能回顾近 28 天的 Token 记录。同时运行几个任务时，把鼠标移到面板顶部的状态点上，就能找到正在等你授权或回答的会话。

![星汐的深色详情面板、浅色紧凑面板和任务栏标签](docs/images/stella-overview.png)

## 看懂面板上的数字和圆点

- **剩余额度。** 图中的 `72%` 是 5 小时额度的剩余比例。你也可以让任务栏显示每周额度，或始终显示剩余比例最低的一项。
- **每周余量。** 图中每周额度还剩 55%，按时间均匀使用应剩 40%，面板就显示「余量 +15%」。进度条上的斜纹标出这段差额。
- **会话状态。** 一个点对应一个会话。紫点提示等待授权，青点提示等待回答。任务完成或报错后，绿点或红点会提醒你查看结果。

![任务栏空闲及显示 3、9、25、26 个会话时的样子](docs/images/stella-taskbar.png)

任务栏最多显示 25 个点，超过后改为数字。主面板最多显示 6 个点，把鼠标移到 `+N` 上，可以逐条查看其余会话的标题、来源和状态。

<p align="center">
  <img src="docs/images/stella-sessions.png" width="520" alt="悬停在 +3 上，查看来自 Codex 桌面端、Claudian 和 CLI 的三个会话">
</p>

## 快速开始

使用 Apple 芯片 Mac 时，请参阅 [Mac 试用版指南](src/StellaTide.Mac/README.zh-CN.md)。

**开发版**首次启动时可选 Codex、Google Antigravity 或同时启用两者。只用 Antigravity 时，星汐通过 Google 官方工具 `agy` 只读查询额度，无需安装 Codex。支持的工具版本和常显额度设置见 [Windows 指南](docs/USAGE.zh-CN.md#开发版的数据来源)或 [Mac 指南](src/StellaTide.Mac/README.zh-CN.md#开发版的数据来源)。

在 Windows 下载版中使用 Codex，可按以下步骤操作。

1. 在 Windows 10 1809 或更高版本的 x64 电脑上，安装并登录 [Codex CLI](https://developers.openai.com/codex/cli/)。
2. 从 [GitHub 发布页](https://github.com/XingHaiHuShen/StellaTide/releases/latest) 下载 **`StellaTide-win-x64.zip`**。便携包已包含 .NET 运行时。
3. 将 ZIP 解压到固定目录，双击 `StellaTide.exe`。

全新安装默认打开桌面紧凑面板。点击右上角的 **−** 收进任务栏，单击任务栏上的 **Codex** 标签即可展开。点击面板右上角的箭头切换到详情。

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
| 让任务栏优先显示每周额度 | [选择显示的额度](docs/USAGE.zh-CN.md#选择任务栏显示的额度) |
| 自动使用即将到期的重置卡 | [临期自动重置](docs/USAGE.zh-CN.md#临期自动重置)（默认关闭） |
| 只看额度，或查看每天用了多少 Token | [自定义面板](docs/USAGE.zh-CN.md#自定义面板) · [读懂 Token 活动](docs/USAGE.zh-CN.md#读懂-token-活动) |
| 让任务栏显示会话状态点 | [安装并信任 Codex 钩子](docs/ACTIVITY_DOTS.zh-CN.md#首次启用) |
| 在 Obsidian 里读完 Claudian 回复后清除提醒 | [安装可选的 StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/README.zh-CN.md) |
| 检查并安装星汐新版 | [设置 → 运行 → 更新](docs/USAGE.zh-CN.md#软件更新) |
| 排查额度读取或会话提醒问题 | [运行诊断](docs/USAGE.zh-CN.md#运行诊断) |
| 从旧版迁移、构建便携版或排查用量问题 | [星汐使用指南](docs/USAGE.zh-CN.md) |

## 数据与隐私

星汐在本机运行，由 Codex CLI 管理登录、查询账号用量和提交重置请求。Token 统计按天优先采用账号记录，缺失的日期用本机记录补齐。

星汐默认在启动时向 GitHub 匿名查询一次最新正式版。你可以在 **设置 → 运行 → 更新** 关闭启动检查。如果共用网络出口经常触发限流，也可以[使用 GitHub 个人令牌](docs/USAGE.zh-CN.md#更新渠道)。只有你选择下载时才会获取更新包，下载请求不携带令牌。

星汐不收集遥测，也不上传对话内容、用量记录或诊断日志。[查看本机保存的数据](docs/USAGE.zh-CN.md#本地数据与隐私)

## 项目与许可

星汐由 [XingHaiHuShen](https://github.com/XingHaiHuShen) 独立维护，基于 Ognjen Marinković 的 [Codex Usage Widget](https://github.com/ognjeeen/codex-usage-widget) 开发，保留原项目的 Git 历史与版权声明，采用 [MIT 许可证](LICENSE)。本项目与 OpenAI 无隶属关系。

[构建与测试](docs/USAGE.zh-CN.md#构建与测试) · [架构说明](docs/ARCHITECTURE.md) · [技术决策](docs/DECISIONS.md) · [维护指南](docs/MAINTENANCE.md) · [发布流程](docs/RELEASING.md)
