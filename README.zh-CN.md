<img src="assets/brand/StellaTide.svg" width="72" height="72" alt="星汐">

# 星汐 · StellaTide

[English](README.md) | 简体中文

星汐是一款 Windows 桌面与任务栏小组件。你可以随时查看 Codex 的 5 小时和每周剩余额度，
对照本周进度判断用量是否超前，回顾最近 28 天的 Token 活动。星汐通过官方 Codex CLI 在本机读取用量。

星汐由 [XingHaiHuShen](https://github.com/XingHaiHuShen) 独立维护，基于 Ognjen Marinković 的
[Codex Usage Widget](https://github.com/ognjeeen/codex-usage-widget) 开发，
保留原项目的 Git 提交历史和 [MIT 许可证](LICENSE)。本项目与 OpenAI 无隶属关系。

> **星汐 1.0.0** 正在开发中，尚未正式发布。
> 下方截图展示的是早期 Codex Usage Widget 界面。

[用量与活动状态修复说明](docs/LOCAL_FIXES.md) · [从源码运行](#开发)

![Codex Usage Widget 显示 5 小时和每周用量限制](docs/images/desktop-widget-limits.png)

## 快速开始

星汐需要 Windows 10 1809 或更高版本，以及已在本机登录的 Codex CLI。
如果 Codex CLI 不在 `PATH` 中，请将环境变量 `STELLATIDE_CODEX_PATH` 设置为
`codex.cmd` 或 `codex.exe` 的完整路径。

1. 安装 [global.json](global.json) 指定的 .NET SDK。
2. 克隆本仓库，按[开发说明](#开发)从源码运行。
3. 如果没有显示用量，请确认 PowerShell 中可以运行 `codex --version`，然后执行 `codex login`。
   使用自定义 CLI 路径时，将命令中的 `codex` 替换为 `& $env:STELLATIDE_CODEX_PATH`。

也可以自行[构建便携版](#构建便携版)，解压后启动 `StellaTide.exe`。
便携版包含 .NET 运行时。当前可执行文件尚未签名，Windows 可能会提示发布者未知。

如果 Windows 从 ZIP 临时目录启动星汐，星汐会将程序和许可证复制到
`%LOCALAPPDATA%\StellaTide\app\<version>`，然后从该目录重新启动。
从解压后的文件夹启动时，程序会继续在原位置运行。

### 从 Codex Usage Widget 切换到星汐

星汐可以与旧版同时运行，原有安装会保留。首次启动时，星汐从
`%LOCALAPPDATA%\CodexUsageWidget` 导入最多八项显示偏好，只补齐缺失的设置。
此后两个程序各自保存偏好。

如需开机启动，请在星汐的 **设置 → 运行** 中单独开启。若要启用[运行状态点](#运行状态点)，
即使已信任旧版组件的钩子，也要单独安装星汐的钩子并在 Codex 中确认信任。

## 功能

- 显示各个通用 Codex 用量周期的剩余百分比和重置时间
- 主窗口、任务栏标签和托盘图标共用一个可选择的用量限制
- 可在设置或快捷展开按钮中切换紧凑和详情布局；详情布局会显示额度、消费限制、可用重置的到期时间与使用入口、
  Token 活动以及 Codex 返回的模型专属限制
- 可在设置中选择跟随系统、浅色或深色主题，并提供五种预设强调色
- 自动检测 Windows 显示语言，不支持的语言回退到英语；也可在设置中固定使用英语或简体中文
- 可在设置中选择 Windows 区域时间格式、24 小时制或 12 小时制
- 可移动、始终置顶的桌面小组件，以及位于 Windows 通知区域旁的紧凑任务栏标签
- 在主面板上分别显示每个 Codex 会话的运行状态
- 每两分钟自动刷新，收到用量通知或通用额度到达重置时间时主动查询
- 支持全屏检测、多显示器 DPI，并可选择开机启动
- 日志仅保存在本地，不包含遥测，也不使用远程后端

## 显示模式与用量限制选择

**桌面小组件。** 顶部显示所选用量限制的摘要，其余通用限制列在下方。紧凑模式重点显示用量限制；
详情模式还会显示账户和 Token 活动信息。

**任务栏标签。** 在 Windows 通知区域旁显示所选用量限制的剩余百分比。悬停在星汐托盘图标上也能查看该数值。
剩余降至 25% 时，图标上的圆点变为橙色，降至 10% 时变为红色。

在 **设置 → 插件 → 详情模块** 中，可以分别开关三个内置插件。
关闭「概览」或「额度与限制」后，紧凑面板、任务栏和托盘仍会更新额度。
关闭「Token 活动」后，星汐会停止查询账号 Token 统计和扫描本机 Token 计数。
切换到紧凑布局时，已启用的插件继续运行。

在 **用量显示** 中选择 `5 小时限制`、`每周限制` 或 `剩余额度最少`。默认显示 5 小时周期。
不同 Codex 账户返回的用量周期可能不同；如果所选周期不可用，小组件会自动使用一个可用周期。

![Codex Usage Widget 详情模式预览](docs/images/detailed-widget.png)

Token 活动按最近 28 个自然日展示。每天优先使用账号记录，账号缺失的日期以本机 Codex 会话记录补齐。
星汐每 5 秒检查本机统计。仅在插件启动、本地日期变化和手动刷新时查询账号，查完即关闭连接。
查询失败时保留上次成功的账号数据。
悬停可以查看数据来源，汇总指标来自账号。Token 数量仅供参考。

紧凑模式与详情模式的概览都会显示每周余量，例如“余量 +15%”。正数表示实际剩余
高于按七天周期均匀使用时的参考剩余，负数表示低于参考。进度条用斜纹标出差额，悬停可查看
实际已用和参考已用。参考值按账户的重置时间计算，周期时间缺失或已过期时隐藏余量。

当有可用的用量限制重置时，可在详情模式中展开**用量限制重置次数**查看到期时间。选择**使用重置**后，
小组件始终要求确认，再使用所选重置，并由 Codex 将其应用到符合条件的用量限制。
如果旧版对同一次重置的请求仍在等待确认，请先在旧版中确认结果，再回到星汐重试。

![Codex Usage Widget 任务栏标签预览](docs/images/taskbar-label.png)

点击 `−` 按钮可将小组件移至任务栏。左键单击任务栏标签可打开或收起面板，右键可刷新、
打开设置、检查更新或退出。托盘图标菜单另可切换显示模式。语言、时间格式、主题、强调色、小组件布局、
显示的用量限制和开机启动设置会在选择后立即生效。
在 **设置 → 界面 → 显示** 中开启 **隐藏滚动条**，可同时隐藏详情面板和设置页的滚动条。
隐藏后仍可使用鼠标滚轮或触控板滚动。
**关于** 位于 **设置 → 运行** 底部。选择 **检查更新** 会打开
[星汐发布页](https://github.com/XingHaiHuShen/StellaTide/releases)。

## 运行状态点

主面板上每个本机会话对应一个点，最多显示 6 个，多出的会话合并为 `+N`。
蓝色呼吸点表示正在运行，橙色实心点表示状态待确认，青点表示有待回答的问题，紫点表示等待授权。
同时有提问和授权请求时优先显示紫点。Codex 桌面端和 CLI 写入可识别的问答事件后，
星汐会逐题匹配回复，全部答完后恢复运行状态。异步提问被工具受理时，青点会继续保留。
绿点表示正常完成，红点表示本轮报错。两者保留到 Codex 将对话标为已读或该会话开始下一轮。
没有已读标记时，只有同一会话开始下一轮才会替换提醒。手动中断直接收起。
悬停在圆点上可查看会话标题、创建来源和星汐观察到的状态时长。悬停在 `+N` 上可逐条查看其余会话并滚动。
星汐只在悬停时向本机 Codex 查询对应的标题和来源，移开后清除。缺少标题时使用稳定编号，
来源未知时显示 Codex。标题不会从对话预览中提取。

可选的 [StellaTide Bridge](integrations/obsidian/README.md) 支持 Obsidian 中 Claudian 的 Codex 主会话。
插件设置页显示当前 Claudian 版本和连接状态，兼容性根据实际可用的接口判断。
悬停在圆点或 `+N` 上时，星汐优先显示已打开的 Claudian 标签页自定义名，改名后下次悬停生效。
重置或关闭标签页后沿用会话标题。名称仅在内存中显示，匹配不上时沿用 Codex 标题或会话编号。
查看对应回复后，星汐会撤下该轮提醒。插件默认将核对通过的对话同步标为本机 Codex 已读。
在 **Obsidian → 设置 → StellaTide Bridge** 关闭「同步 Codex 已读状态」，即可只清除星汐提醒。
手动标为未读的对话会保留。Codex 桌面端可能要在下次刷新后才更新角标。
其他用户可以照常独立运行星汐。

任务栏空闲时显示一个灰点，1～25 个会话各显示一个点，超过 25 个显示实际数量。
运行中的点跟随任务栏文字颜色依次呼吸。等待授权优先占据第一个位置，有中心点时优先居中。
鼠标悬停在点阵或数字上可查看各状态的会话数。

星汐优先通过仅限当前 Windows 用户的命名管道接收钩子信号。
四项基础钩子启用并获得信任后，星汐会增量检查本机 Codex 会话日志，补齐遗漏的任务事件。
这项检查独立于「Token 活动」插件。星汐提取会话和轮次 ID、事件类型及时间，在内存中按请求编号和题号匹配问答状态，
通过本机 Codex 接口核实本轮结果和已读标记，不保存或上传对话正文。
如果客户端未写入提问标记，星汐可能漏报。跳过问题时若缺少回复标记，青点可能保留到本轮结束。
星汐主程序只查询已读状态，也不代你授权。紫点在同一批工具全部收尾或本轮任务结束时消失。
并行工具单独结束不会清除授权提醒，长命令获批后紫点可能仍会显示一段时间。

星汐优先从 `CODEX_HOME` 指定的目录读取钩子配置和本机会话日志，默认目录为 `~/.codex`。

1. 打开 **设置 → 运行 → Codex 集成**，找到 **Codex 运行状态**。
2. 选择 **检查钩子**，核对 `hooks.json` 的改动后选择 **安装钩子**。
3. 选择 **在 Codex 中批准**，输入 `/hooks`，核对后信任星汐的
   `UserPromptSubmit`、`Stop`、`Interrupt`、`SessionEnd` 和 `PermissionRequest`。
   如果前四项已受信任，只需检查并信任新增的 `PermissionRequest`。
4. 返回小组件并选择**重新检查**。

钩子只会在用户明确确认后安装，小组件不会在正常启动时自动安装。有关隐私、命令行设置、移除和恢复行为，
请参阅[运行状态点](docs/ACTIVITY_DOTS.md)。

## 隐私与本地数据

星汐通过本机安装的 Codex CLI 获取用量。运行状态点和 Token 活动分别从本机会话日志读取任务事件和 Token 计数，
对话正文留在原日志中。小组件不会抓取浏览器内容、读取身份验证密钥、发送遥测数据或使用
远程后端。身份验证始终由 Codex 管理。

星汐将以下文件保存在 `%LOCALAPPDATA%\StellaTide` 中。

- 启用配套插件后，`bridge-v1` 保存最近的已读摘要和临时等待状态
- `app\<version>\StellaTide.exe` 和 `LICENSE`：直接从 ZIP 启动时使用的程序副本和许可证
- `.legacy-preferences-imported`：标记旧版偏好导入已完成
- `display-mode.txt`：桌面小组件或任务栏标签的显示偏好
- `widget-density.txt`：紧凑或详情布局偏好
- `scroll-bars.txt` 记录详情面板和设置页共用的滚动条偏好。
- `detail-modules.txt` 记录已关闭的内置插件，升级后沿用已有选择。
- `displayed-limit.txt`：摘要区域显示的用量限制
- `theme.txt`：跟随系统、浅色或深色主题偏好
- `accent-palette.txt`：所选的预设强调色
- `language.txt`：跟随系统、英语或简体中文语言偏好
- `time-format.txt`：Windows 区域时间格式、24 小时制或 12 小时制偏好
- `pending-rate-limit-reset.json`：在 Codex 返回明确结果前保存未完成的重置尝试，
  防止重试时使用另一个重置
- `logs\stellatide-YYYYMMDD.log`：诊断日志，保留 14 天
- `token-activity.cache` 用于重启后恢复本机统计，仅保存近 28 天的逐日计数、文件元数据和校验摘要。
  缓存不含路径、标题或对话正文。关闭「Token 活动」后暂停读写，重新启用时清理过期记录。
  如需重建缓存，可退出星汐后删除这个文件。
- `activity-state\<session-id>.json`：每个会话最近一次活动事件的恢复信息
- `activity-reminders.json` 记录仍待查看的结果，每个会话仅保存一组 ID、状态与时间，提醒消失时同步清除。

小组件显示 ChatGPT 和 Codex 订阅用量限制，不显示 OpenAI API 账单或 API Key 用量。

## 卸载

1. 如果安装了星汐的钩子，在 **设置 → 运行 → Codex 集成** 中选择 **移除钩子**。
2. 在 **设置 → 运行** 中关闭 **开机启动**。
3. 退出星汐并删除解压后的星汐文件夹。
4. 如需清除星汐的设置、日志和程序副本，可删除 `%LOCALAPPDATA%\StellaTide`。
   旧版 Codex Usage Widget 的文件和启动项会保留。

## 开发

仓库通过 `global.json` 固定 .NET SDK 版本。构建 `StellaTide.slnx` 会生成
`StellaTide.exe` 和测试程序集。

```powershell
dotnet restore .\StellaTide.slnx
dotnet test .\StellaTide.slnx -c Release
dotnet run --project .\src\StellaTide\StellaTide.csproj
```

如需在不读取 Codex 用量的情况下预览两个通用用量周期，请先退出星汐，然后启动本地预览版本。

```powershell
dotnet run --project .\src\StellaTide\StellaTide.csproj -p:EnableUsagePreview=true -- --preview-usage
```

预览模式跳过旧版偏好导入，5 小时限制的剩余用量为 80%，每周限制为 15%。标准 Release 构建不接受预览参数。

每次构建都会将警告视为错误，并运行推荐的 .NET 分析器。

## 构建便携版

```powershell
.\scripts\publish.ps1 -Runtime win-x64
```

脚本会运行完整测试套件，并创建 `artifacts/release/StellaTide-win-x64.zip`。
通过 `-Runtime` 参数也可以构建 `win-arm64` 版本。完整的维护者发布流程请参阅[发布说明](docs/RELEASING.md)。

## 架构

模块职责、运行流程和扩展说明请参阅[架构文档](docs/ARCHITECTURE.md)。

## 许可证

本项目采用 [MIT License](LICENSE)。在保留版权声明和许可证文本的前提下，你可以使用、修改、Fork、
发布、再分发、再授权或销售本软件的副本。
