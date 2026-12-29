## 更新内容

- 修复跨日切换 Codex 账号后仍显示旧统计的问题。新账号尚无统计时会清除旧账号的累计用量，缺失日期由本机日志补齐。
- 修复 Codex 分支会话重复计算继承用量的问题。开启用量分析时，大日志分批读取期间会保留已核实的图表数据。
- Antigravity 日志只新增工具结果时，减少重复计算。缓存写入数冲突时保留已知用量，跳过该条费用和节省估算。
- Codex 用量记录损坏时会提示数据不完整。部分额度格式异常时仍显示可用读数，手动和自动用卡会暂停，直到收到有效回复。
- 选择比较 Antigravity 剩余额度时，若暂时只有一个百分比，星汐会显示这一项。两项都恢复后自动继续比较。

## What’s new

- Fixed stale Codex totals after switching accounts across midnight. If the new account has no statistics yet, StellaTide clears the previous account’s totals and fills missing days from local logs.
- Fixed double counting of usage inherited by Codex forks. Verified chart totals stay visible while Usage analysis catches up with large logs.
- StellaTide skips redundant calculations when Antigravity logs only add tool results. If cache write counts conflict, known totals still appear and the record is excluded from cost and savings estimates.
- Damaged Codex usage records now trigger a partial data warning. If some quota data is invalid, available readings stay visible and both manual and automatic resets pause until a valid reply arrives.
- If only one Antigravity percentage is available, StellaTide shows it temporarily and resumes comparing balances when both return.
