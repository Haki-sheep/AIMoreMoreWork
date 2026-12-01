namespace CodexInstanceManager;

public static class AgentToolCatalog
{
    public static object[] Tools() => new object[]
    {
        Tool("agent_instances", "列出可作为主会话或执行会话的实例 Codex 使用登记 ID 外部端使用 cursor dsh claude antigravity，执行端另支持 opencode devin，主会话取自 MCP 宿主绑定", new { }, Array.Empty<string>()),
        Tool("dsh_create", "通过 DSH 桌面后台创建可见会话 默认工作区省略 project 或填 default request_id 重试保持不变 不操作窗口", new { request_id = Text(128), title = Text(120), project = Text() }, new[] { "request_id", "title" }),
        Tool("dsh_rename", "重命名指定 DSH 桌面会话 不发送消息", new { session_id = Text(128), title = Text(120) }, new[] { "session_id", "title" }),
        Tool("dsh_send", "向指定 DSH 桌面会话发送消息 返回受理状态 request_id 重试保持不变 不代表完成 联调任务优先使用 agent_start 自动回传", new { session_id = Text(128), request_id = Text(128), message = Text(RelayLimits.MaxTextLength) }, new[] { "session_id", "request_id", "message" }),
        Tool("dsh_reply", "按原 request_id 读取 DSH 回复 轮次完成才 completed=true 不启动模型 仅单次查询 不循环轮询", new { session_id = Text(128), request_id = Text(128) }, new[] { "session_id", "request_id" }),
        Tool("agent_projects", "读取指定实例的本地项目目录 不会启动模型", new { instance = Text() }, new[] { "instance" }),
        Tool("agent_sessions", "在指定实例中按会话完整名称或 ID 查找 project 可选 省略时包含无项目会话 会话按页读取 重名时需使用 ID", new { instance = Text(), project = Text(), cwd = Text(), session = Text(), offset = Number(0) }, new[] { "instance" }),
        Tool("agent_start", "派发已授权联调任务 session 与 create_title 二选一 重试沿用 request_id 等待及验收按返回提示处理", new
        {
            cwd = new { type = "string", description = "绝对目录 新建 Cursor 或 Claude 默认需要 OpenCode 和 Devin 新建必须提供 Antigravity 新建可选 Codex 未指定 project 时按目录匹配项目或在该目录新建" },
            model = OptionalParameter("Codex Cursor Claude 可用 空模型由 Codex 沿用现有设置"),
            thinking = OptionalParameter("Codex 可选 " + string.Join(" ", RelayLimits.CodexThinkingList) + " 外部端忽略并返回 warnings"),
            cursor_cli_path = OptionalParameter("Cursor CLI 可选绝对路径"),
            request_id = Text(128), instance = new { type = "string", minLength = 1, description = "Codex 登记实例 或 cursor claude dsh antigravity opencode devin" },
            project = OptionalParameter("Codex 项目或 DSH 工作区 省略时 DSH 新建用默认工作区"),
            session = Text(), create_title = Text(120), title = Text(120), instructions = Text(RelayLimits.MaxTextLength), acceptance = Text(RelayLimits.MaxTextLength),
            review_mode = new { type = new[] { "string", "null" }, @enum = new string?[] { RelayReviewPolicy.CallerSubagent, RelayReviewPolicy.WorkerSelf, RelayReviewPolicy.CallerDirect, "", null }, description = "缺省时写入用 caller_subagent 只读用 caller_direct worker_self 仅 Codex 且 worker_limits.subagent_max 至少为 1 同一请求重试沿用有效模式" },
            subagent_max = new { type = "integer", minimum = 0, @default = RelayLimits.DefaultSubagentMax, description = "原生子代理上限 下级继承预算 显式零禁用 原生子代理只能执行下级任务" },
            session_max = new { type = "integer", minimum = 0, @default = AgentManagementService.DefaultSessionMax, description = "同实例协作并发 下级遵守上级预算" },
            cross_agent_max = new { type = "integer", minimum = 0, @default = AgentManagementService.DefaultCrossAgentMax, description = "跨实例联调并发 下级遵守上级预算" },
            timeout_minutes = new { type = "integer", minimum = 0, maximum = 1440, description = "等待回报分钟数 默认 60 零表示无限等待" },
            tree_session_max = Number(1), max_depth = new { type = "integer", minimum = 1, maximum = RelayLimits.MaxTreeDepth },
            worker_limits = new { type = "object", description = "执行方预算 Codex 缺省项继承本层 外部执行端缺省项为零", properties = new { subagent_max = Number(0), session_max = Number(0), cross_agent_max = Number(0) }, additionalProperties = false },
            workspace = new { type = "object", properties = new { access = new { type = "string", @enum = new[] { "read_only", "write" } }, write_paths = new { type = "array", items = Text(1024), maxItems = 20 } }, required = new[] { "access" }, additionalProperties = false }
        }, new[] { "request_id", "instance", "title", "instructions", "acceptance", "workspace" }),
        Tool("agent_task", "按任务 ID 读取状态 进度 结果 预算 review_mode 与审核回执 review 可读取收件箱条目正文", new { task_id = Text(128) }, new[] { "task_id" }),
        Tool("agent_inbox", "读取当前主会话的待处理回传 Codex Antigravity DSH 支持桌面通知 Claude Code 与 Cursor 的结果显示待主会话拉取 正文用 agent_task 验收用 relay_accept 后续页传 next_after 到 after", new { after = Text(128) }, Array.Empty<string>()),
        Tool("agent_open", "启动指定实例并打开已存在的准确会话 不新建会话 不发送执行消息", new { instance = Text(), session_id = Text(128) }, new[] { "instance", "session_id" }),
        Tool("agent_resume", "仅任务主会话恢复实例退出后的原任务 自动打开原执行会话 空闲时投递续跑消息 保留原任务和下级 投递不明时禁止使用 已恢复的请求不重复发送", new { task_id = Text(128) }, new[] { "task_id" }),
        Tool("agent_cleanup", "按用户要求清理当前主会话名下的联调记录 interrupted=实例退出后阻塞 blocked=所有阻塞 finished=已验收或已撤销 未结束任务的下级联调会被中断 不删除对话或项目文件 Cursor CLI 及其子进程会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 模型或脚本需另行停止", new { state = new { type = "string", @enum = new[] { "interrupted", "blocked", "finished" } } }, new[] { "state" }),
        Tool("agent_tree", "分页读取当前任务的直接下级 摘要按需加载 不要轮询", new { task_id = Text(128), offset = Number(0) }, new[] { "task_id" }),
        Tool("agent_cancel", "仅任务主会话中断本任务和下级联调 Cursor CLI 及其子进程会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 模型或脚本需另行停止", new { task_id = Text(128) }, new[] { "task_id" }),
        Tool("relay_progress", "执行方上报开始 阶段进展或阻塞 接受电报字段与旧版 message 无需心跳", new
        {
            task_id = Text(128), stage = new { type = "string", @enum = new[] { "started", "progress", "blocked" } },
            message = Text(RelayLimits.MaxEventLength), now = Text(RelayLimits.MaxEventLength),
            done = ProgressEntries("已完成"), left = ProgressEntries("待完成"), files = ProgressEntries("涉及文件")
        }, new[] { "task_id", "stage" }),
        Tool("agent_retry_return", "仅在用户已核对原主会话未收到回传后重发已保存的结果 不自动调用 此操作可能重复唤醒主会话", new { task_id = Text(128), confirmed = new { type = "boolean" } }, new[] { "task_id", "confirmed" }),
        Tool("agent_reconcile", "仅在用户已核对执行任务确实开始后 恢复投递待核对记录并绑定准确执行会话 不重复创建或发送任务", new { task_id = Text(128), session_id = Text(128), confirmed = new { type = "boolean" } }, new[] { "task_id", "session_id", "confirmed" }),
        Tool("agent_doctor", "只读检查实例 桥接 CLI MCP 与 Skill 不启动模型", new
        {
            instance = new { type = "string", description = "Codex 登记实例 cursor 检查 CLI 与认证 claude 检查 CLI 与网关 dsh 检查桌面认证与工作区 antigravity 检查桌面后台与会话读取 opencode 检查共享服务与凭据 devin 检查 ACP 和 CLI 登录" }
        }, Array.Empty<string>())
    };

    private static object Number(int Minimum) => new { type = "integer", minimum = Minimum };
    private static object Text(int Maximum = 1024) => new { type = "string", minLength = 1, maxLength = Maximum };
    private static object OptionalParameter(string Description) => new { type = new[] { "string", "null" }, maxLength = 1024, description = Description };
    private static object ProgressEntries(string Description) => new { type = "array", items = Text(RelayLimits.MaxEventLength), description = Description };
    private static object Tool(string Name, string Description, object Properties, string[] RequiredList) => new
    {
        name = Name, description = Description,
        inputSchema = new { type = "object", description = "调用方由宿主会话绑定 instance 参数用于指定操作目标", properties = Properties, required = RequiredList, additionalProperties = false }
    };
}
