namespace CodexInstanceManager;

public enum eRelayState
{
    Sending, Running, Returning, Returned, Accepted, DispatchUncertain, ReturnUncertain, Cancelled, TimedOut, Interrupted, Recovering, PendingPull
}

public enum eRelayBoardView { All, Current, Blocked, History }

public sealed class RelayChannel
{
    public InstanceProfile MainInstance { get; set; } = new();
    public InstanceProfile WorkerInstance { get; set; } = new();
    public string MainThreadId { get; set; } = "";
    public string MainTitle { get; set; } = "";
    public string WorkerThreadId { get; set; } = "";
    public string WorkerTitle { get; set; } = "";
    /// <summary>等待执行回报的分钟数 零表示无限等待</summary>
    public int TimeoutMinutes { get; set; } = 60;
    public string CallbackCliPath { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string WorkerModel { get; set; } = "";
    public string WorkerThinking { get; set; } = "";
    /// <summary> 管理器内部编队调度写入的运行 ID </summary>
    [System.Text.Json.Serialization.JsonInclude]
    public string FormationRunId { get; internal set; } = "";
    public string CursorCliPath { get; set; } = "";
    public string DshServerUrl { get; set; } = "";
    public string LocalAgentServer { get; set; } = "";
    public string MainDshServerUrl { get; set; } = "";
    public int AntigravityStepOffset { get; set; }
    public bool AntigravityUsesCli { get; set; }
    public string CreateTitle { get; set; } = "";
    public bool WorkerSessionCreated { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? PreExistingWorkerThreadIdList { get; set; }
    public RelayTreeBudget TreeBudget { get; set; } = new();
}

public sealed class RelayTask
{
    private string? reviewMode;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RequestKey { get; set; } = "";
    public string ParentTaskId { get; set; } = "";
    public RelayChannel Channel { get; set; } = new();
    public string Title { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string Acceptance { get; set; } = "";
    public eRelayState State { get; set; }
    public string Outcome { get; set; } = "";
    public string Result { get; set; } = "";
    public string ReviewMode
    {
        get => RelayReviewPolicy.Resolve(reviewMode, Workspace.Access);
        init => reviewMode = value;
    }
    public RelayReviewReport? Review { get; set; }
    public bool ReturnNotificationQueued { get; set; }
    public bool WorkerOffline { get; set; }
    public List<string> ArtifactList { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<string> EventList { get; set; } = new();
    public int SessionMax { get; set; } = 1;
    public int SubagentMax { get; set; } = RelayLimits.DefaultSubagentMax;
    public int CrossAgentMax { get; set; } = 1;
    public RelayAgentLimits WorkerLimits { get; set; } = new();
    public string TreeRootId { get; set; } = "";
    public int TreeDepth { get; set; } = 1;
    public RelayTreeBudget TreeBudget { get; set; } = new();
    public RelayWorkspace Workspace { get; set; } = new();
    public string ProgressStage { get; set; } = "";
    public string ProgressMessage { get; set; } = "";
    public string ProgressNow { get; set; } = "";
    public List<string> ProgressDoneList { get; set; } = new();
    public List<string> ProgressLeftList { get; set; } = new();
    public List<string> ProgressFileList { get; set; } = new();
    public DateTimeOffset? ProgressAt { get; set; }
    public DateTimeOffset? DeadlineAt { get; set; }
    public int RecoveryCount { get; set; }
}

public sealed class RelayTreeBudget
{
    public int MaxSessions { get; set; } = RelayLimits.DefaultTreeSessionMax;
    public int MaxDepth { get; set; } = RelayLimits.DefaultTreeMaxDepth;
}

public sealed class RelayWorkspace
{
    public string Access { get; set; } = "unspecified";
    public List<string> WritePathList { get; set; } = new();
}

public sealed record RelayReservation(string Id, string ParentTaskId, string TreeRootId, int TreeDepth, RelayTreeBudget Budget, string MainInstanceId, string MainThreadId, string WorkerInstanceId, string WorkerThreadId, RelayWorkspace Workspace);
public sealed record RelayTreeEntry(string Id, string Title, eRelayState State, string Outcome, string ParentTaskId, int ChildCount, string MainName, string WorkerName, string ProgressStage, string ProgressMessage, DateTimeOffset? ProgressAt)
{
    public string MainInstanceId { get; init; } = "";
    public string WorkerInstanceId { get; init; } = "";
    public string MainThreadId { get; init; } = "";
    public string WorkerThreadId { get; init; } = "";
    public string MainTitle { get; init; } = "";
    public string WorkerTitle { get; init; } = "";
    public string MainAgent => MainTitle.Length == 0 ? MainName : MainName + " / " + MainTitle;
    public string WorkerAgent => WorkerTitle.Length == 0 ? WorkerName : WorkerName + " / " + WorkerTitle;
}
public sealed record RelayVisibleRow(RelayTreeEntry Entry, int Depth, bool More = false);

public sealed class RelayAgentLimits
{
    public int SubagentMax { get; set; } = RelayLimits.DefaultSubagentMax;
    public int SessionMax { get; set; } = 1;
    public int CrossAgentMax { get; set; } = 1;
}

public sealed record RelayTaskSummary(string Id, string Title, eRelayState State, DateTimeOffset UpdatedAt, string Outcome);
public sealed record RelaySlot(string MainInstanceId, string MainThreadId, string WorkerInstanceId, string WorkerThreadId, int SessionMax, int CrossAgentMax);
public sealed record RelayThread(string Id, string Title, string Status)
{
    public override string ToString() => Title + "  ·  " + Status;
}

public static class RelayLimits
{
    public const int PageSize = 40;
    /// <summary>原生子代理的默认并发上限</summary>
    public const int DefaultSubagentMax = 3;
    /// <summary> 原生子代理的按需执行与叶子约束 </summary>
    public const string SubagentPolicy = "原生并发受预算与宿主限制 可以不开 不要求凑满 每个 Subagent 必须有立即可执行的具体任务 明确输入 写入范围 产物和验收\n原生 Subagent 为叶子 提示词明确 subagent_max=0 session_max=0 cross_agent_max=0 禁止递归创建 Subagent 或继续委派";
    public const int DefaultTreeSessionMax = 8;
    public const int DefaultTreeMaxDepth = 3;
    public const int MaxTreeDepth = 32;
    public const int MaxTextLength = 16000;
    public const int MaxFrameBytes = 256 * 1024;
    public const int MaxResponseBytes = 4 * 1024 * 1024;
    public const int MaxDesktopFrameBytes = 8 * 1024 * 1024;
    public const int ConnectTimeoutMilliseconds = 4000;
    public const int RequestTimeoutSeconds = 45;
    public const int MaxEventCount = 48;
    public const int MaxEventLength = 2000;
    public const string McpName = "AIMoreMoreWork";
    internal const string LegacyMcpName = "mm_codex_mgr";
    internal static IReadOnlyList<string> CodexThinkingList { get; } = new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };
    public const string DispatchWaitInstruction = "优先处理已到达且当前可核对的回传 继续推进其他已授权且依赖已满足的工作 准备等待前用 agent_inbox 或 CLI inbox 核对一次 当前无可推进事项且仍在等回传时才结束本轮等待事件 不轮询";

    #region 派发与验收
    internal static string WaitInstruction(RelayTask Item)
    {
        var Channel = Item.Channel;
        string instruction = RelayReviewPolicy.Instruction(Item.ReviewMode, Item.Outcome == "completed" && Item.Review?.Passed == true);
        if (!RelaySessionIdentity.PullsResults(Channel.MainInstance.Id)) return DispatchWaitInstruction + "。收到完成回报后 " + instruction;
        string Cli = Channel.CallbackCliPath.Length == 0 ? AgentCliDeployment.LoadPath() : Channel.CallbackCliPath;
        return $"管理器无法主动唤醒本会话 派发后立即在后台运行 CLI {Cli} 参数 wait --task-ids {Item.Id}{RelayCoordinator.RelayCallerFlags(Channel.MainInstance.Id, Channel.MainThreadId)} "
            + "Claude Code 用 Bash 的 run_in_background 运行 多任务用逗号分隔。就绪后读 status，对 waiting 继续 wait。收到完成回报后 " + instruction;
    }
    #endregion

    public static string Excerpt(string Value, int Length)
    {
        if (Value.Length <= Length) return Value;
        if (char.IsHighSurrogate(Value[Length - 1]) && char.IsLowSurrogate(Value[Length])) Length--;
        return Value[..Length] + "…";
    }
    public static string Root => Path.Combine(ManagerPaths.Root, "relay");
    public static string PipeName => "MmCodexMgr-Relay-" + Environment.UserName;

    public static string StateText(eRelayState State) => State switch
    {
        eRelayState.Sending => "正在派发", eRelayState.Running => "执行中",
        eRelayState.Returning => "正在回传", eRelayState.Returned => "已回传 待主会话处理",
        eRelayState.Accepted => "验收通过", eRelayState.DispatchUncertain => "派发待核对",
        eRelayState.ReturnUncertain => "回传待核对", eRelayState.PendingPull => "待主会话拉取", eRelayState.Cancelled => "已撤销",
        eRelayState.TimedOut => "已超时", eRelayState.Interrupted => "执行恢复已阻塞", eRelayState.Recovering => "正在恢复原会话", _ => throw new ArgumentOutOfRangeException(nameof(State))
    };

    public static string OutcomeText(string Outcome) => Outcome switch
    {
        "" => "尚未回报", "completed" => "执行完成 待验证", "needs_decision" => "需要主会话判断", "failed" => "执行失败",
        _ => throw new InvalidDataException("未知回报类型 " + Outcome)
    };

    public static string DisplayStateText(eRelayState State, string Outcome) => State switch
    {
        eRelayState.Sending => "未开始",
        eRelayState.Running => "子Agent正在执行",
        eRelayState.Recovering => "正在恢复",
        eRelayState.Returning or eRelayState.Returned => Outcome == "completed" ? "主Agent正在执行" : "已阻塞",
        eRelayState.PendingPull => "待主会话拉取",
        eRelayState.Accepted or eRelayState.Cancelled => "已结束",
        eRelayState.DispatchUncertain or eRelayState.ReturnUncertain or eRelayState.TimedOut or eRelayState.Interrupted => "已阻塞",
        _ => throw new ArgumentOutOfRangeException(nameof(State))
    };

    public static bool IsBlocked(eRelayState State, string Outcome, string Stage) => State switch
    {
        eRelayState.Running => Stage == "blocked",
        eRelayState.Returning or eRelayState.Returned or eRelayState.PendingPull => Outcome != "completed",
        eRelayState.DispatchUncertain or eRelayState.ReturnUncertain or eRelayState.TimedOut or eRelayState.Interrupted => true,
        _ => false
    };

    public static string ProgressStateText(eRelayState State, string Outcome, string Stage) => IsBlocked(State, Outcome, Stage)
        ? "已阻塞"
        : State == eRelayState.Running ? Stage.Length == 0 ? "未开始" : "子Agent正在执行" : DisplayStateText(State, Outcome);

    public static string StageText(string Stage) => Stage switch { "" => "等待执行方确认开始", "started" => "已确认开始", "progress" => "阶段进展", "blocked" => "执行方报告阻塞", _ => throw new InvalidDataException("未知进度阶段 " + Stage) };
    public static string WorkspaceText(string Access) => Access switch { "unspecified" => "未声明 当前任务未校验写入冲突", "read_only" => "只读", "write" => "限定范围写入", _ => throw new InvalidDataException("未知工作区类型 " + Access) };
}
