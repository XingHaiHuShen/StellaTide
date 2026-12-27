## 更新内容

- 减少 Token 活动扫描本机日志时的临时内存分配。继续使用旧会话时，即使日志修改时间尚未更新，星汐也能在检测到文件增长后补算用量。
- 菜单栏点阵和会话列表共用排序结果，减少重复计算，保留运行中圆点的呼吸效果。
- 仅检查会话钩子是否受信任时，星汐会在检查结束后约 3 秒释放空闲的 Codex 后台进程。查询会话时仍会复用连接。
- 多个侧边聊天响应较慢时，星汐会轮流查询已读状态和标题，减少已经读完的会话仍显示提醒的情况。

## What’s new

- Token Activity allocates less temporary memory when scanning local logs. It now picks up new usage in older sessions when it detects a growing log, even if the file’s modification time has yet to change.
- The menu bar dots and session list now share one sort order to reduce repeated work. Running dots keep their breathing animation.
- When StellaTide only checks whether session hooks are trusted, it releases the idle Codex background process about three seconds later. Session queries still reuse the connection.
- When several side chats respond slowly, StellaTide takes turns checking their read status and titles so reminders are less likely to linger after you read a reply.
