using System.Text.Json;

namespace CodexInstanceManager;

public sealed partial class RelayCoordinator : IDisposable
{
    private readonly RelayStore Store;
    private readonly IRelayBridge Bridge;
    private readonly SemaphoreSlim Gate = new(1, 1);
    private readonly SemaphoreSlim CodexNotificationGate = new(1, 1);
    private readonly CancellationTokenSource Lifetime = new();
    private sealed record PendingFailureNotification(string TaskId, eRelayState State, int RecoveryCount, string Reason);
    private readonly Dictionary<string, System.Threading.Timer> DeadlineDict = new();
    private readonly Dictionary<string, PendingFailureNotification> PendingFailureDict = new(StringComparer.Ordinal);
    private readonly object DeadlineGate = new();
    public event Action? Changed;
    public RelayChannel? Channel { get; private set; }
    public CursorRelayRunner? Cursor { get; }
    public DshRelayRunner? Dsh { get; }
    public AntigravityRelayRunner? Antigravity { get; }
    public ClaudeRelayRunner? Claude { get; }
    internal IRelayCallerDesktop CallerDesktop { get; }
    internal LocalAgentRelay? LocalAgents { get; }

    #region Lifecycle
    public RelayCoordinator(RelayStore Store, IRelayBridge Bridge, CursorRelayRunner? Cursor = null, DshRelayRunner? Dsh = null, ClaudeRelayRunner? Claude = null, AntigravityRelayRunner? Antigravity = null, IRelayCallerDesktop? CallerDesktop = null, bool EnableLocalAgents = false)
    {
        this.Store = Store;
        this.Bridge = Bridge;
        this.Cursor = Cursor;
        this.Dsh = Dsh;
        this.Antigravity = Antigravity;
        this.CallerDesktop = CallerDesktop ?? new RelayCallerDesktop();
        this.Claude = Claude;
        LocalAgents = EnableLocalAgents ? new() : null;
        if (Bridge is IRelayProcessEvents Events) Events.InstanceExited += OnInstanceExited;
        Workbench.WorkbenchLeaseRegistry.RegisterRelayStore(Store);
        Workbench.WorkbenchLeaseRegistry.LeaseReleased += OnWorkbenchLeaseReleased;
        Channel = Store.LoadChannel();
        foreach (string Id in Store.PendingIds())
        {
            var Item = Store.Get(Id);
            if (Item.State == eRelayState.Returning && Item.ReturnNotificationQueued) continue;
            if (Item.State == eRelayState.Running && Item.Channel.WorkerInstance.Id == CursorRelayRunner.InstanceId) Change(Item, eRelayState.Interrupted, "管理器重启 Cursor 原执行进程未确认 请核对产物后 resume 原任务 不自动重复执行");
            else if (Item.State == eRelayState.Running && Item.Channel.WorkerInstance.Id == DshRelayRunner.InstanceId) Change(Item, eRelayState.Interrupted, "管理器重启 DSH 会话保留 使用 resume 仅恢复原请求监测 不自动重复发送");
            else if (Item.State == eRelayState.Running && Item.Channel.WorkerInstance.Id == AntigravityRelayRunner.InstanceId)
                Change(Item, eRelayState.Interrupted, "管理器重启 请使用 resume 恢复 Antigravity 原轮次监测");
            else if (Item.State == eRelayState.Running && Item.Channel.WorkerInstance.Id == ClaudeRelayRunner.InstanceId)
            {
                if (Claude?.HasPendingReport(Item) == true) Change(Item, eRelayState.DispatchUncertain, "管理器重启 等待 Claude Code 本地回报补录");
                else Change(Item, eRelayState.Interrupted, "管理器重启 Claude Code 原进程已停止 可核对原会话后续跑");
            }
            else if (Item.State == eRelayState.Running && LocalAgentRelay.IsWorker(Item.Channel.WorkerInstance.Id))
                Change(Item, eRelayState.Interrupted, "管理器重启 原生轮次结果待核对");
            else if (Item.State == eRelayState.Running) { ArmDeadline(Item); _ = WatchWorkerAsync(Item); }
            else if (Item.State == eRelayState.Recovering) Change(Item, eRelayState.Interrupted, "管理器在恢复准备期间退出 尚未投递续跑消息 可使用 resume 继续");
            else Change(Item, Item.State == eRelayState.Sending ? eRelayState.DispatchUncertain : eRelayState.ReturnUncertain, "管理器在投递期间退出 请核对目标会话后处理");
        }
    }

    public async Task ConfigureAsync(RelayChannel Value)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            if (Value.FormationRunId.Length != 0) throw new InvalidOperationException("普通联调通道不能保存编队标识");
            if (Store.HasBlockingTask()) throw new InvalidOperationException("请先结束或核对当前联调任务 再调整通道");
            if (Value.MainInstance.Id == Value.WorkerInstance.Id && Value.MainThreadId == Value.WorkerThreadId) throw new InvalidOperationException("主会话与执行会话不能是同一会话");
            ValidateText(Value.MainThreadId, "主会话 ID", 128);
            ValidateText(Value.WorkerThreadId, "执行会话 ID", 128);
            if (Value.TimeoutMinutes is < 0 or > 1440) throw new InvalidOperationException("超时范围为 0 至 1440 分钟 0 表示无限等待");
            Store.SaveChannel(Value);
            Channel = Value;
            Changed?.Invoke();
        }
        finally { Gate.Release(); }
    }

    internal void BeginShutdown() => Lifetime.Cancel();

    public void Dispose()
    {
        BeginShutdown();
        Cursor?.Dispose();
        Dsh?.Dispose();
        Claude?.Dispose();
        LocalAgents?.Dispose();
        if (Bridge is IRelayProcessEvents Events) Events.InstanceExited -= OnInstanceExited;
        Workbench.WorkbenchLeaseRegistry.LeaseReleased -= OnWorkbenchLeaseReleased;
        Workbench.WorkbenchLeaseRegistry.UnregisterRelayStore(Store);
        lock (DeadlineGate)
        {
            foreach (var Timer in DeadlineDict.Values) Timer.Dispose();
            DeadlineDict.Clear();
        }
    }
    #endregion

    #region Commands
    public async Task<RelayTask> DispatchAsync(string InstanceId, string ThreadId, string RequestKey, string Title, string Instructions, string Acceptance, RelayChannel? Route = null, int SessionMax = 1, int SubagentMax = RelayLimits.DefaultSubagentMax, Func<RelayTask, Task<RelayThread>>? CreateAsync = null, int CrossAgentMax = 1, RelayAgentLimits? WorkerLimits = null, RelayTreeBudget? TreeBudget = null, RelayWorkspace? Workspace = null, DshConnection? ResolvedDsh = null, string? ReviewMode = null, ManagerSettings? LocalAgentSettings = null)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var Current = Route ?? Channel ?? throw new InvalidOperationException("未配置旧式联调通道 请使用 agent_start 或 AIMoreMoreWork.Cli.exe start 指定执行实例与会话");
            if (Route is null)
            {
                if (Current.FormationRunId.Length != 0) throw new InvalidOperationException("普通联调通道不能借用编队标识");
                TreeBudget ??= Current.TreeBudget;
            }
            WorkerLimits ??= new() { SubagentMax = SubagentMax, SessionMax = SessionMax, CrossAgentMax = CrossAgentMax };
            RequireCaller(Current.MainInstance.Id, Current.MainThreadId, InstanceId, ThreadId);
            ValidateText(RequestKey, "请求标识", 256);
            var Existing = Store.FindRequest(RequestKey);
            string mode = RelayReviewPolicy.Resolve(ReviewMode, Workspace?.Access ?? Existing?.Workspace.Access);
            RelayReviewPolicy.ValidateWorker(mode, Current.WorkerInstance.Id, WorkerLimits.SubagentMax);
            if (Existing is not null)
            {
                RequireCaller(Existing.Channel.MainInstance.Id, Existing.Channel.MainThreadId, InstanceId, ThreadId);
                if (Existing.ReviewMode != mode) throw new InvalidOperationException("同一 request_id 的 review_mode 必须保持一致，原值为 " + Existing.ReviewMode);
                if (Existing.Title != Title || Existing.Instructions != Instructions || Existing.Acceptance != Acceptance ||
                    Existing.Channel.WorkerInstance.Id != Current.WorkerInstance.Id || Existing.Channel.ProjectId != Current.ProjectId ||
                    Existing.Channel.CreateTitle != Current.CreateTitle || Existing.Channel.TimeoutMinutes != Current.TimeoutMinutes ||
                    Existing.Channel.WorkingDirectory != Current.WorkingDirectory || Existing.Channel.WorkerModel != Current.WorkerModel || Existing.Channel.WorkerThinking != Current.WorkerThinking || Existing.Channel.CursorCliPath != Current.CursorCliPath ||
                    Existing.Channel.DshServerUrl != Current.DshServerUrl || Existing.Channel.LocalAgentServer != Current.LocalAgentServer || Existing.Channel.FormationRunId != Current.FormationRunId ||
                    Current.CreateTitle.Length == 0 && Existing.Channel.WorkerThreadId != Current.WorkerThreadId ||
                    Existing.SessionMax != SessionMax || Existing.SubagentMax != SubagentMax || Existing.CrossAgentMax != CrossAgentMax ||
                    JsonSerializer.Serialize(Existing.WorkerLimits) != JsonSerializer.Serialize(WorkerLimits) ||
                    TreeBudget is not null && JsonSerializer.Serialize(Existing.TreeBudget) != JsonSerializer.Serialize(TreeBudget) ||
                    JsonSerializer.Serialize(Existing.Workspace) != JsonSerializer.Serialize(RelayPolicy.NormalizeWorkspace(Workspace ?? new())))
                    throw new InvalidOperationException("同一请求标识对应的任务内容或目标发生变化 请保留原任务并使用新的请求标识");
                return Existing;
            }
            if (SessionMax < 0 || SubagentMax < 0 || CrossAgentMax < 0 || WorkerLimits.SubagentMax < 0 || WorkerLimits.SessionMax < 0 || WorkerLimits.CrossAgentMax < 0) throw new InvalidOperationException("协作数量上限不能小于零");
            if (Current.TimeoutMinutes is < 0 or > 1440) throw new InvalidOperationException("超时范围为 0 至 1440 分钟 0 表示无限等待");
            if (CreateAsync is null && Current.MainInstance.Id == Current.WorkerInstance.Id && Current.MainThreadId == Current.WorkerThreadId) throw new InvalidOperationException("不能向主会话自身派发任务");
            var SlotList = Store.BlockingSlots();
            bool CrossInstance = Current.MainInstance.Id != Current.WorkerInstance.Id;
            var OwnedList = SlotList.Where(Slot => Slot.MainInstanceId == InstanceId && Slot.MainThreadId == ThreadId && (Slot.MainInstanceId != Slot.WorkerInstanceId) == CrossInstance).ToList();
            int EffectiveMax = CrossInstance ? CrossAgentMax : SessionMax;
            if (OwnedList.Count >= EffectiveMax) throw new InvalidOperationException("已达到当前主会话的 " + (CrossInstance ? "cross_agent_max" : "session_max") + " 上限 " + EffectiveMax);
            if (SlotList.Any(Slot => Slot.WorkerInstanceId == Current.WorkerInstance.Id && (Slot.WorkerThreadId.Length == 0 || Slot.WorkerThreadId == Current.WorkerThreadId))) throw new InvalidOperationException("目标执行会话已有执行中或待核对的任务");
            RequireAcyclic(SlotList, InstanceId, ThreadId, Current.WorkerInstance.Id, Current.WorkerThreadId);
            var Incoming = Store.IncomingTask(InstanceId, ThreadId);
            if (Incoming is not null && Current.FormationRunId.Length != 0) throw new InvalidOperationException("统筹会话正在执行其他联调任务 无法同时派发编队");
            if (Incoming is not null && (SessionMax > Incoming.WorkerLimits.SessionMax || SubagentMax > Incoming.WorkerLimits.SubagentMax || CrossAgentMax > Incoming.WorkerLimits.CrossAgentMax)) throw new InvalidOperationException("当前任务的协作数量超过上级传入的预算");
            if (WorkerLimits.SessionMax > SessionMax || WorkerLimits.SubagentMax > SubagentMax || WorkerLimits.CrossAgentMax > CrossAgentMax) throw new InvalidOperationException("下级预算不得超过当前层的协作上限");
            ValidateText(Title, "任务标题", 120);
            ValidateText(Instructions, "执行要求", RelayLimits.MaxTextLength);
            ValidateText(Acceptance, "验收标准", RelayLimits.MaxTextLength);
            var Item = new RelayTask { Channel = JsonSerializer.Deserialize<RelayChannel>(JsonSerializer.Serialize(Current))!, RequestKey = RequestKey, ParentTaskId = Incoming?.Id ?? "", Title = Title, Instructions = Instructions, Acceptance = Acceptance, SessionMax = SessionMax, SubagentMax = SubagentMax, CrossAgentMax = CrossAgentMax, WorkerLimits = WorkerLimits, ReviewMode = mode };
            new RelayPolicy(Store).Apply(Item, Incoming, TreeBudget, Workspace);
            Item.DeadlineAt = Current.TimeoutMinutes == 0 ? null : Item.CreatedAt.AddMinutes(Current.TimeoutMinutes);
            ReserveSession(Item, eRelayState.Sending, "主会话已交接 正在发送到执行会话", Current.WorkerInstance.Id, Current.WorkerThreadId);
            bool promptDispatched = false;
            try
            {
                if (!LocalAgentRelay.IsWorker(Current.WorkerInstance.Id) && Bridge is DesktopRelayBridge && Current.CallbackCliPath.Length == 0 && Current.WorkerInstance.Id != AntigravityRelayRunner.InstanceId && Current.WorkerInstance.Id is not (DshRelayRunner.InstanceId or ClaudeRelayRunner.InstanceId)) RelayToolInstaller.RequireInstalled(Current.WorkerInstance);
                if (Current.WorkerInstance.Id == AntigravityRelayRunner.InstanceId)
                {
                    if (Antigravity is null) throw new InvalidOperationException("当前管理器未启用 Antigravity 执行端");
                    await AntigravityRelayRunner.PrepareAsync(Item, Lifetime.Token, () => BindNewWorkerSession(Item));
                }
                else if (Current.WorkerInstance.Id == DshRelayRunner.InstanceId)
                {
                    await (Dsh ?? throw new InvalidOperationException("当前管理器未启用 DSH 执行端")).PrepareAsync(Item, Lifetime.Token, () => BindNewWorkerSession(Item), ResolvedDsh);
                }
                else if (Current.WorkerInstance.Id == CursorRelayRunner.InstanceId)
                {
                    await (Cursor ?? throw new InvalidOperationException("当前管理器未启用 Cursor 执行端")).PrepareAsync(Item, Lifetime.Token, () => BindNewWorkerSession(Item));
                }
                else if (Current.WorkerInstance.Id == ClaudeRelayRunner.InstanceId)
                {
                    (Claude ?? throw new InvalidOperationException("当前管理器未启用 Claude Code 执行端")).Prepare(Item, () => BindNewWorkerSession(Item));
                }
                else if (LocalAgentRelay.IsWorker(Current.WorkerInstance.Id))
                    await (LocalAgents ?? throw new InvalidOperationException("当前管理器未启用该执行端"))
                        .PrepareAsync(Item, LocalAgentSettings ?? new(), () => BindNewWorkerSession(Item), Lifetime.Token);
                else if (CreateAsync is not null)
                {
                    string CreateGateHolder = "relay-create:" + Item.Id;
                    var PreExistingHashList = CollectPreExistingSessionIds(Item.Channel.WorkerInstance);
                    Item.Channel.PreExistingWorkerThreadIdList = PreExistingHashList.ToList();
                    Store.Save(Item);
                    Workbench.WorkbenchLeaseRegistry.BeginPendingSessionCreate(Item.Channel.WorkerInstance.Id, CreateGateHolder, PreExistingHashList);
                    try
                    {
                        promptDispatched = true;
                        var Created = await CreateAsync(Item);
                        Item.Channel.WorkerThreadId = Created.Id;
                        Item.Channel.WorkerTitle = Created.Title;
                        Item.Channel.PreExistingWorkerThreadIdList = null;
                        BindNewWorkerSessionAndEndCreate(Item, CreateGateHolder);
                    }
                    finally
                    {
                        Workbench.WorkbenchLeaseRegistry.EndPendingSessionCreate(Item.Channel.WorkerInstance.Id, CreateGateHolder);
                    }
                }
                else
                {
                    promptDispatched = true;
                    await Bridge.SendAsync(Item.Channel.WorkerInstance, Item.Channel.WorkerThreadId, BuildWorkerPrompt(Item), Item.Channel.WorkerModel, Item.Channel.WorkerThinking, Lifetime.Token);
                }
                Change(Item, eRelayState.Running, Current.WorkerInstance.Id switch
                {
                    AntigravityRelayRunner.InstanceId => "Antigravity 会话已准备 等待桌面请求确认",
                    DshRelayRunner.InstanceId => "DSH 会话已准备 等待桌面请求确认",
                    CursorRelayRunner.InstanceId => "Cursor 会话已准备 等待 CLI 执行开始事件",
                    ClaudeRelayRunner.InstanceId => "Claude Code 会话已准备 等待 CLI 执行开始事件",
                    _ when LocalAgentRelay.IsWorker(Current.WorkerInstance.Id) => "原生会话已准备，等待执行端回报",
                    _ => "桌面已接收派发 等待执行会话主动回调"
                }, NativeSessionConfirmed: Current.WorkerInstance.Id != ClaudeRelayRunner.InstanceId);
                ArmDeadline(Item);
                if (Current.WorkerInstance.Id == CursorRelayRunner.InstanceId) LaunchCursor(Item);
                else if (Current.WorkerInstance.Id == DshRelayRunner.InstanceId) LaunchDsh(Item, Resolved: ResolvedDsh);
                else if (Current.WorkerInstance.Id == AntigravityRelayRunner.InstanceId) LaunchAntigravity(Item);
                else if (Current.WorkerInstance.Id == ClaudeRelayRunner.InstanceId) LaunchClaude(Item, Current.WorkerThreadId.Length != 0);
                else if (LocalAgentRelay.IsWorker(Current.WorkerInstance.Id)) LaunchLocalAgent(Item);
                else _ = WatchWorkerAsync(Item);
            }
            catch (Workbench.WorkbenchSessionBusyException Error) when (!promptDispatched)
            {
                Change(Item, eRelayState.Cancelled, "新建执行会话交接前已被工作台占用 未发送任务 " + Error.Message);
                throw;
            }
            catch (Exception Error)
            {
                Change(Item, eRelayState.DispatchUncertain, "派发未确认 请核对执行会话 " + Error.Message);
                throw;
            }
            return Item;
        }
        finally { Gate.Release(); }
    }

    public async Task<RelayTask> ReportAsync(string InstanceId, string ThreadId, string TaskId, string Outcome, string Result, List<string> ArtifactList, bool WaitForNotification = true, RelayReviewReport? Review = null)
    {
        RelayTask Item;
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            Item = Store.Get(TaskId);
            RequireCaller(Item.Channel.WorkerInstance.Id, Item.Channel.WorkerThreadId, InstanceId, ThreadId);
            if (Outcome is not ("completed" or "needs_decision" or "failed")) throw new InvalidOperationException("回报类型不合法");
            if (Item.ReviewMode == RelayReviewPolicy.WorkerSelf && Outcome == "completed" &&
                (Review?.Passed != true || string.IsNullOrWhiteSpace(Review.Feedback) || Review.Feedback.Length > RelayLimits.MaxTextLength))
                throw new InvalidOperationException("worker_self 的 completed 回报必须附 review.passed=true 和有效的 review.feedback 核验依据，请先修复问题或改报 needs_decision/failed");
            ValidateText(Result, "执行结果", RelayLimits.MaxTextLength);
            if (ArtifactList.Count > 20 || ArtifactList.Any(PathValue => string.IsNullOrWhiteSpace(PathValue) || PathValue.Length > 1024 || !Path.IsPathFullyQualified(PathValue))) throw new InvalidOperationException("产物最多 20 条 必须是绝对路径 且每条路径最多 1024 字符");
            if (Item.State is eRelayState.Cancelled or eRelayState.TimedOut ||
                Item.State == eRelayState.Interrupted && !Item.WorkerOffline)
                throw new InvalidOperationException("任务当前不接受回调 " + RelayLimits.StateText(Item.State));
            if (Item.Outcome.Length != 0)
            {
                if (Item.Outcome == Outcome && Item.Result == Result && Item.Review == Review && Item.ArtifactList.SequenceEqual(ArtifactList)) return Item;
                throw new InvalidOperationException("任务已经回报 禁止覆盖原结果 请另行派发新任务");
            }
            if (Item.State is not (eRelayState.Running or eRelayState.DispatchUncertain) &&
                !(Item.State == eRelayState.Interrupted && Item.WorkerOffline))
                throw new InvalidOperationException("任务当前不接受回调 " + RelayLimits.StateText(Item.State));
            if (Store.UnfinishedChildIds(Item.Id).Count != 0) throw new InvalidOperationException("请先验收或中断本会话交给下级的任务 再向上级回报");
            Item.Outcome = Outcome;
            Item.Result = Result;
            Item.Review = Review;
            Item.ArtifactList = ArtifactList;
            if (Item.Channel.FormationRunId.Length != 0)
            {
                Change(Item, eRelayState.Returned, "执行结果已保存 编队将按原轮次处理");
                StopDeadline(Item.Id);
                return Item;
            }
            if (RelaySessionIdentity.PullsResults(Item.Channel.MainInstance.Id))
            {
                Change(Item, eRelayState.PendingPull, "执行结果已保存 主会话可从收件箱读取", NativeSessionConfirmed: true);
                StopDeadline(Item.Id);
                return Item;
            }
            Item.ReturnNotificationQueued = true;
            Change(Item, eRelayState.Returning, "执行结果已保存 等待通知原主会话", NativeSessionConfirmed: true);
            StopDeadline(Item.Id);
        }
        finally { Gate.Release(); }
        if (WaitForNotification) return await ReturnAsync(Item.Id);
        _ = DeliverQueuedReturnAsync(Item.Id);
        return Item;
    }

    public async Task ReviewAsync(string InstanceId, string ThreadId, string TaskId)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var Item = Store.Get(TaskId);
            RequireCaller(Item.Channel.MainInstance.Id, Item.Channel.MainThreadId, InstanceId, ThreadId);
            if (Item.Channel.FormationRunId.Length != 0) throw new InvalidOperationException("编队结果请使用 formation review 验收");
            if (Item.State == eRelayState.Accepted) return;
            if (Item.State is not (eRelayState.Returning or eRelayState.Returned or eRelayState.ReturnUncertain or eRelayState.PendingPull) || Item.Outcome != "completed") throw new InvalidOperationException("只有已保存的完成结果可以验收通过");
            Change(Item, eRelayState.Accepted, "主会话确认验收通过");
        }
        finally { Gate.Release(); }
    }

    public Task CancelAsync(string TaskId) => CancelAsync(TaskId, "");

    internal Task CancelFormationAsync(string FormationRunId, string TaskId) => CancelAsync(TaskId, FormationRunId);

    private async Task CancelAsync(string TaskId, string FormationRunId)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var Item = Store.Get(TaskId);
            if (Item.Channel.FormationRunId != FormationRunId) throw new InvalidOperationException("编队轮次只能从所属编队请求停止");
            if (FormationRunId.Length != 0 && Item.State is eRelayState.Cancelled or eRelayState.Accepted or eRelayState.TimedOut) return;
            if (Item.State is eRelayState.Accepted or eRelayState.Cancelled) throw new InvalidOperationException("任务已经结束");
            StopDeadline(Item.Id);
            StopWorker(Item.Id);
            CancelDescendants(Item.Id);
            Change(Item, eRelayState.Cancelled, "用户撤销联调 后续回调将被拒绝 Cursor 与 Claude Code 进程树会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 工具进程需在执行会话中停止");
        }
        finally { Gate.Release(); }
    }

    public async Task RetryReturnAsync(string TaskId)
    {
        RelayTask Item;
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            Item = Store.Get(TaskId);
            if (Item.Channel.FormationRunId.Length != 0) throw new InvalidOperationException("编队结果已由编队服务处理");
            if (Item.State == eRelayState.PendingPull) return;
            if (Item.State != eRelayState.ReturnUncertain) throw new InvalidOperationException("仅回传待核对任务可以手动重发");
            Item.ReturnNotificationQueued = true;
            Change(Item, eRelayState.Returning, "已核对回传 正在重新通知原主会话");
        }
        finally { Gate.Release(); }
        await ReturnAsync(Item.Id);
    }
    #endregion

    #region History
    public async Task DeleteHistoryAsync(string TaskId)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            Store.DeleteFinished(TaskId);
            Changed?.Invoke();
        }
        finally { Gate.Release(); }
    }

    public async Task<int> ClearHistoryAsync()
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            int DeletedCount = Store.ClearFinished();
            Changed?.Invoke();
            return DeletedCount;
        }
        finally { Gate.Release(); }
    }

    public async Task<int> ClearBlockedHistoryAsync()
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var IdList = Store.BlockedIds();
            foreach (string Id in IdList)
            {
                var Item = Store.Get(Id);
                StopDeadline(Id);
                StopWorker(Id);
                CancelDescendants(Id);
                if (Item.State != eRelayState.Cancelled)
                    Change(Item, eRelayState.Cancelled, "用户清空已阻塞记录 联调已中断 后续回调将被拒绝 Cursor 与 Claude Code 会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 模型与脚本需另行停止");
                Store.DeleteFinished(Id);
            }
            Changed?.Invoke();
            return IdList.Count;
        }
        finally { Gate.Release(); }
    }
    #endregion

    #region Delivery
    public void StartQueuedReturns()
    {
        foreach (string TaskId in Store.PendingIds())
        {
            var Item = Store.FindTask(TaskId);
            if (Item is { State: eRelayState.Returning, ReturnNotificationQueued: true, Channel.FormationRunId.Length: 0 }) _ = DeliverQueuedReturnAsync(TaskId);
        }
    }

    private async Task DeliverQueuedReturnAsync(string TaskId)
    {
        try { await ReturnAsync(TaskId); }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception Error) { Program.LogError(Error); }
    }

    private void OnWorkbenchLeaseReleased(string InstanceId, string ExternalSessionId)
    {
        if (Lifetime.IsCancellationRequested) return;
        StartQueuedReturns();
        _ = StartQueuedFailureNotificationsAsync();
    }

    private async Task<RelayTask> ReturnAsync(string TaskId)
    {
        RelayTask Item;
        string SendLeaseHolder = "relay-return:" + TaskId + ":" + Guid.NewGuid().ToString("N");
        bool hasSendLease = false;
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            Item = Store.Get(TaskId);
            if (Item.Channel.FormationRunId.Length != 0 || Item.State != eRelayState.Returning || !Item.ReturnNotificationQueued) return Item;
            if (!Workbench.WorkbenchLeaseRegistry.TryAcquireExternalSend(
                Item.Channel.MainInstance.Id, Item.Channel.MainThreadId, SendLeaseHolder, out _,
                AllowedWorkerReservationId: Item.ParentTaskId.Length == 0 ? null : Item.ParentTaskId))
                return Item;
            hasSendLease = true;
            Item.ReturnNotificationQueued = false;
            Change(Item, eRelayState.Returning, "开始通知原主会话");
        }
        finally { Gate.Release(); }
        try
        {
            string caller = RelaySessionIdentity.IsExternal(Item.Channel.MainInstance.Id)
                ? RelayCallerFlags(Item.Channel.MainInstance.Id, Item.Channel.MainThreadId) : "";
            string summary = RelayLimits.Excerpt(Item.Result, 120).ReplaceLineEndings(" ");
            string instruction = Item.Outcome == "completed" ? RelayReviewPolicy.Instruction(Item.ReviewMode, Item.Review?.Passed == true)
                : "按原记录处理阻塞或返工";
            string prompt = $"[联调回传] task_id={Item.Id} outcome={Item.Outcome} artifact_count={Item.ArtifactList.Count} review_mode={Item.ReviewMode}\n{summary}\nagent_task/status {instruction}{caller}";
            await NotifyCallerAsync(Item, "return", prompt);
        }
        catch (DesktopUnavailableException Error) when (!Lifetime.IsCancellationRequested)
        {
            return await FinishReturnAsync(Item.Id, eRelayState.ReturnUncertain, "主实例或桌面桥接未就绪 结果已保存 可在收件箱读取 " + Error.Message);
        }
        catch (Exception Error) when (!Lifetime.IsCancellationRequested)
        {
            await FinishReturnAsync(Item.Id, eRelayState.ReturnUncertain, "结果已保存 回传未确认 可在收件箱读取 " + Error.Message);
            throw new IOException("结果已保存 主会话通知未确认 " + Item.Id + " " + Error.Message, Error);
        }
        finally
        {
            if (hasSendLease) Workbench.WorkbenchLeaseRegistry.ReleaseExternalSend(Item.Channel.MainInstance.Id, Item.Channel.MainThreadId, SendLeaseHolder);
        }
        return await FinishReturnAsync(Item.Id, eRelayState.Returned, "原主会话已接收通知或已入队 等待验收");
    }

    internal static string RelayCallerFlags(string InstanceId, string ThreadId)
        => $" --caller-instance '{InstanceId.Replace("'", "''")}' --caller-thread '{ThreadId.Replace("'", "''")}'";

    private Task NotifyCallerAsync(RelayTask Item, string Purpose, string Prompt)
    {
        var Channel = Item.Channel;
        string RequestId = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Purpose + "/" + Item.Id)).AsSpan(0, 16)).ToString("D");
        return Channel.MainInstance.Id switch
        {
            AntigravityRelayRunner.InstanceId => CallerDesktop.NotifyAntigravityAsync(Channel.MainThreadId, RequestId, Prompt, Lifetime.Token),
            DshRelayRunner.InstanceId => CallerDesktop.NotifyDshAsync(new DshSettings { HomePath = Channel.MainInstance.HomePath, ServerUrl = Channel.MainDshServerUrl }, Channel.MainThreadId, RequestId, Prompt, Lifetime.Token),
            _ => NotifyCodexCallerAsync(Channel, Prompt)
        };
    }

    private async Task NotifyCodexCallerAsync(RelayChannel Channel, string Prompt)
    {
        await CodexNotificationGate.WaitAsync(Lifetime.Token);
        try { await Bridge.SendToRunningAsync(Channel.MainInstance, Channel.MainThreadId, Prompt, "", Lifetime.Token); }
        finally { CodexNotificationGate.Release(); }
    }

    private async Task<RelayTask> FinishReturnAsync(string TaskId, eRelayState State, string Message)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var Item = Store.Get(TaskId);
            if (Item.State == eRelayState.Returning) Change(Item, State, Message);
            return Item;
        }
        finally { Gate.Release(); }
    }

    public static string BuildWorkerPrompt(RelayTask Item)
    {
        var Channel = Item.Channel;
        string callback = Channel.CallbackCliPath.Length == 0
            ? "MCP relay_progress / relay_report"
            : $"PowerShell & '{Channel.CallbackCliPath.Replace("'", "''")}' progress --json-file <临时UTF-8文件> 或 report --json-file <临时UTF-8文件>";
        string review = Item.ReviewMode == RelayReviewPolicy.WorkerSelf
            ? """

              worker_self：交差前单开 1 个只读叶子子代理独立核验，仅给原验收标准与改动 diff/验证证据。若未通过，修复后复核或报 needs_decision/failed；通过后在 relay_report/report 附 review={"passed":true,"feedback":"实际核验依据"}。
              """
            : "";
        return $$"""
            [AIMoreMoreWork 联调任务] task_id={{Item.Id}} {{Item.Title}}
            {{Item.Instructions}}
            验收 {{Item.Acceptance}}
            workspace={{Item.Workspace.Access}} {{string.Join("\n", Item.Workspace.WritePathList)}}
            subagent_max={{Item.WorkerLimits.SubagentMax}} session_max={{Item.WorkerLimits.SessionMax}} cross_agent_max={{Item.WorkerLimits.CrossAgentMax}}
            tree_session_max={{Item.TreeBudget.MaxSessions}} max_depth={{Item.TreeBudget.MaxDepth}} depth={{Item.TreeDepth}}
            {{RelayLimits.SubagentPolicy}}
            派发限本范围 下级独占声明路径 预留树槽位 不得提高预算或反派上级 验收全部下级后再回报
            {{callback}} 使用真实会话身份 每次带 task_id
            progress: stage=started|progress|blocked message=短摘要 可附 now/done[]/left[]/files[] 开工及关键变化上报
            report: outcome=completed|needs_decision|failed summary=证据与未决项 artifacts=[绝对路径] 审核可附 review={passed,feedback} 回报后结束{{review}}
            """;
    }

    private void ReserveSession(RelayTask Item, eRelayState State, string Message, string WorkerInstanceId, string WorkerThreadId)
    {
        lock (Workbench.WorkbenchLeaseRegistry.ReservationGate)
        {
            RequireNativeSessionWritable(WorkerInstanceId, WorkerThreadId);
            Change(Item, State, Message);
        }
    }

    private void BindNewWorkerSession(RelayTask Item)
    {
        lock (Workbench.WorkbenchLeaseRegistry.ReservationGate)
        {
            RequireNativeSessionWritable(Item.Channel.WorkerInstance.Id, Item.Channel.WorkerThreadId);
            Store.Save(Item);
        }
    }

    private HashSet<string> CollectPreExistingSessionIds(InstanceProfile WorkerInstance)
    {
        var KnownHashList = Workbench.WorkbenchLeaseRegistry.CollectKnownWorkbenchSessions(WorkerInstance.Id);
        foreach (string ThreadId in Store.KnownThreadIdsForInstance(WorkerInstance.Id))
            KnownHashList.Add(ThreadId);
        if (!string.IsNullOrWhiteSpace(WorkerInstance.HomePath))
        {
            string stateDb = Path.Combine(WorkerInstance.HomePath, "state_5.sqlite");
            if (File.Exists(stateDb))
            {
                try
                {
                    using var Database = ConversationDatabase.Open(stateDb, ReadOnly: true);
                    using var Command = Database.CreateCommand();
                    Command.CommandText = "SELECT id FROM threads";
                    using var Reader = Command.ExecuteReader();
                    while (Reader.Read())
                    {
                        if (!Reader.IsDBNull(0) && Reader.GetString(0) is { Length: > 0 } Id)
                            KnownHashList.Add(Id);
                    }
                }
                catch { }
            }
        }
        return KnownHashList;
    }

    private void BindNewWorkerSessionAndEndCreate(RelayTask Item, string CreateGateHolder)
    {
        lock (Workbench.WorkbenchLeaseRegistry.ReservationGate)
        {
            RequireNativeSessionWritable(Item.Channel.WorkerInstance.Id, Item.Channel.WorkerThreadId);
            Store.Save(Item);
            Workbench.WorkbenchLeaseRegistry.EndPendingSessionCreateLocked(Item.Channel.WorkerInstance.Id, CreateGateHolder);
        }
    }

    private static void RequireNativeSessionWritable(string InstanceId, string ThreadId)
    {
        if (Workbench.WorkbenchLeaseRegistry.IsHeldByWorkbench(InstanceId, ThreadId))
            throw new Workbench.WorkbenchSessionBusyException(InstanceId, ThreadId, "workbench", "目标执行会话正被工作台占用 请等待工作台轮次结束后再派发联调");
        if (Workbench.WorkbenchLeaseRegistry.IsHeldByExternalSend(InstanceId, ThreadId, out string ExternalHolder))
            throw new Workbench.WorkbenchSessionBusyException(InstanceId, ThreadId, ExternalHolder,
                "目标执行会话正在接收编队或联调消息 请等待该次投递完成后再派发联调 (" + ExternalHolder + ")");
        if (Workbench.WorkbenchLeaseRegistry.TryGetDeliveryUnknownLock(InstanceId, ThreadId, out var Lock))
            throw new Workbench.WorkbenchSessionBusyException(InstanceId, ThreadId, "deliveryUnknown:" + Lock.ClientRequestId,
                $"目标执行会话存在工作台未确认终态请求 {Lock.ClientRequestId} 请先在工作台核对并解锁后再派发联调");
    }

    private static void RequireAcyclic(List<RelaySlot> SlotList, string InstanceId, string ThreadId, string WorkerInstanceId, string WorkerThreadId)
    {
        var Caller = new RelaySessionIdentity(InstanceId, ThreadId);
        var AncestorHashList = new HashSet<RelaySessionIdentity> { Caller };
        var Pending = new Queue<RelaySessionIdentity>();
        Pending.Enqueue(Caller);
        while (Pending.TryDequeue(out var Node))
            foreach (var Slot in SlotList.Where(Slot => Slot.WorkerInstanceId == Node.InstanceId && Slot.WorkerThreadId == Node.ThreadId))
            {
                var Parent = new RelaySessionIdentity(Slot.MainInstanceId, Slot.MainThreadId);
                if (AncestorHashList.Add(Parent)) Pending.Enqueue(Parent);
            }
        if (AncestorHashList.Contains(new(WorkerInstanceId, WorkerThreadId))) throw new InvalidOperationException("目标会话正在等待当前协作链 禁止形成循环依赖");
    }

    private void Change(RelayTask Item, eRelayState State, string Message, bool NativeSessionConfirmed = false)
    {
        var ePrevious = Item.State;
        Item.State = State;
        if (State != eRelayState.Returning) Item.ReturnNotificationQueued = false;
        if (State != eRelayState.Interrupted) Item.WorkerOffline = false;
        if (Item.EventList.Count == RelayLimits.MaxEventCount) Item.EventList.RemoveAt(0);
        if (Message.Length > RelayLimits.MaxEventLength) Message = Message[..RelayLimits.MaxEventLength];
        Item.EventList.Add(DateTimeOffset.Now.ToString("MM-dd HH:mm:ss") + "  " + Message);
        bool created = NativeSessionConfirmed && !Item.Channel.WorkerSessionCreated && Item.Channel.FormationRunId.Length == 0 &&
            Item.Channel.CreateTitle.Length != 0 && Item.Channel.WorkerThreadId.Length != 0;
        if (created) Item.Channel.WorkerSessionCreated = true;
        Store.Save(Item);
        if (created) Store.NotifyWorkbenchSessionCreated(Item.Id);
        Changed?.Invoke();
        bool wasWorkerActive = ePrevious is eRelayState.Sending or eRelayState.Running or eRelayState.Recovering or eRelayState.DispatchUncertain;
        bool isWorkerActive = State is eRelayState.Sending or eRelayState.Running or eRelayState.Recovering or eRelayState.DispatchUncertain;
        if (wasWorkerActive && !isWorkerActive && !string.IsNullOrWhiteSpace(Item.Channel.WorkerThreadId))
        {
            string workerInstanceId = Item.Channel.WorkerInstance.Id;
            string workerThreadId = Item.Channel.WorkerThreadId;
            _ = Task.Run(() => Workbench.WorkbenchLeaseRegistry.NotifyLeaseReleased(workerInstanceId, workerThreadId));
        }
    }

    private void ArmDeadline(RelayTask Item)
    {
        lock (DeadlineGate)
        {
            if (Lifetime.IsCancellationRequested || Item.Channel.TimeoutMinutes == 0) return;
            var Remaining = (Item.DeadlineAt ?? Item.CreatedAt.AddMinutes(Item.Channel.TimeoutMinutes)) - DateTimeOffset.UtcNow;
            var Timer = new System.Threading.Timer(State => { _ = ExpireAsync(Item.Id); }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (!DeadlineDict.TryAdd(Item.Id, Timer)) { Timer.Dispose(); throw new InvalidOperationException("任务计时器已存在 " + Item.Id); }
            Timer.Change(Remaining > TimeSpan.Zero ? Remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task ExpireAsync(string Id)
    {
        try
        {
            await Gate.WaitAsync(Lifetime.Token);
            try
            {
                StopDeadline(Id);
                var Item = Store.FindTask(Id);
                if (Item is null) return;
                if (Item.State == eRelayState.Running)
                {
                    StopWorker(Item.Id);
                    CancelDescendants(Item.Id);
                    Change(Item, eRelayState.TimedOut, "执行超时 未收到明确回调 请查看执行会话 后续回调将被拒绝");
                    QueueFailureNotification(Item, "执行超时 未收到执行会话的明确回调");
                }
            }
            finally { Gate.Release(); }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception Error) { Program.LogError(Error); }
    }

    private void StopDeadline(string Id)
    {
        lock (DeadlineGate)
        {
            if (DeadlineDict.Remove(Id, out var Timer)) Timer.Dispose();
        }
    }

    private void LaunchCursor(RelayTask Item) => Cursor!.Launch(Item,
        (Stage, Message) => ProgressAsync(CursorRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Stage, Message),
        Result => ReportAsync(CursorRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Result.Outcome, Result.Summary, Result.Artifacts, Review: Result.Review), Lifetime.Token);

    private void LaunchClaude(RelayTask Item, bool Resume) => Claude!.Launch(Item,
        (Stage, Message) => ProgressAsync(ClaudeRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Stage, Message),
        Result => ReportAsync(ClaudeRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Result.Outcome, Result.Summary, Result.Artifacts, WaitForNotification: false, Review: Result.Review), Lifetime.Token, Resume);

    private void StopWorker(string TaskId)
    {
        Cursor?.Stop(TaskId);
        Dsh?.Stop(TaskId);
        Antigravity?.Stop(TaskId);
        Claude?.Stop(TaskId);
        StopLocalAgent(TaskId);
    }

    private async Task WatchWorkerAsync(RelayTask Item)
    {
        if (Item.Channel.WorkerInstance.Id == Workbench.OpenCodeWorkbenchProvider.Instance)
        {
            LaunchLocalAgent(Item, ObserveOnly: true);
            return;
        }
        if (Item.Channel.WorkerInstance.Id == DshRelayRunner.InstanceId) { LaunchDsh(Item, true); return; }
        if (Item.Channel.WorkerInstance.Id == AntigravityRelayRunner.InstanceId) { LaunchAntigravity(Item, true); return; }
        if (Bridge is not IRelayProcessEvents Events) return;
        try { await Events.WatchAsync(Item.Channel.WorkerInstance, Lifetime.Token); }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception Error) { Program.LogError(Error); }
    }

    private void LaunchAntigravity(RelayTask Item, bool ObserveOnly = false) =>
        (Antigravity ?? throw new InvalidOperationException("当前管理器未启用 Antigravity 执行端")).Launch(Item,
            (Stage, Message) => ProgressAsync(AntigravityRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Stage, Message),
            Result => ReportAsync(AntigravityRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Result.Outcome, Result.Summary, Result.Artifacts, WaitForNotification: false, Review: Result.Review),
            Lifetime.Token, ObserveOnly);

    private void LaunchDsh(RelayTask Item, bool ObserveOnly = false, DshConnection? Resolved = null) => (Dsh ?? throw new InvalidOperationException("DSH 执行端未连接")).Launch(Item,
        (Stage, Message) => ProgressAsync(DshRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Stage, Message),
        Result => ReportAsync(DshRelayRunner.InstanceId, Item.Channel.WorkerThreadId, Item.Id, Result.Outcome, Result.Summary, Result.Artifacts, WaitForNotification: false, Review: Result.Review), Lifetime.Token, ObserveOnly, Resolved);

    private void OnInstanceExited(string InstanceId) => _ = HandleInstanceExitAsync(InstanceId);

    private async Task HandleInstanceExitAsync(string InstanceId)
    {
        try
        {
            await Gate.WaitAsync(Lifetime.Token);
            try
            {
                foreach (string Id in Store.PendingIds().OrderBy(Id => Store.Get(Id).TreeDepth))
                {
                    var Item = Store.Get(Id);
                    if (Item.State != eRelayState.Running || Item.Channel.WorkerInstance.Id != InstanceId) continue;
                    StopDeadline(Id);
                    Item.WorkerOffline = true;
                    Change(Item, eRelayState.Interrupted, "执行实例离线 任务记录已保留 可使用 resume 续跑原会话");
                    QueueFailureNotification(Item, "执行实例已经退出或当前离线 可使用 resume 续跑原会话");
                }
            }
            finally { Gate.Release(); }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception Error) { Program.LogError(Error); }
    }

    private void QueueFailureNotification(RelayTask Item, string Reason)
    {
        if (Item.Channel.FormationRunId.Length != 0 || RelaySessionIdentity.PullsResults(Item.Channel.MainInstance.Id)) return;
        PendingFailureDict[Item.Id] = new(Item.Id, Item.State, Item.RecoveryCount, Reason);
        _ = DeliverPendingFailureAsync(Item.Id);
    }

    private async Task StartQueuedFailureNotificationsAsync()
    {
        List<string> IdList;
        try
        {
            await Gate.WaitAsync(Lifetime.Token);
            try { IdList = PendingFailureDict.Keys.ToList(); }
            finally { Gate.Release(); }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { return; }
        foreach (string TaskId in IdList) _ = DeliverPendingFailureAsync(TaskId);
    }

    private async Task DeliverPendingFailureAsync(string TaskId)
    {
        PendingFailureNotification? Pending;
        RelayTask? Item;
        string SendLeaseHolder = "relay-failure:" + TaskId + ":" + Guid.NewGuid().ToString("N");
        try
        {
            await Gate.WaitAsync(Lifetime.Token);
            try
            {
                if (!PendingFailureDict.TryGetValue(TaskId, out Pending)) return;
                Item = Store.FindTask(TaskId);
                if (Item is null || Item.State != Pending.State || Item.RecoveryCount != Pending.RecoveryCount ||
                    Item.Channel.FormationRunId.Length != 0 || RelaySessionIdentity.PullsResults(Item.Channel.MainInstance.Id))
                {
                    PendingFailureDict.Remove(TaskId);
                    return;
                }
                if (!Workbench.WorkbenchLeaseRegistry.TryAcquireExternalSend(
                    Item.Channel.MainInstance.Id, Item.Channel.MainThreadId, SendLeaseHolder, out _,
                    AllowedWorkerReservationId: Item.ParentTaskId.Length == 0 ? null : Item.ParentTaskId))
                    return;
                PendingFailureDict.Remove(TaskId);
            }
            finally { Gate.Release(); }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { return; }
        catch (Exception Error) { Program.LogError(Error); return; }

        try
        {
            await NotifyFailureAsync(Item, Pending.Reason);
        }
        finally
        {
            Workbench.WorkbenchLeaseRegistry.ReleaseExternalSend(Item.Channel.MainInstance.Id, Item.Channel.MainThreadId, SendLeaseHolder);
        }
    }

    private async Task NotifyFailureAsync(RelayTask Item, string Reason)
    {
        if (Item.Channel.FormationRunId.Length != 0 || RelaySessionIdentity.PullsResults(Item.Channel.MainInstance.Id)) return;
        string Message;
        try
        {
            await NotifyCallerAsync(Item, "failure/" + Item.State, $"[AIMoreMoreWork 联调异常]\n任务 ID {Item.Id}\n任务 {Item.Title}\n{Reason}\n请检查已生成的产物与仍在运行的工具进程 再决定如何处理原任务");
            Message = "异常通知已提交到原主会话";
        }
        catch (DesktopUnavailableException Error) when (!Lifetime.IsCancellationRequested)
        {
            Message = "主实例或桌面桥接未就绪 异常详情已保留在看板 " + Error.Message;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { return; }
        catch (Exception Error)
        {
            Program.LogError(Error);
            Message = "异常通知未确认 请人工查看主会话 " + Error.Message;
        }
        try
        {
            await Gate.WaitAsync(Lifetime.Token);
            try
            {
                var Current = Store.FindTask(Item.Id);
                if (Current?.State == Item.State && Current.RecoveryCount == Item.RecoveryCount) Change(Current, Current.State, Message);
            }
            finally { Gate.Release(); }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception Error) { Program.LogError(Error); }
    }

    private static void RequireCaller(string ExpectedInstance, string ExpectedThread, string InstanceId, string ThreadId)
    {
        if (new RelaySessionIdentity(ExpectedInstance, ExpectedThread) != new RelaySessionIdentity(InstanceId, ThreadId))
            throw new InvalidOperationException("当前实例或会话不属于此联调任务 禁止跨任务操作");
    }

    private void CancelDescendants(string ParentTaskId)
    {
        var Pending = new Queue<string>();
        Pending.Enqueue(ParentTaskId);
        while (Pending.TryDequeue(out string? ParentId))
            foreach (string Id in Store.UnfinishedChildIds(ParentId))
            {
                Pending.Enqueue(Id);
                var Item = Store.Get(Id);
                StopDeadline(Id);
                StopWorker(Id);
                Change(Item, eRelayState.Cancelled, "上级联调已终止 本任务不再接收回调 Cursor 与 Claude Code 会停止 DSH 与 Antigravity 核对归属后请求取消 Codex 模型与脚本需另行停止");
            }
    }

    private static void ValidateText(string Value, string Name, int MaxLength)
    {
        if (string.IsNullOrWhiteSpace(Value) || Value.Length > MaxLength) throw new InvalidOperationException(Name + "不能为空 且长度不得超过 " + MaxLength);
    }
    #endregion
}
