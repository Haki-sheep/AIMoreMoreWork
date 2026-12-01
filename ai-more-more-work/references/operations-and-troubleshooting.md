# AIMoreMoreWork 运维与排障

## 安装与指纹

初次接入或迁移目录后，从实际 CLI 执行 `install --instance <实例> [--skill <源包绝对目录>]`，随后重新加载 MCP。Skill 的 [CLI 脚本](../scripts/aimoremorework.ps1) 从包内 `config.json` 的 `cli_path`、管理器登记的 CLI 定位目录、脚本上级与 PATH 查找 CLI。

`doctor --instance <Codex实例>` 检查 CLI、MCP、Skill 和桌面桥接。它用 SHA-256 对比已安装 `SKILL.md` 与 CLI 同目录的 `ai-more-more-work/SKILL.md`。发布包缺少源时，可使用管理器配置的仓库根目录下的同名包；离线仅有安装包时沿用路径和桥接检查。报告指纹漂移时，从报告所示源重新安装或同步包。

Codex 首次使用须完成登录并至少有一个真实会话。实例离线时，管理器为会话查询、创建或派发启动对应桌面实例并等待桥接。`open --instance <实例> --session-id <准确ID>` 可打开原会话。

## 排查工作台会话的失败调用

`session-doctor --session <工作台席位ID|原会话ID|完整名称> [--project <工作区ID|完整名称>]` 只读检查 MieDeck 已保存的会话记录，管理器离线时也可使用。遇到重名时，按报错中的候选席位 ID 重查。

例如在发布目录运行 `.\AIMoreMoreWork.Cli.exe session-doctor --session "123123" --project "测试"`。结果中的 `failures` 是工具失败，`requestIssues` 是当前席位的发送失败或送达待确认回执，`deliveryLocks` 是当前原生会话仍生效的送达待确认锁，并注明来源席位。分类依据来自历史记录，`unknown` 表示需继续核对，`productNote` 单独指出历史中可能误导排障的产品提示。命令成功生成诊断后退出码为 0。

工具失败返回 `error_kind`。管理器连接失败、依赖未就绪、查询失败和投递待确认各有独立分类。只有带 `request_id` 的派发或写入操作在投递待确认时才需要按原标识核对和重试。

Windows 工作台先从 PATH 查找 Codex CLI，再尝试 `%LOCALAPPDATA%\OpenAI\Codex\bin` 中由 Codex 桌面端下载的 CLI，优先使用最近更新的程序，随后检查桌面应用包与常用 CLI 安装目录。若进程找不到 Git 或 ripgrep，工作台会按已安装的 Git 路径和入选 Codex 程序的同目录补齐可用工具。

## Rule + Skill 与开机自启

「Rule + Skill」页显示规则源和技能源，可查看包详情、打开源目录以及扫描目标。全局 Rule 取已配置的唯一 Markdown 文件。WorkBuddy 等手动目标使用「复制源规则」。

一键同步相当于 `library-sync-all [--source primary|library] [--scope codex|all]`。`primary` 从主实例的 Skills 取源，`library` 使用已配置的维护源库。`all` 覆盖已登记 Codex 和发现的受支持外部工具，`codex` 只处理已登记 Codex。写入先预检全部目标，更新中的次级 Codex 实例须退出。覆盖原包、旧别名或有效规则前备份，保留目标独有的 Skill 及 `.system`。Codex 优先使用生效的 `AGENTS.override.md`。

同步结果 `TargetList` 给出每个目标的路径、`Status`、备份和原因。`applied`、`unchanged`、`source`、`duplicate`、`unavailable` 指已应用、已一致、同源、重复、不可用。预检失败时整批停在写入前，过程中失败的项是 `failed`，剩余待写项是 `blocked`。保留先前成功项和备份，按结果接续。退出码 1 代表请求或目标失败；退出码 0 时也检查 `unavailable` 项。

单项操作通过 `library-scan-skills` / `library-scan-rules` 查实际目标。按需执行 `library-preview-skills`、`library-preview-agent-skills --agent <目标>`、`library-preview-rules --agents <目标>`，传 `--plan-file <绝对路径>` 生成新计划文件。核对计划后运行 `library-apply --plan-file <同一文件>`。应用前复查指纹，预览后源、目标或计划发生变化时重新预览。`shared` 通常指 `~/.agents/skills`，可供 Cursor 和 DSH 使用；Claude Code 的个人目录通常为 `~/.claude/skills`。DSH 目录可通过 `DSH_HOME`、`DSH_AGENTS_HOME` 覆盖。

维护库可导入任意包含 `SKILL.md` 的包，并可设置本机排除项。原实例页的配置同步会镜像主实例的完整 Skills 集合，将目标多余自定义包移入备份。Git 发布按维护仓库的开发流程处理。

「设置」页的开机自启默认关闭。开启后登记当前 Windows 用户启动项，登录时使用 `--background` 在托盘后台运行，已有进程时合并启动。打开托盘入口才显示主窗口。移动管理器后重新开启自启以登记新路径。

## 回传恢复、续跑与清理

CLI 与 MCP 的最终回报先存入本地发件箱。管理器离线时保留回报，启动后自动补录；拒绝的回报留在 `.rejected` 文件中供核对。每个任务只存一份结果。通知状态不明时从原主会话读收件箱，再按回报任务 ID 验收。

派发或创建结果不明时先核对任务记录与目标会话。用户确认执行会话确实已开始后，可用 `agent_reconcile` 或 `reconcile --task-id <ID> --session-id <已核对ID> --confirmed true` 接回原记录。用户确认主会话未收到结果后，可用 `agent_retry_return` 或 `retry-return --task-id <ID> --confirmed true` 重发通知。

实例退出后，由原主会话用 `agent_resume` 或 `resume --task-id <ID>` 继续处于可恢复状态的原任务。管理器核对会话占用和预算，保留原验收、下级任务与写入声明。手动续跑重新计算截止时间；自动恢复或接回在线实例的监控保留原截止时间。接续时先检查历史、产物和仍在运行的脚本。

用户要求清理时，可用 `agent_cleanup` 或 `cleanup --state interrupted|blocked|finished`，范围为当前会话作为主会话的记录。`interrupted` 只清理实例退出后阻塞的记录，`blocked` 清理所有阻塞记录，`finished` 清理已验收或撤销的记录。清理未完成任务会中断其下级联调并保留历史和项目产物。Codex 会话中的模型、工具或脚本需在原会话另行停止。

## Responses 64 MiB 请求容量

接入本机 Responses 适配器时，若 `mmcodex-responses-compat.log` 报 `Responses 请求超过容量限制`，先核对请求实际路由和入站请求总大小。`Source/Relay/ResponsesCompatServer.cs` 的 `MaxRequestBytes` 为 64 MiB，整份请求包含历史、图片 Base64、文字和工具定义。`/health` 的 200 仅确认服务存活，`/responses/compact` 同样受该上限约束。

按任务所需抽样嵌入截图，把原图留在本地并交接路径和索引。发生超限后使用宿主支持的方式减少历史图片负担；需要换会话时沿用已有授权，交接短摘要、验收标准和文件路径。保留首错时间、日志位置、上限、实测请求大小和配置变化，避免记录密钥与原始 Base64。
