## 更新内容

- 如果 0.2.0 或 0.2.1 下载本次更新时卡住，请从 GitHub 发布页顶部下载 ZIP，手动安装一次。
- 从 0.2.2 起，下载时遇到短暂断线或连续 45 秒收不到数据，星汐会自动重试一次。服务器支持续传时只下载剩余部分。仍然失败时可点「用浏览器下载」。
- 进度提示会区分正在连接、下载不足 1% 和正在重连。网络中断时会提示下载失败，避免误报为保存问题。
- 每周余量和 Windows 版采用相同的取整规则，避免两端在临界值附近相差一个百分点。

## What’s new

- If the download stalls in 0.2.0 or 0.2.1, get the ZIP at the top of the GitHub release page and install this update manually.
- Starting with 0.2.2, StellaTide retries once after a brief interruption or 45 seconds without data. It resumes where it left off if the server supports it. If the retry fails, choose Use browser.
- The progress label now distinguishes connecting, downloading less than 1% and reconnecting. A dropped connection no longer looks like a problem saving the ZIP.
- Weekly margins now use the same rounding rules as on Windows to avoid a one-point difference near rounding boundaries.
