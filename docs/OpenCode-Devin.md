# OpenCode Desktop 和 Devin Local

发布包需要 Windows x64、.NET 8 Desktop Runtime 和 WebView2 Runtime。完整解压到独立目录。如果 2.0.0 还在托盘运行，从托盘退出后再从下面配置环境的 PowerShell 启动新版。两个版本使用同一单实例锁及同一用户数据目录。保留旧版目录，回退时退出新版，再启动旧目录的 EXE。

## OpenCode Desktop 2.4.1

先打开 OpenCode Desktop。启动 MieDeck 后进入 **设置 → Agent → OpenCode 连接**，点一次 **连接**。MieDeck 会按顺序解析 `MIEDECK_OPENCODE_URL`、已保存绑定、OpenCode CLI `service status` 报告的地址，最后才回退到本机默认地址 `http://127.0.0.1:28894`；随后由后端调用 OpenCode CLI 创建一次性配对码、兑换并验证 V2 服务。首次连接通常在数秒内完成，不需要浏览器或手工复制令牌。

连接成功后，令牌只与服务根地址绑定，经 Windows DPAPI（当前用户）保护并原子写入：

```text
%LOCALAPPDATA%\CodexInstanceManager\opencode\connection.dat
```

之后退出并重新双击 `CodexInstanceManager.exe`，OpenCode 席位会直接复用该绑定；独立 CLI 的 `doctor`、`sessions`、`projects` 和 CLI/MCP 自动派发也读取同一凭据。令牌失效时界面显示「重新连接」。需要重置时，退出 MieDeck 后删除上述文件，再重新连接。日志、接口响应和子进程环境不记录令牌或配对码。

```powershell
$appDir = '<新版解压目录>'
& (Join-Path $appDir 'AIMoreMoreWork.Cli.exe') doctor --instance opencode

# 可选：新会话使用已登录并可用的 provider/model。挂载会话沿用自身模型。
# $env:MIEDECK_OPENCODE_MODEL = 'opencode-go/deepseek-v4.1-flash'
```

如果使用非默认端口或独立服务，在 OpenCode 连接卡的「高级」中填写本机服务根地址，并粘贴 OpenCode 官方生成的完整 `/auth/connect/{code}` 一次性配对链接；链接地址必须与目标服务完全一致。界面的自动配对只接受回环 HTTP(S) 根地址，不跟随重定向、不使用代理。`MIEDECK_OPENCODE_URL` / `MIEDECK_OPENCODE_TOKEN` 仍是临时覆盖：设置后优先使用该环境连接，界面不会重复配对。[OpenCode 服务与认证](https://opencode.ai/docs/cli/web) · [OpenCode V2 API](https://opencode.ai/docs/api/)

在工作台添加项目目录后，选 **OpenCode Desktop**，可新建会话或挂载同目录的原生会话。工作台读取消息快照与原生终态。工具审批和中断在 OpenCode 桌面处理。新会话遇到 `provider.free-limit` 时，可通过上面的模型变量指定已可用的模型。

## Devin Local（ACP）

启动 MieDeck 后进入 **设置 → Agent → Devin 连接**。MieDeck 会依次解析 `MIEDECK_DEVIN_EXE`、PATH、Devin Desktop 标准安装/开始菜单快捷方式、卸载登记、App Paths 和运行中的桌面进程，并校验桌面旁的 `resources\app\extensions\windsurf\devin\bin\devin.exe`。本机实测无需配置 PATH，即可通过开始菜单快捷方式找到 Devin Desktop 随附 CLI。

已登录用户打开界面会直接显示「已连接」。显示「需要登录」时，点一次 **登录 Devin**；MieDeck 只在后台启动官方 `devin auth login`，由 Devin 自己的 OAuth 浏览器流程完成授权。界面会自动轮询并在完成后刷新席位，也可以取消等待。若浏览器没有自动打开，使用卡片中的 **复制登录命令** 在本机终端执行，再点 **刷新**。

```powershell
# 仅当自动发现失败时才显式指定；路径按实际安装目录修改。
$env:MIEDECK_DEVIN_EXE = 'D:\Program Files\Devin\resources\app\extensions\windsurf\devin\bin\devin.exe'
& $env:MIEDECK_DEVIN_EXE auth status
& (Join-Path $appDir 'AIMoreMoreWork.Cli.exe') doctor --instance devin
```

MieDeck 不读取、复制、保存或导出 `%APPDATA%\devin\credentials.toml`，也不解析或展示 `auth status` 中的账号信息；只保留布尔登录态。`WINDSURF_API_KEY` 存在时优先视为环境凭据，但仍须 ACP 握手成功才显示可用。登录授权 URL 和进程输出不会写入日志或持久化。

工作台按 ACP 握手提供会话列表和加载。Devin Desktop 创建的原生会话可以在 CLI 的列表中查到。同一会话由一个进程持有，挂载前先等待轮次结束，并在持有方关闭原会话。审批弹窗使用 ACP 提供的单次选项，无法对应时会取消该审批。CLI/MCP 自动派发遇到工具审批会结束该轮并回报。工作台的取消请求按原 ACP 会话发送。管理器重启后，挂起轮次标记为待核对。[Devin Local](https://docs.devin.ai/desktop/devin-local/overview) · [Devin ACP](https://docs.devin.ai/cli/acp/zed)

## 启动与派发

完成界面连接（或按需设置临时覆盖变量）后，在 PowerShell 中运行：

```powershell
& (Join-Path $appDir 'CodexInstanceManager.exe')
```

需要从既有主会话调用时，沿用 [首次部署指南](首次部署.md) 的 CLI 和 MCP 安装方式。用 `agent_instances` 查执行端，用 `agent_doctor` 查服务及登录状态。会话查询用 `agent_sessions`，也可使用以下 CLI 命令：

```powershell
$cli = Join-Path $appDir 'AIMoreMoreWork.Cli.exe'
& $cli sessions --instance opencode --cwd 'D:\feature\tool'
& $cli sessions --instance devin --cwd 'D:\feature\tool'
```

`agent_start` 或 CLI 的 `start --json-file` 接受以下请求。调用者沿用已有 Codex 等主会话绑定，待结果回报后查看任务状态。

```json
{
  "request_id": "readonly-check-01",
  "instance": "opencode",
  "create_title": "只读验收",
  "cwd": "D:\\feature\\tool",
  "title": "验证会话回报",
  "instructions": "只回复 CHECK-01，不调用工具，不修改文件，并按要求回报。",
  "acceptance": "回报摘要为 CHECK-01",
  "workspace": { "access": "read_only" }
}
```

复用时将 `create_title` 改为 `session` 并填原生 ID，目录沿用该会话。重试同一任务时沿用原 `request_id`。OpenCode 断线后会按记录的原生会话和请求标识继续读取，未确认时显示待核对。Devin ACP 的断线回报保留待核对状态。

## DSH 自动接入与 OpenCode/Devin 路由

MieDeck 启动后会在检测到 `%USERPROFILE%\.dsh`（或已配置/环境中的 DSH_HOME）时自动执行一次幂等接入：向 DSH 桌面 profile 的 `cordis.patch.yml` 写入托管 MCP 与调用方上下文插件，并把 `ai-more-more-work` Skill 同步到 `.dsh\skills`。目录迁移或重新解压后，新版管理器启动会自动把托管块改指当前 `AIMoreMoreWork.Cli.exe` 与随包插件；原配置先备份到 `%LOCALAPPDATA%\CodexInstanceManager\backups\dsh-integration`。也可手动执行：

```powershell
& (Join-Path $appDir 'AIMoreMoreWork.Cli.exe') install --instance dsh
& (Join-Path $appDir 'AIMoreMoreWork.Cli.exe') doctor --instance dsh
```

接入后直接在 DSH 中说「让 OpenCode 接力」或「交给 Devin 修」即可。Skill 与 MCP instructions 明确要求调用 `agent_start` 并分别使用 `instance="opencode"` / `instance="devin"`，禁止只用宿主原生 subagent 的名字冒充目标端。`agent_start` 返回的 `task_id` 必须继续用 `agent_task` 跟踪。DSH 的调用方上下文插件只在执行 AIMoreMoreWork 工具期间写入短时内存式会话映射，供 MCP 识别真实当前会话；不需要把某个固定 session id 写死在全局 MCP 配置里。

OpenCode 的本地执行进度现在由 MieDeck 从 v2 原生消息投影：工具调用、运行状态、完成状态和涉及的文件路径会写入 relay 的 `now/done/files`，可通过 `agent_task` 或状态查询看到。完整 shell 输出和补丁正文不会镜像进进度；最终成败仍以原生轮次终态和 `<mm-report>` 回报为准。 observe-only 恢复只核对最终回复，不伪造实时进度。
