## 更新内容

- 首页新增「额度与限制」摘要。点开可查看 ChatGPT 额度、个人消费限制、重置卡到期时间和模型专属限制。可在「设置 → 插件 → 模块」隐藏摘要。
- 在详情页选择重置卡，确认后星汐会再次核对账号和卡片。若 Codex 只提供可用次数，确认框会说明由 Codex 选卡。确认框默认取消。
- 在「设置 → 插件 → 用量」可为当前账号开启临期自动重置，默认关闭。星汐运行时，仅在卡片到期前最后 60 秒且通用额度已有消耗时尝试。同一账号请只在一台设备开启。正常退出或更新会保留开关，异常退出后需重新开启。
- 用卡结果待确认时，星汐会拦截冲突请求。手动重试需再次确认，自动用卡在有效期内最多重试两次。重试沿用原请求编号和选卡方式，相关记录仅保存在本机。

## What’s new

- Open Credits & Limits on the home panel to see ChatGPT credits, personal spending limits, reset expiry dates and model limits. Hide the summary in Settings → Plugins → Modules.
- Choose a reset in the details view. StellaTide rechecks your account and selection after you confirm. If only a count is available, the dialog explains that Codex will choose the reset. Cancel is the default.
- Enable automatic resets per account in Settings → Plugins → Usage. This is off by default. While running, StellaTide tries a reset only in its final 60 seconds if you have used general quota. Enable it on only one device per account. The setting survives a normal quit or update. Turn it back on after an unexpected exit.
- StellaTide blocks conflicting requests while a reset is unconfirmed. Manual retries require confirmation. Automatic use allows up to two retries before expiry. Retries keep the original request ID and selection method. Records stay on this Mac.
