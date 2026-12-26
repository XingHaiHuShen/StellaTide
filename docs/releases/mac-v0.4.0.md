## 更新内容

- 首页新增「Token 活动」，显示近 28 天的每日用量。悬停可预览，点击或拖动可选定日期。点「汇总」查看账号累计用量、单日峰值、最长任务时长和连续使用天数。
- 每天优先显示账号记录，包括明确返回的 0。缺少记录的日期用本机 Codex 日志补齐，可能包含共用同一目录的其他账号。汇总只使用账号数据。
- 该模块默认开启，无需安装会话钩子。用量和索引只保留在内存中。在「设置 → 插件 → 模块」中关闭即可停止统计，额度和会话监测照常运行。

## What’s new

- Token Activity on the home panel shows daily usage for the last 28 days. Hover to preview a day, or click or drag to select it. Open Summary for lifetime tokens, peak daily usage, longest turn and usage streaks.
- Account data takes priority each day, including an explicit zero. Local Codex logs fill missing days and may include other accounts that share the same folder. Summary uses only account data.
- The module is on by default and works without session hooks. Usage and the index stay in memory. Turn it off in Settings → Plugins → Modules to stop collection. Quota checks and session monitoring keep running.
