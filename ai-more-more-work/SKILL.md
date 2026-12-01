---
name: ai-more-more-work
description: 使用 AIMoreMoreWork 在 Codex Claude Code Cursor DSH Antigravity 之间派发联调任务 编队或使用原生子代理 并接收结果与验收
---

# ai-more-more-work

用于联调、跨会话交接、编队或原生子代理分工。用户用自然语言交代即可，常规参数自行映射。目标、写入范围、复用会话或验收有歧义且会改变交付时，先确认受影响事项。

## 选执行和审核方式

- **小活｜单兵** 纯只读，或单职责且只改 1～2 个紧邻文件并能用一条命令验收。当前会话直接做，有指定执行端时只派一席。小活若涉及写入，显式填 `caller_direct`。
- **中活｜串行** 多文件且改动强依赖，派一个执行会话，调用侧独立只读审核 `caller_subagent`。
- **大活｜包工头** 至少两份无文件重叠、各自可验的工作，且并行收益盖过交接与合入成本。按预算并行 2～4 个叶子，统筹串行合入和编译，再由独立只读审核子代理终审。

审核用 `review_mode`。用户说「对面自己审／审完再交／全包给它」选 `worker_self`。「你这边找小弟审／回来独立验」选 `caller_subagent`。「不用开审核／直接看一眼签收」选 `caller_direct`。协议缺省为只读 `caller_direct`、写入 `caller_subagent`。`worker_self` 仅目标 Codex 且有效子代理预算至少 1 时可用。独立审核用只读叶子按原标准核对实际 diff 或验证证据，`worker_self` 的 `completed` 须带 `review.passed=true` 和依据 `review.feedback`。

原生叶子明确 `subagent_max=0 session_max=0 cross_agent_max=0`，禁止继续委派。分档示例见 [协作方式](references/collaboration-selection.md)。

## OpenCode 与 Devin 路由别名

- 用户说「交给 OpenCode」「让 OpenCode 做」「OpenCode 接力」「用 OpenCode 修」时，必须调用 AIMoreMoreWork 的 `agent_start`，参数 `instance="opencode"`；在 DSH 中工具全名通常是 `mcp__AIMoreMoreWork__agent_start`。
- 用户说「交给 Devin」「让 Devin 做」「Devin 接力」「用 Devin 修」时，必须调用 AIMoreMoreWork 的 `agent_start`，参数 `instance="devin"`；在 DSH 中工具全名通常是 `mcp__AIMoreMoreWork__agent_start`。
- 严禁把 `opencode`、`devin` 仅作为宿主原生 subagent 的名称、角色或模型标签来冒充跨端执行。若正准备调用宿主原生 `subagent`，而用户明确提到 OpenCode 或 Devin，停止该调用并改用 AIMoreMoreWork；缺少 AIMoreMoreWork 工具时明确说明未接入，不要伪造派发。
- `agent_start` 返回后必须保存并使用真实 `task_id`。后续进度和结果用 `agent_task`（DSH 中通常是 `mcp__AIMoreMoreWork__agent_task`）查询，不能仅凭宿主会话里的推测判断完成。
- OpenCode/Devin 执行方在关键节点用 `relay_progress` 更新 `now/done/left/files`，最终按既有 `relay_report` 或终轮 `<mm-report>` 信封回报。

## 四步联调

优先用 AIMoreMoreWork MCP，缺少入口时用 [CLI 脚本](scripts/aimoremorework.ps1)。CLI 自动认 `CODEX_HOME` / `CODEX_THREAD_ID`、`ANTIGRAVITY_CONVERSATION_ID` 或 `CLAUDE_CODE_SESSION_ID`，显式 `--caller-instance` / `--caller-thread` 优先。MCP 也可识别宿主元数据。绑定真实当前会话，一次操作只用一个入口。

1. **定位** 目标实例和会话 ID 已明确就直接派。查找用 `agent_sessions` 或 `sessions --instance <实例> [--project <项目>] [--session <全名或ID>]`，重名用 ID。指定复用就保留原目标，新建须已有授权。
2. **派发** `agent_start` / `start --json-file <UTF-8临时文件绝对路径>`。新建填 `create_title`，复用填 `session`。Codex 缺 `project` 时由 `cwd` 匹配项目或作工作目录。外部端 `worker_limits` 缺省项归零，显式正数会被拒绝。保存 `request_id`、`task_id`，查看 `warnings`。投递不明先查原记录，同轮重试沿用 `request_id`。
3. **等结果** 继续可独立推进的工作。Codex、Antigravity、DSH 接收桌面通知。Claude Code、Cursor 执行 `wait --task-ids '<ID,ID>'`。结果已落盘即可返回，按 `waiting` 等剩余任务。用 `agent_inbox` / `inbox` 读待处理回报，按 ID 去重，用 `next_after` 翻页。避免反复刷状态。
4. **验收** 用 `agent_task` / `status --task-id <ID>` 读完整回报，按所选模式核对实际产物和证据。通过才用 `relay_accept` / `accept --task-id <ID>`。修复仍在授权内时直接修，或用新的 `request_id`、原 `session` 派返工，写清问题、最小改动范围和复验标准。统筹验收所有下级再回报。

```json
{"request_id":"本轮稳定标识","instance":"目标实例","session":"目标会话ID","title":"核对模块","instructions":"只读指定模块，列出问题位置、依据和未验项","acceptance":"复核位置与依据","workspace":{"access":"read_only"},"review_mode":"caller_direct"}
```

写入声明 `workspace={"access":"write","write_paths":["绝对路径"]}`，遵守工程隔离约定。根会话 `subagent_max`、`session_max`、`cross_agent_max` 默认各 3，`tree_session_max` 默认 8，`max_depth` 默认 3。下级受上级 `worker_limits` 约束。槽位不足时做本层可推进事项或报告阻塞。

## 紧凑回报

执行方用 `relay_progress` / `progress --json-file <文件>` 上报 `started`、关键节点 `progress` 或 `blocked`。只更新记录，无需定时发送。

```json
{"task_id":"任务ID","stage":"progress","message":"接口已改","now":"运行专项测试","done":["改接口"],"left":["整体验收"],"files":["Source/Example.cs"]}
```

`now` 写当前动作，`done`、`left` 写短语，`files` 写主要文件。`message` 也可单独承载纯文本或电报 JSON。用户问进度时，读 `agent_task` / `status` 的电报或旧 `progress`，用日常中文说已做、在做、待做，区分开工、回报与验收。

执行方用 `relay_report` / `report --json-file <文件>` 提交 `task_id`、`outcome`、`summary`、`artifacts`。`outcome` 取 `completed`、`needs_decision`、`failed`，写实际改动、证据和未验项，产物用绝对路径。由管理器读结果的执行端在终轮末尾放完整信封。

```text
<mm-report>{"outcome":"completed","summary":"改接口，专项测试通过，整体验收待做","artifacts":["C:/Work/Source/Example.cs"]}</mm-report>
```

审核字段为 `"review":{"passed":true,"feedback":"验收证据"}`。失败时保留首错和实际验证范围。

按需读 [Antigravity](references/providers/antigravity.md)、[Claude Code](references/providers/claude.md)、[Cursor](references/providers/cursor.md)、[DSH](references/providers/dsh.md)、[编队](references/formation.md) 或 [运维与排障](references/operations-and-troubleshooting.md)。
