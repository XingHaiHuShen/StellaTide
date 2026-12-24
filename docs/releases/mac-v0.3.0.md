## 更新内容

- Mac 菜单栏用和 Windows 任务栏相同的点阵显示 Codex 会话，旁边保留额度。每个会话一个点，超过 25 个显示总数，空闲时恢复星汐图标。
- 点开星汐，分页查看会话标题、来源和状态。紫点表示等待授权，青点表示等待回答。运行中的点会呼吸，橙点表示状态待确认。
- 绿点和红点分别提醒你查看正常完成和报错的结果。重启后仍可查看未读提醒，在 Codex 中读完对应会话后提醒消失。星汐不会弹出系统通知。
- 会话监测默认关闭。点齿轮，在「会话监测」中预览并安装五项钩子，然后在 Codex 的 /hooks 中逐项核对并信任。星汐只在查看列表时读取当前页已有的标题，关闭列表后清除。

## What’s new

- The Mac menu bar now shows the same Codex session dots as the Windows taskbar alongside your quota. Each session gets one dot. Above 25, the dots turn into a count. The StellaTide icon returns when idle.
- Click StellaTide to page through session titles, sources and statuses. Purple means Codex needs approval and cyan means it needs an answer. Running dots pulse. Amber means the status is still being checked.
- Green and red dots flag completed and failed turns for review. Unread reminders survive a restart and clear when you read the corresponding conversation in Codex. StellaTide sends no system notifications.
- Monitoring is off by default. Open the gear, choose Session activity, review and install the five hooks, then check and trust each one in Codex /hooks. StellaTide reads existing titles only for the visible page and clears them when you close the list.
