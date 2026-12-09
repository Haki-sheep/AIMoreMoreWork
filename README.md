# MieDeck / AIMoreMoreWork

> [!NOTE]
> 本项目已停止维护并归档，仓库内容保持只读供参考。如需更完善的多 Agent 桌面工作台，推荐直接使用 [T3 Code](https://github.com/pingdotgg/t3code)。

MieDeck 是一个 Windows 桌面工作台。你可以把同一个项目里开着的多个 AI 会话放在一起聊，也可以让一个 AI 拆任务、另一个写代码、再交给第三个审查。

- 按项目整理会话，管理多个 Codex 实例，在工作台里继续聊天、看任务进度和上下文用量。
- 支持接入 Codex、Claude Code、Cursor CLI、DeepSeek Harness 和 Antigravity，可以把任务交给不同工具执行，再把结果回传给发起方。

## 下载和启动

1. 到 [GitHub Releases](https://github.com/Haki-sheep/AIMoreMoreWork/releases) 下载 `AIMoreMoreWork-2.1.0-win-x64.zip`，完整解压。
2. 在 64 位 Windows 上准备 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 和 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section)。
3. 打开 `CodexInstanceManager.exe`，进入工作台，点「添加工作区」，选你的项目文件夹。登录要使用的 AI 工具后，就可以选它开始聊天。

解压包里附带 CLI 和协作 Skill。想让已有的 AI 会话直接派发任务，或想从源码构建，可以看 [首次部署指南](docs/首次部署.md)。
