using System.Text;
using System.Text.Json;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

public sealed record AgentCliInvocation(string Command, Dictionary<string, string> OptionDict, JsonElement Arguments);

public static class AgentCli
{
    public const string Help = """
        AIMoreMoreWork CLI (AIMoreMoreWork.Cli.exe)
        instances
        projects --instance <实例编号|ID|名称>
        sessions --instance <实例> [--project <项目ID|名称|绝对路径>] [--session <对话ID|完整名称>] [--offset 0]
          instance=dsh 读取桌面端工作区与会话 不需要管理器或 Codex 会话身份
        dsh-config [--home <数据目录|auto>] [--server-url <本机服务地址|auto>]
          默认从运行中的桌面进程识别数据目录和端口 支持 DSH_HOME DSH_SERVER_URL 不修改 DSH 本身配置
          显式地址仅支持回环 IP 默认无需填写 路径迁移后可用 auto 恢复发现
        dsh-create --request-id <稳定标识> --title <会话名> [--project <default|工作区ID|名称|绝对路径>]
          默认创建于默认工作区 重试沿用 request-id 已创建的会话不重复创建
        dsh-rename --session-id <会话ID> --title <新名称>
        dsh-send --json-file <UTF-8 JSON文件>
          必需 session_id request_id message 沿用桌面模型 只发送一次 返回受理状态
        dsh-reply --session-id <会话ID> --request-id <原请求标识>
          按持久事件读取指定请求回复 对应轮次结束才返回 completed=true 不启动模型
        start --json-file <UTF-8 JSON文件>
          必需 request_id instance title instructions acceptance workspace
          Codex 未传 project 时可用 cwd 选择本地目录 命中已登记项目则关联项目 两项均省略可新建独立会话
          instance=cursor 使用 Cursor CLI 新建必须提供 cwd 绝对目录 不使用 project
          instance=claude 使用 Claude Code CLI 和当前 Claude Desktop 网关 新建提供 cwd 可用 model 指定模型 worker_limits 全零 自动回传
          instance=dsh 使用正在运行的 DSH 桌面服务 project 选择工作区 省略时新建于默认工作区
          instance=opencode|devin 用 cwd 指定新会话目录，或用 session 复用原生 ID，worker_limits 全零，自动回传
          instance=antigravity 使用运行中的 Antigravity App 新建可选 cwd 复用沿用原工作区 worker_limits 全零 自动回传
          DSH 沿用桌面模型 worker_limits 必须全零 管理器自动读取并回传结果 不需要操作窗口
          Cursor 可选 model cursor_cli_path 已有会话不能更换目录 CLI 或模型
          Codex 新建与复用可选 model 空值沿用会话或实例配置 模型由目标 Codex 校验
          Codex 可选 thinking=none|minimal|low|medium|high|xhigh|max|ultra 其他执行端忽略 thinking 并返回 warnings
          Cursor 只执行当前任务 worker_limits 必须为零 默认全部为零
          目标 session 或 create_title 二选一
          已授权自动协作时可用 create_title 自动新建任务所需会话 无需逐次确认
          Codex 目标实例未运行时自动启动并等待桥接就绪 首次使用需完成登录并已有会话上下文
          可选 subagent_max=3 session_max=3 cross_agent_max=3 timeout_minutes=60 下级继承上级预算
          主会话 独立子执行者与联调会话默认各可用 3 个 Subagent 下级继承上级预算 重试保留原值 显式 0 禁用
          额度不要求凑满 每个 Subagent 必须有立即可执行的任务 原生 Subagent 是叶子 禁止递归创建或转派
          Session 与整棵联调树的数量和层级不限制原生 Subagent 额度 仍受宿主工具上限约束
          session_max 与 cross_agent_max 按本次请求校验 不锁定为已有任务的值 下级仍受上级预算约束
          timeout_minutes 范围 0 至 1440 分钟 0 表示无限等待
          worker_limits 可分别指定下级三种协作上限 Codex 默认继承本层 四种外部执行端缺省项为零
          tree_session_max=8 max_depth=3 控制整棵树的联调槽位与层数 不含初始主会话
          workspace={access:read_only|write,write_paths:[绝对路径]} 声明写入范围
          review_mode 可选 caller_subagent|worker_self|caller_direct 缺省时写入用 caller_subagent 只读用 caller_direct
          worker_self 仅 Codex 且 worker_limits.subagent_max 至少为 1 重试有效模式须一致
        report --json-file <UTF-8 JSON文件>
          必需 task_id outcome(completed|needs_decision|failed) summary artifacts(绝对路径数组) 可选 review={passed,feedback}
        status --task-id <任务ID>
          返回 review_mode 与审核回执 review
        open --instance <实例> --session-id <会话ID>  自动启动实例并打开原会话 不发送执行消息
        resume --task-id <任务ID>  主会话恢复实例退出后的原任务 不创建新会话
        cleanup --state <interrupted|blocked|finished>
          清理当前主会话名下的联调记录 不删除 Codex 对话或项目文件
          interrupted=实例退出后阻塞 blocked=所有阻塞 finished=已验收或已撤销
          清理未结束记录会中断其下级联调 Cursor CLI 会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 模型或脚本需另行停止
        cancel --task-id <任务ID>  中断联调 Cursor CLI 及其子进程会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 模型或脚本需另行停止
        accept --task-id <任务ID>
        progress --json-file <UTF-8 JSON文件>  task_id stage(started|progress|blocked) now/done/left/files 或 message
        tree --task-id <任务ID> [--offset 0]
        retry-return --task-id <任务ID> --confirmed true
        inbox [--after <上一页的 next_after>]  列出本主会话待处理回传 正文用 status --task-id 查看
        wait --task-ids <任务ID逗号列表> [--timeout-minutes 0]
          阻塞到任一任务回报 阻塞或结束后输出其状态并退出 0 表示不限时 超时输出 timed_out=true
          ready 每项提供审核模式 审核回执与对应的处理指引
          Claude Code 主会话派发后用 Bash run_in_background 运行 退出即唤醒会话 无需轮询
        reconcile --task-id <任务ID> --session-id <已核对的会话ID> --confirmed true
        doctor [--instance <实例>]  无需会话身份 不启动模型
        session-doctor --session <工作台席位ID|原会话ID|完整名称> [--project <工作区ID|完整名称>]
          只读排查工作台已有工具记录和失败回执
        install --instance <实例> [--skill <Skill目录>]
          CLI 与实例管理器放在同一目录 目录迁移后重新运行 install 更新 Skill 与 MCP 路径
          instance=dsh 自动写入 DSH profile MCP、调用方上下文插件与 Skill
        compat-install --instance <实例>  安装 OpenCode Go 联调输入适配 保留模型与密钥 重新加载目标实例后生效
        compat-remove --instance <实例>  恢复原服务商地址 保留其余配置 重新加载目标实例后生效
        library-skills [--source primary|library]  列出主实例或维护源库的 Skill
        library-config [--repository <CLI定位目录>] [--skill-source <技能源目录>] [--rule-source <规则MD>] [--excluded <name逗号列表|none>]
          无参数查看本机配置 默认不排除任何 Skill 不限制技能名称或数量
        library-scan-rules  扫描各 Agent 的全局规则位置 无需启动管理器
        library-scan-skills  扫描各 Agent 的 Skill 目录
        library-preview-agent-skills --agent <cursor|dsh|shared|claude|antigravity> [--source primary|library] --plan-file <绝对路径>
          预览向其他 Agent 分发相同技能包 要求小写连字符标识 原内容先备份 保留第三方技能
          shared 对应 ~/.agents/skills 由 Cursor 与 DSH 共同发现 DSH_HOME 与 DSH_AGENTS_HOME 可覆盖默认目录
        library-preview-skills --instance <目标实例> [--source primary|library] --plan-file <绝对路径>
          source 默认 primary 使用 library 可将维护源库完整安装到主实例
        library-preview-import --skill <包含SKILL.md的目录> --plan-file <绝对路径>
          导入任意 Skill 到已配置维护源库 保留其他包
        library-preview-rules --agents <codex,Cursor,Claude Code等扫描名称> [--source <规则源MD>] --plan-file <绝对路径>
          codex 表示所有已注册 Codex 实例 预览返回原文与新内容
        library-apply --plan-file <预览JSON绝对路径>
          先阅读预览再执行 应用前重新核对指纹 变更先备份 非主目标实例需退出
        library-sync-all [--source primary|library] [--scope codex|all]
          同步已配置规则与所选技能 默认 primary 和 all 含已注册 Codex 及已安装的受支持 Agent
          写入前预检所有目标 先备份同名技能和规则 保留目标独有技能 结果与备份路径写 stdout 任一失败退出 1
        formation <action>  管理编队 执行 formation help 查看用法
        mcp [--instance <实例ID>] [--caller-thread <会话ID>]
        自动识别 CODEX_HOME/CODEX_THREAD_ID ANTIGRAVITY_CONVERSATION_ID CLAUDE_CODE_SESSION_ID 显式参数优先
        外部端使用 --caller-instance <antigravity|dsh|claude|cursor> --caller-thread <真实会话ID>
        Codex 显式调用可使用 --caller-instance <登记实例> --caller-thread <真实会话ID>
        Codex Antigravity DSH 支持主动通知 Claude 与 Cursor 用 wait 等待回传 再用 status accept
        MCP 从启动参数 --caller-thread 宿主会话元数据或执行端环境变量绑定会话
        stdout 返回 JSON 失败退出码 1 详情写 stderr
        """;

    #region Execution
    public static async Task<int> RunAsync(string[] ArgumentList, Stream Input, Stream Output, TextWriter Error, string ExecutablePath, CancellationToken Cancellation, string? PipeName = null, Func<ManagerSettings>? LoadSettings = null, string? OutboxRoot = null, Func<ManagerSettings, string, string, LibrarySyncResult>? SyncLibrary = null)
    {
        if (FormationCli.IsCommand(ArgumentList)) return await FormationCli.RunAsync(ArgumentList, Output, Error, Cancellation, PipeName, LoadSettings);
        using var Writer = new StreamWriter(Output, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        try
        {
            if (ArgumentList.Length == 3 && ArgumentList[0] == "compat-server" && ArgumentList[1] == "--profile")
            {
                await ResponsesCompatServer.RunProfileAsync(ArgumentList[2], Cancellation);
                return 0;
            }
            var Call = Parse(ArgumentList);
            if (Call.Command == "help") { await Writer.WriteLineAsync(Help); return 0; }
            if (Call.Command == "session-doctor")
            {
                var Report = WorkbenchSessionDiagnostics.Read(Required(Call, "session"), Call.OptionDict.GetValueOrDefault("project"));
                await Writer.WriteLineAsync(JsonSerializer.Serialize(Report, WorkbenchWireJson.Options));
                return 0;
            }
            var Settings = (LoadSettings ?? SettingsStore.Load)();
            if (Call.Command.StartsWith("dsh-", StringComparison.Ordinal))
            {
                await Writer.WriteLineAsync(JsonSerializer.Serialize(await DshCli.ExecuteAsync(Call, Settings, Cancellation)));
                return 0;
            }
            if (Call.Command is "projects" or "sessions" && Call.OptionDict.GetValueOrDefault("instance") == DshRelayRunner.InstanceId)
            {
                await Writer.WriteLineAsync(JsonSerializer.Serialize(await DshCli.QueryAsync(Call.Command, Settings.Dsh, Call.Arguments, Cancellation)));
                return 0;
            }
            if (Call.Command is "projects" or "sessions" && Call.OptionDict.GetValueOrDefault("instance") is { } local && LocalAgentRelay.IsWorker(local))
            {
                await Writer.WriteLineAsync(JsonSerializer.Serialize(await AgentManagementService.QueryLocalAgentAsync(Call.Command, local, Settings, Call.Arguments, Cancellation)));
                return 0;
            }
            if (Call.Command.StartsWith("library-", StringComparison.Ordinal))
            {
                var LibraryResult = LibraryCli.Execute(Call, Settings, SyncLibrary);
                await Writer.WriteLineAsync(JsonSerializer.Serialize(LibraryResult));
                return LibraryResult is LibrarySyncResult { Succeeded: false } ? 1 : 0;
            }
            if (Call.Command is "compat-install" or "compat-remove")
            {
                var Instance = AgentManagementService.ResolveInstance(Settings, Required(Call, "instance"));
                if (Call.Command == "compat-install")
                {
                    var Profile = ResponsesCompatProfile.Install(Instance, ExecutablePath);
                    await Writer.WriteLineAsync(JsonSerializer.Serialize(new { installed = true, instance_id = Instance.Id, provider = Profile.Provider, local_url = Profile.LocalUrl, upstream_url = Profile.UpstreamUrl, backup = Profile.BackupPath, reload = "重新加载目标实例后生效 不修改会话历史" }));
                }
                else
                {
                    ResponsesCompatProfile.Remove(Instance);
                    await Writer.WriteLineAsync(JsonSerializer.Serialize(new { removed = true, instance_id = Instance.Id, reload = "重新加载目标实例后生效" }));
                }
                return 0;
            }
            if (Call.Command == "mcp")
            {
                string? Selector = Call.OptionDict.GetValueOrDefault("caller-instance") ?? Call.OptionDict.GetValueOrDefault("instance");
                string? BoundThreadId = Call.OptionDict.GetValueOrDefault("caller-thread");
                if (Selector is null) Selector = ResolveCaller(Settings, null, BoundThreadId, Environment.GetEnvironmentVariable).InstanceId;
                var Instance = RelaySessionIdentity.ResolveProfile(Settings, Selector);
                if (!RelaySessionIdentity.IsExternal(Instance.Id)) ResponsesCompatProfile.EnsureRunning(Instance, ExecutablePath);
                await RelayMcp.RunAsync(Instance.Id, Input, Output, Cancellation, PipeName, OutboxRoot, BoundThreadId);
                return 0;
            }
            if (Call.Command == "install")
            {
                string selector = Required(Call, "instance");
                if (selector == DshRelayRunner.InstanceId)
                {
                    await Writer.WriteLineAsync(JsonSerializer.Serialize(DshIntegrationInstaller.Install(Settings, ExecutablePath, Call.OptionDict.GetValueOrDefault("skill"))));
                    return 0;
                }
                var Instance = AgentManagementService.ResolveInstance(Settings, selector);
                await Writer.WriteLineAsync(JsonSerializer.Serialize(AgentCliDeployment.Install(Instance, ExecutablePath, Call.OptionDict.GetValueOrDefault("skill"))));
                return 0;
            }
            if (Call.Command == "doctor")
            {
                var Report = await AgentDoctor.RunAsync(Settings, ExecutablePath, Call.OptionDict.GetValueOrDefault("instance"), Cancellation);
                if (Report.InstanceId is DshRelayRunner.InstanceId or AntigravityRelayRunner.InstanceId || LocalAgentRelay.IsWorker(Report.InstanceId)) { await Writer.WriteLineAsync(JsonSerializer.Serialize(Report)); return Report.Healthy ? 0 : 1; }
                try
                {
                    await RelayHost.RequestAsync(new(Report.InstanceId is CursorRelayRunner.InstanceId or ClaudeRelayRunner.InstanceId ? Settings.SelectedId : Report.InstanceId, "", "agent_ping", JsonSerializer.SerializeToElement(new { })), Cancellation, PipeName);
                    Report.CheckList.Add(new("管理器服务", true, "已连接"));
                }
                catch (Exception Failure) when (Failure is IOException or TimeoutException or OperationCanceledException ||
                    Failure is RelayRequestException { Kind: RelayRequestException.ManagerUnavailable or RelayRequestException.QueryFailed })
                {
                    Report.CheckList.Add(new("管理器服务", false, Failure.Message));
                }
                await Writer.WriteLineAsync(JsonSerializer.Serialize(Report));
                return Report.Healthy ? 0 : 1;
            }
            var (CallerId, ThreadId) = ResolveCaller(Settings, Call.OptionDict.GetValueOrDefault("caller-instance"),
                Call.OptionDict.GetValueOrDefault("caller-thread"), Environment.GetEnvironmentVariable);
            if (Call.Command == "wait")
            {
                await Writer.WriteLineAsync(JsonSerializer.Serialize(await WaitAsync(Call, CallerId, ThreadId, PipeName, Cancellation)));
                return 0;
            }
            string Command = Call.Command switch
            {
                "instances" => "agent_instances", "projects" => "agent_projects", "sessions" => "agent_sessions", "start" => "agent_start",
                "report" => "relay_report", "status" => "agent_task", "inbox" => "agent_inbox", "cancel" => "agent_cancel", "accept" => "relay_accept",
                "progress" => "relay_progress", "tree" => "agent_tree", "retry-return" => "agent_retry_return", "reconcile" => "agent_reconcile", "open" => "agent_open", "resume" => "agent_resume", "cleanup" => "agent_cleanup",
                _ => throw new InvalidOperationException("未知命令 " + Call.Command)
            };
            var Request = new RelayRequest(CallerId, ThreadId, Command, Call.Arguments);
            var Result = Command == "relay_report" ? await RelayOutbox.DeliverAsync(Request, Cancellation, PipeName, OutboxRoot) : await RelayHost.RequestAsync(Request, Cancellation, PipeName);
            await Writer.WriteLineAsync(Result.GetRawText());
            return 0;
        }
        catch (RelayRequestException Failure)
        {
            await Error.WriteLineAsync(JsonSerializer.Serialize(Failure.ErrorPayload()));
            return 1;
        }
        catch (Exception Failure)
        {
            await Error.WriteLineAsync(JsonSerializer.Serialize(new { error = Failure.Message }));
            return 1;
        }
    }
    #endregion

    #region Caller identity
    internal static RelaySessionIdentity ResolveCaller(ManagerSettings Settings, string? CallerSelector, string? ThreadId,
        Func<string, string?> ReadEnvironment)
    {
        if (CallerSelector is null)
        {
            var ExternalList = new[] { AntigravityRelayRunner.InstanceId, ClaudeRelayRunner.InstanceId }
                .Where(InstanceId => ReadEnvironmentThread(InstanceId, ReadEnvironment) is not null).ToList();
            if (ExternalList.Count > 1) throw new InvalidOperationException("检测到多个调用端会话环境 请提供 --caller-instance");
            CallerSelector = ExternalList.SingleOrDefault();
        }

        InstanceProfile Caller;
        string? CodexHome = ReadEnvironment("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(CodexHome))
            CodexHome = ReadEnvironmentThread("", ReadEnvironment) is null ? null : ManagerPaths.DefaultHome;
        if (CallerSelector is not null) Caller = RelaySessionIdentity.ResolveProfile(Settings, CallerSelector);
        else
        {
            if (string.IsNullOrWhiteSpace(CodexHome)) throw new InvalidOperationException("无法识别调用端 请提供 --caller-instance 与 --caller-thread");
            var MatchList = Settings.InstanceList.Where(Item => ManagerPaths.Same(Item.HomePath, CodexHome)).ToList();
            if (MatchList.Count != 1) throw new InvalidOperationException("无法唯一确定调用方实例 请提供 --caller-instance");
            Caller = MatchList[0];
        }

        if (ThreadId is null && (RelaySessionIdentity.IsExternal(Caller.Id) || CodexHome is not null && ManagerPaths.Same(Caller.HomePath, CodexHome)))
            ThreadId = ReadEnvironmentThread(Caller.Id, ReadEnvironment);
        if (ThreadId is null && Caller.Id == DshRelayRunner.InstanceId)
            ThreadId = DshCallerContext.ReadCurrentThread(Settings, ReadEnvironment);
        return new(Caller.Id, ThreadId ?? throw new InvalidOperationException("调用方未绑定当前会话 请提供 --caller-thread 或使用当前会话环境"));
    }

    internal static string? ReadEnvironmentThread(string InstanceId, Func<string, string?> ReadEnvironment)
    {
        string? Name = InstanceId switch
        {
            AntigravityRelayRunner.InstanceId => "ANTIGRAVITY_CONVERSATION_ID",
            ClaudeRelayRunner.InstanceId => "CLAUDE_CODE_SESSION_ID",
            DshRelayRunner.InstanceId or CursorRelayRunner.InstanceId => null,
            _ => "CODEX_THREAD_ID"
        };
        string? ThreadId = Name is null ? null : ReadEnvironment(Name);
        return string.IsNullOrWhiteSpace(ThreadId) ? null : ThreadId;
    }
    #endregion

    #region Waiting
    private static readonly TimeSpan WaitPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 为拉取型主会话阻塞等待下级任务离开执行状态
    /// 只读取任务记录 不改变任务状态 管理器离线时直接抛出
    /// </summary>
    private static async Task<object> WaitAsync(AgentCliInvocation Call, string CallerId, string ThreadId, string? PipeName, CancellationToken Cancellation)
    {
        var TaskIdList = Required(Call, "task-ids").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        if (TaskIdList.Count == 0 || TaskIdList.Count > RelayLimits.PageSize) throw new InvalidOperationException("task-ids 须包含 1 至 " + RelayLimits.PageSize + " 个任务 ID");
        int timeoutMinutes = Call.OptionDict.TryGetValue("timeout-minutes", out string? TimeoutText) ? int.Parse(TimeoutText) : 0;
        if (timeoutMinutes is < 0 or > 1440) throw new InvalidOperationException("timeout-minutes 范围 0 至 1440");
        DateTimeOffset? Deadline = timeoutMinutes == 0 ? null : DateTimeOffset.UtcNow.AddMinutes(timeoutMinutes);
        var AcceptableStateHashList = new HashSet<string>
        {
            RelayLimits.StateText(eRelayState.Returning), RelayLimits.StateText(eRelayState.Returned),
            RelayLimits.StateText(eRelayState.ReturnUncertain), RelayLimits.StateText(eRelayState.PendingPull)
        };
        while (true)
        {
            var ReadyList = new List<object>();
            var WaitingList = new List<string>();
            foreach (string TaskId in TaskIdList)
            {
                var Record = await RelayHost.RequestAsync(new(CallerId, ThreadId, "agent_task", JsonSerializer.SerializeToElement(new { task_id = TaskId })), Cancellation, PipeName);
                if (!IsWaitReady(Record)) { WaitingList.Add(TaskId); continue; }
                string state = Record.GetProperty("state").GetString()!;
                string? outcome = Record.GetProperty("outcome").GetString();
                string reviewMode = Record.TryGetProperty("review_mode", out var Mode) ? Mode.GetString()!
                    : RelayReviewPolicy.Resolve(null, Record.GetProperty("workspace").GetProperty("access").GetString());
                JsonElement? Review = Record.TryGetProperty("review", out var Value) ? Value : null;
                bool passed = Review is JsonElement Verdict && Verdict.ValueKind == JsonValueKind.Object && Verdict.GetProperty("passed").GetBoolean();
                string instruction = "用 status 读取完整结果";
                if (outcome == "completed" && AcceptableStateHashList.Contains(state))
                    instruction += " " + RelayReviewPolicy.Instruction(reviewMode, passed);
                ReadyList.Add(new
                {
                    task_id = TaskId, title = Record.GetProperty("title").GetString(), state, display_state = Record.GetProperty("display_state").GetString(),
                    outcome, summary = RelayLimits.Excerpt(Record.GetProperty("summary").GetString()!, 640),
                    artifact_count = Record.GetProperty("artifacts").GetArrayLength(), progress = Record.GetProperty("progress").GetString(),
                    review_mode = reviewMode, review = Review, instruction
                });
            }
            if (ReadyList.Count != 0) return new { timed_out = false, ready = ReadyList, waiting = WaitingList, instruction = "按 ready 各项的指引处理 仍在 waiting 的任务可重新运行 wait" };
            if (Deadline is { } Limit && DateTimeOffset.UtcNow >= Limit) return new { timed_out = true, ready = ReadyList, waiting = WaitingList, instruction = "任务仍在执行 需要继续等待时重新运行 wait" };
            await Task.Delay(WaitPollInterval, Cancellation);
        }
    }

    internal static bool IsWaitReady(JsonElement Record)
    {
        if (!string.IsNullOrEmpty(Record.GetProperty("outcome").GetString()) || Record.GetProperty("progress_stage").GetString() == "blocked") return true;
        string? State = Record.GetProperty("state").GetString();
        return State != RelayLimits.StateText(eRelayState.Sending) && State != RelayLimits.StateText(eRelayState.Running) &&
            State != RelayLimits.StateText(eRelayState.Recovering);
    }
    #endregion

    #region Arguments
    public static AgentCliInvocation Parse(string[] ArgumentList)
    {
        string Command = ArgumentList.Length == 0 ? "help" : ArgumentList[0];
        if (Command is "--help" or "-h") Command = "help";
        string[] AllowedList = Command switch
        {
            "help" or "instances" => Array.Empty<string>(),
            "projects" => new[] { "instance" },
            "sessions" => new[] { "instance", "project", "cwd", "session", "offset" },
            "start" or "report" => new[] { "json-file" },
            "dsh-send" => new[] { "json-file" },
            "dsh-config" => new[] { "home", "server-url" },
            "dsh-create" => new[] { "request-id", "title", "project" },
            "dsh-rename" => new[] { "session-id", "title" },
            "dsh-reply" => new[] { "session-id", "request-id" },
            "progress" => new[] { "json-file" },
            "doctor" => new[] { "instance" },
            "session-doctor" => new[] { "session", "project" },
            "tree" => new[] { "task-id", "offset" },
            "inbox" => new[] { "after" },
            "wait" => new[] { "task-ids", "timeout-minutes" },
            "retry-return" => new[] { "task-id", "confirmed" },
            "reconcile" => new[] { "task-id", "session-id", "confirmed" },
            "open" => new[] { "instance", "session-id" },
            "cleanup" => new[] { "state" },
            "status" or "cancel" or "accept" or "resume" => new[] { "task-id" },
            "install" => new[] { "instance", "skill" },
            "compat-install" or "compat-remove" => new[] { "instance" },
            "mcp" => new[] { "instance" },
            "library-skills" => new[] { "source" },
            "library-preview-agent-skills" => new[] { "agent", "source", "plan-file" },
            "library-config" => new[] { "repository", "skill-source", "rule-source", "excluded" },
            "library-preview-import" => new[] { "skill", "plan-file" },
            "library-scan-rules" or "library-scan-skills" => Array.Empty<string>(),
            "library-sync-all" => new[] { "source", "scope" },
            "library-preview-skills" => new[] { "instance", "source", "plan-file" },
            "library-preview-rules" => new[] { "agents", "source", "plan-file" },
            "library-apply" => new[] { "plan-file" },
            _ => throw new InvalidOperationException("未知命令 " + Command + " 请执行 help")
        };
        var OptionDict = new Dictionary<string, string>();
        for (int Index = 1; Index < ArgumentList.Length; Index += 2)
        {
            string Key = ArgumentList[Index];
            if (!Key.StartsWith("--", StringComparison.Ordinal) || Index + 1 >= ArgumentList.Length) throw new InvalidOperationException("参数必须使用 --名称 值 " + Key);
            Key = Key[2..];
            if (!AllowedList.Contains(Key) && Key is not ("caller-instance" or "caller-thread")) throw new InvalidOperationException("此命令不支持参数 " + Key);
            if (!OptionDict.TryAdd(Key, ArgumentList[Index + 1]) || string.IsNullOrWhiteSpace(ArgumentList[Index + 1])) throw new InvalidOperationException("参数重复或为空 " + Key);
        }
        if (Command is "start" or "report" or "progress" or "dsh-send")
        {
            if (!OptionDict.TryGetValue("json-file", out string? FilePath)) throw new InvalidOperationException("缺少 --json-file");
            if (new FileInfo(FilePath).Length > RelayLimits.MaxFrameBytes / 2) throw new InvalidDataException("请求文件过大");
            using var Document = JsonDocument.Parse(File.ReadAllBytes(FilePath));
            if (Document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("请求必须是 JSON 对象");
            string[] PropertyList = Command switch
            {
                "dsh-send" => new[] { "session_id", "request_id", "message" },
                "start" => new[] { "request_id", "instance", "project", "session", "create_title", "title", "instructions", "acceptance", "session_max", "subagent_max", "cross_agent_max", "worker_limits", "timeout_minutes", "tree_session_max", "max_depth", "workspace", "cwd", "model", "thinking", "cursor_cli_path", "review_mode" },
                "progress" => new[] { "task_id", "stage", "message", "now", "done", "left", "files" },
                _ => new[] { "task_id", "outcome", "summary", "artifacts", "review" }
            };
            var NameHashList = new HashSet<string>();
            foreach (var Property in Document.RootElement.EnumerateObject())
                if (!PropertyList.Contains(Property.Name) || !NameHashList.Add(Property.Name)) throw new InvalidDataException("请求参数未知或重复 " + Property.Name);
            return new(Command, OptionDict, Document.RootElement.Clone());
        }
        var Arguments = new Dictionary<string, object>();
        foreach (var Pair in OptionDict)
        {
            if (Pair.Key.StartsWith("caller-", StringComparison.Ordinal)) continue;
            Arguments[Pair.Key.Replace('-', '_')] = Pair.Key switch { "offset" => int.Parse(Pair.Value), "confirmed" => bool.Parse(Pair.Value), _ => Pair.Value };
        }
        return new(Command, OptionDict, JsonSerializer.SerializeToElement(Arguments));
    }

    private static string Required(AgentCliInvocation Call, string Name) => Call.OptionDict.GetValueOrDefault(Name) ?? throw new InvalidOperationException("缺少 --" + Name);
    #endregion
}
