# MmCodexMgr / AIMoreMoreWork 项目规则

- 用户要求首次部署或初始化 MieDeck 时，按 [首次部署流程](docs/首次部署.md) 执行

## 环境与命令约束
- Windows PowerShell 5.1 禁止使用 `&&` 串联命令，改用 `; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }`
- `git` 可执行文件路径为 `C:\Program Files\Git\cmd\git.exe`
- 绝不在终端命令里直接启动 GUI `CodexInstanceManager.exe`（沙箱会将其打开在隐藏桌面并抢占单实例互斥锁 `Local\CodexInstanceManager-fmz`），新版本构建完成后交由用户在本机 PowerShell 启动

## 保护文件与发布约定
- 未经用户本轮明确授权，禁止修改 `Source/Appearance/AgentTaskbarButton.cs` 与根目录 `CodexInstanceManager.exe`
- 新 Release 打包输出到 `Source\bin\Release-<版本>\app\`，且必须同目录发布 `Source/CodexInstanceManager.csproj` 与 `Cli/MmCodexMgr.Cli.csproj`（确保配套 `AIMoreMoreWork.Cli.exe` 就位且避免占用运行中旧版文件锁）

## 前后端契约与内嵌资源闭环
- 前后端线协议以 `Source/Workbench/Contracts/workbench.v1.ts` 与 `workbench.ecosystem.ts` 为唯一权威源，`Workbench/web/src/types/workbench.ts` 直接引用
- 修改 `Workbench/web/` 后，必须依次完成 `npm test`、`npm run build`、`dotnet build Tests/ManagerTests.csproj`，并核对 `Workbench/web/dist/index.html` 与 `CodexInstanceManager.dll` 内嵌资源 SHA-256 一致
- 桌面端（`>= 780px`）左侧栏、中间聊天区、右侧检视栏始终并排停靠，中间聊天区与输入框保持 `>= 420px`，禁止使用绝对定位浮层遮挡聊天或发送按钮

## 跨端协议硬约束
- Codex `app-server` 仅 `thread/unsubscribe` 不会将其移出 `loaded/list`，必须随轮次终态回收专属进程；取消回收全链路共享单一 10 秒单调总截止并保留 `DeliveryUnknown` 持久锁
- Cursor CLI `--force` 会在原生 SQLite 持久化完全访问标记，原地降权到 Ask/Auto 必须返回 HTTP 409 拒绝并引导新建会话
- 送达锁核对回写来源席回执前，必须校验来源席当前 `(provider, instanceId, externalSessionId)` 三元组与目标锁一致
