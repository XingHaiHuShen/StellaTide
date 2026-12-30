## 更新内容

- 修复旧会话记录晚到时漏掉新一轮完成提醒的问题。恢复大量提醒时减少重复刷新。
- 会话监测和额度查询现在使用同一份 Codex CLI。路径变化后会重新核实钩子信任。若配置已保存但信任检查超时，可直接重新检查。
- Codex 通用额度缺失或数据冲突时会暂停用卡。只有有效的每周额度也能用卡。切换账号后需重新确认，同账号的工作区就绪不会打断确认。
- 修复 Codex 重复上报旧记录时 Token 用量可能多算的问题。切换用量分析时保留已核实的图表总量，数据缺口提示更准确。
- Codex 额度按实际周期显示，旧套餐名 Team 统一显示为 Business。
- Antigravity 优先展开有可用额度的模型组，刷新时保留手动选择。持续写入的日志能更及时地反映在图表中。
- 切换设置页面后，软件更新只响应当前页面可用的按钮。

## What’s new

- Fixed missing completion reminders when older session events arrive late. Restoring many reminders now triggers fewer refreshes.
- Session monitoring and quota checks now use the same Codex CLI. StellaTide rechecks hook trust when the path changes. If the check times out after saving, you can retry it without saving again.
- Resets pause if Codex provides no general quota or sends conflicting data. A valid weekly limit alone is enough. Switching accounts requires fresh confirmation, while workspace setup on the same account no longer interrupts it.
- Fixed token overcounts when Codex replays older records. Switching Usage analysis on or off keeps verified chart totals visible, and incomplete data warnings are more accurate.
- Codex shows each limit’s actual duration and lists the former Team plan as Business.
- Antigravity opens a model group with available readings first and keeps your choices across refreshes. The chart tracks ongoing log updates more closely.
- After you switch settings pages, only enabled update buttons on the current page respond.
