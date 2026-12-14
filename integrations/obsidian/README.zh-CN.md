# StellaTide Bridge

简体中文 · [English](README.md)　｜　[星汐首页](../../README.zh-CN.md) · [星汐使用指南](../../docs/USAGE.zh-CN.md)

在 Obsidian 的 Claudian 里查看一条 Codex 回复后，星汐就能撤下对应的完成或报错提醒。你还可以在星汐里看到 Claudian 标签页的自定义名称，以及哪些对话正在等你授权或回答。

Bridge 是可选的 Obsidian 插件，支持 Windows 上 **Claudian 的 Codex 主会话**，不含侧边对话、分支预览和临时会话。只使用 Codex 桌面端或 CLI 时，直接运行星汐即可。

> **Bridge 0.3.0** 适配 [Claudian 2.3.59](https://github.com/YishenTu/claudian/releases/tag/2.3.59) 的接口。Bridge 只向星汐提供本机数据。你查看最新一轮正常完成的回复时，Claudian 会自行尝试将 Codex 会话标为已读。

## 安装与更新

在同一个 Windows 用户账户下运行星汐和 Obsidian（1.13.0 或更高版本）。先在目标仓库中启用 Claudian，确认能使用 Codex，再按[会话状态点指南](../../docs/ACTIVITY_DOTS.zh-CN.md#首次启用)配置星汐的钩子。安装 Bridge 无需增加其他钩子，Claudian 中允许其他插件代你操作的选项可以保持关闭。

### 放入 Obsidian 仓库

Bridge 与星汐主程序独立编号。星汐 v1.1.0 附带的 Bridge 0.2.3 有单独的已读同步开关，无法识别 Claudian 2.3.59 的消息队列。

1. 从 [GitHub 发布页](https://github.com/XingHaiHuShen/StellaTide/releases/latest) 下载 **`StellaTide-Bridge-<version>.zip`**。如果发布页仍是 0.2.x，请按下方的[构建说明](#生成插件)从本版源码生成 0.3.0 的完整 ZIP。
2. 解压后会得到一个 `stellatide-bridge/` 文件夹，内含 `main.js`、`manifest.json` 和 `LICENSE`。将这个文件夹复制到目标仓库的 `.obsidian/plugins/` 下，与 `realclaudian` 文件夹并列。若自定义了 Obsidian 配置目录，请相应替换 `.obsidian`。
3. 在 **Obsidian → 设置 → 第三方插件** 中刷新列表，启用 **StellaTide Bridge**。
4. 在 Claudian 中打开一个 Codex 会话，再到 **设置 → StellaTide Bridge** 确认 Claudian 版本旁显示 **已连接**。

**更新时**，先在 Obsidian 中停用 Bridge，用新版文件覆盖原有 `stellatide-bridge/` 目录中的同名文件，再启用 Bridge。可保留旧版的 `data.json` 以便回退。0.3.0 已移除同步开关，忽略旧设置。

### 生成插件

只有从源码构建 Bridge 时才需要 Node.js 24 或更高版本。在星汐源码根目录打开 PowerShell，依次运行以下命令。

```powershell
node --test integrations/obsidian/tests/*.test.js
node integrations/obsidian/build.js
node --check artifacts/obsidian/stellatide-bridge/main.js
```

这些命令会运行测试，并在 `artifacts/obsidian/stellatide-bridge/` 下生成本机安装所需的 `main.js` 和 `manifest.json`。如需含许可证的完整 ZIP，可改用 PowerShell 7 运行 `.\scripts\package-bridge.ps1`，生成 `artifacts/release/StellaTide-Bridge-<version>.zip`。

## 试一次联动

等 Claudian 中的一个 Codex 任务在后台完成，把鼠标悬停在星汐主面板的绿点上，或在 `+N` 列表里找到它。切回 Obsidian，打开该会话，等最新回复加载完成。星汐应只撤下这一轮的提醒，其他会话的提醒保持原样。

| 在 Claudian 中发生的事 | 星汐如何显示 |
| --- | --- |
| Codex 请求授权 | 紫点。授权请求优先于待答问题，需由你在 Claudian 中处理 |
| 已处理所有授权，还有问题待答 | 青点。全部答完后，任务若仍在运行，主面板恢复蓝色呼吸点 |
| 本轮完成或报错 | 分别显示绿点或红点。如果你正看着该会话，回复完成时就会计为已查看 |
| 修改标签页名称 | 移开鼠标，再次悬停即可看到新名称 |

### 会话显示哪个名字

星汐确认会话由 Claudian 创建后，才会向 Bridge 查询对应的名称，并按以下顺序选用第一个可用的名称。

**已打开标签页的自定义名 → Claudian 保存的会话标题 → Codex 标题 → 会话编号**

例如，你把「整理资料」的标签页改名为「周报」，星汐就显示「周报」。

<p align="center">
  <img src="../../docs/images/stella-claudian.png" width="520" alt="悬停在绿点上，显示标签名周报、来源 Claudian 和正常完成时间">
</p>

重置标签名或关闭标签页后，只要 Claudian 仍能提供保存的标题，星汐就显示「整理资料」。悬停不会打开对话、标为已读或改写标题。

### 星汐提醒与 Codex 未读标记

**星汐按轮次撤下提醒。** 当 Obsidian 在前台、会话已加载并保存完毕、最新回复可见时，Bridge 会核对会话、轮次和结果，再向星汐发送本机回执。成功回复即使重新加载过也能匹配。报错时，Bridge 需要在任务运行期间识别到对应轮次，才能确认这次失败。

**Codex 按会话标记已读。** Claudian 2.3.59 仅在你查看的回复对应最新一轮且该轮正常完成时尝试同步，保留手动标记的未读。若最新一轮报错，请在 Codex 中查看或标记已读。Bridge 不修改 Codex 的已读状态，停用 Bridge 也不会关闭 Claudian 的同步。

## 排查联动问题

先看 **Obsidian → 设置 → StellaTide Bridge**。Bridge 会检查 Claudian 实际提供的接口，升级后无需匹配特定版本号。

| 连接状态 | 含义与处理 |
| --- | --- |
| 已连接 | Bridge 能读取 Claudian 的状态。星汐是否正在运行、Codex 侧栏是否已更新，需要分别确认 |
| 未连接 | 检查当前 Obsidian 仓库是否已安装并启用 Claudian |
| 接口不兼容 | Claudian 缺少所需接口，Bridge 会暂停受影响的功能。若使用旧版 Claudian，请先升级。若刚更新 Claudian，请检查是否有适配的 Bridge 版本 |
| 暂时不可用 | 运行或写入本机文件时遇到错误。Bridge 会自动重试，恢复后请重新打开目标会话 |

**已经看过，绿点或红点还在。** 安装或重载 Bridge 时，屏幕上原本显示的历史记录会保持原状。切到其他标签页再切回来，保持对话可见，等加载和保存结束。任务很快报错时，Bridge 可能来不及确认对应轮次，红点会保留到 Codex 确认已读或同一会话开始下一轮。

**绿点消失了，Codex 侧栏仍有未读。** 星汐收到本机回执就能撤下提醒。Claudian 和 Codex 桌面端通常各自运行独立的本地服务，侧栏可能要等下次刷新才更新。若标记一直保留，可在 Codex 中打开对应会话核对。

**改名后只看到旧标题或编号。** 先确认打开的是对应的 Obsidian 仓库。多个窗口给同一会话设置了不同标签名时，Bridge 优先采用已保存的会话标题。若多个仓库提供的标题相互冲突，星汐会沿用 Codex 标题或会话编号。

## 本机数据与卸载

Bridge 在本机通过 Windows 命名管道按需返回标题。关闭悬浮提示后，星汐即丢弃名称。Bridge 不上传或保存对话正文、命令、工具结果或登录凭据。

每个 Obsidian 仓库在 `%LOCALAPPDATA%\StellaTide\bridge-v1` 下保留一份状态文件，最多包含 256 条已读摘要和 64 条临时等待记录。摘要可供星汐重启后核对提醒，不会用于回写 Codex。临时记录包含会话与轮次 ID、等待状态和相关时间，超过 8 秒未更新便失效。

要断开与星汐的联动，请在 Obsidian 的 **第三方插件** 中停用或卸载 **StellaTide Bridge**。确认所有仓库都已停用后，可删除上述 `bridge-v1` 目录，清除所有仓库的联动记录。此操作会保留星汐主程序、Claudian、Codex 钩子和 Codex 的已读状态。
