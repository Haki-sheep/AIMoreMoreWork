using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed class DshWorkbenchProvider : IWorkbenchProvider
{
    private const string AppName = "DeepSeek Harness";
    private static readonly WorkbenchProviderCapabilities Capabilities = new(
        eWorkbenchStreamMode.Delta, true, false, true, false, false, true, "未归档桌面主会话", true, SupportsImages: true);
    private readonly ConcurrentDictionary<string, DshWorkbenchTurn> ActiveTurnDict = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim LaunchGate = new(1);
    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Dsh;

    #region Targets and sessions
    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        var (Ready, Detail) = await CheckAsync(Settings.Dsh, Cancellation);
        string defaultModel = "";
        string? defaultThinking = null;
        List<string> ModelList = [];
        List<string> ThinkingList = [];
        Dictionary<string, List<string>>? ModelThinkingDict = null;
        if (Ready)
        {
            using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Deadline.Token).ConfigureAwait(false);
                var Catalog = await Client.ModelCatalogAsync(Deadline.Token).ConfigureAwait(false);
                var Default = Catalog.DesktopField("default");
                defaultModel = Default.DesktopText("model");
                defaultThinking = Default.DesktopField("reasoningEffort").ValueKind == JsonValueKind.String ? Default.DesktopText("reasoningEffort") : null;
                var ModelEntryList = Catalog.DesktopField("groups").ArrayItems().SelectMany(Group => Group.DesktopField("models").ArrayItems()).ToList();
                ModelThinkingDict = new(StringComparer.OrdinalIgnoreCase);
                foreach (var Model in ModelEntryList)
                {
                    string model = Model.DesktopText("id");
                    if (model.Length != 0)
                        ModelThinkingDict.TryAdd(model, Model.DesktopField("reasoning").DesktopField("efforts").ArrayItems()
                            .Select(Effort => Effort.DesktopText("id")).Where(Id => Id.Length != 0).Distinct(StringComparer.Ordinal).ToList());
                }
                ModelList = ModelThinkingDict.Keys.ToList();
                ThinkingList = ModelThinkingDict.Values.SelectMany(ValueList => ValueList).Distinct(StringComparer.Ordinal).ToList();
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                Detail += " · 模型目录不可用 " + Error.Message;
            }
        }
        return [new(DshRelayRunner.InstanceId, Kind, DshRelayRunner.InstanceId, AppName, "DS", "#625BEA",
            Ready ? eWorkbenchAvailability.Ready : eWorkbenchAvailability.Offline, Detail, defaultModel, ModelList, ThinkingList, Capabilities,
            "/avatars/deepseek.png", defaultThinking, ModelThinkingDict)];
    }

    public async Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        await LaunchGate.WaitAsync(Cancellation);
        try
        {
            DesktopAppLauncher.Open(AppName, AppName, _ => true);
        }
        finally { LaunchGate.Release(); }
    }

    public async Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        RequireInstance(Seat.InstanceId);
        if (Action == eWorkbenchSessionAction.Delete) throw new NotSupportedException("当前 DSH 仅支持归档和恢复，已保留会话");
        using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
        string id = RequireSession(Seat);
        var State = await Client.CallAsync("session/state", new { request = new { sessionId = id } }, Cancellation);
        if (DshDesktopClient.HasActiveWork(State) || (await Client.QueuedInputIdsAsync(id, Cancellation)).Count != 0)
            throw new InvalidOperationException("DSH 会话仍在运行");
        await Client.CallAsync(Action == eWorkbenchSessionAction.Archive ? "workspace/archiveSession" : "workspace/unarchiveSession",
            new { request = new { sessionId = id } }, Cancellation);
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(
        ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
        var SessionList = (await Client.SessionsAsync(Cancellation)).Where(Session => !Session.Archived &&
            (string.IsNullOrWhiteSpace(CwdFilter) || Session.Cwd.Length != 0 && ManagerPaths.Same(Session.Cwd, CwdFilter)))
            .ToList();
        if (SessionList.Count == 0) return [];

        var Summary = await Client.CallAsync("session/list", new { _request = new { } }, Cancellation);
        var UpdatedDict = Summary.GetProperty("items").EnumerateArray().ToDictionary(
            Row => Row.GetProperty("sessionId").GetString()!,
            Row => DesktopWorkbenchJson.ReadTimestamp(Row.DesktopField("updatedAt"), DateTimeOffset.MinValue),
            StringComparer.Ordinal);
        return SessionList.Select(Session => new WorkbenchExternalSession(Session.Id, Session.Title, Session.Cwd, Session.Running,
            UpdatedDict.GetValueOrDefault(Session.Id))).OrderByDescending(Session => Session.UpdatedAt).ToList();
    }

    public async Task<WorkbenchExternalSession> CreateSessionAsync(
        ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
        var WorkspaceList = Client.Workspaces();
        if (Cwd.Length != 0 && !Path.IsPathFullyQualified(Cwd))
            throw new ArgumentException("DSH 工作区路径须为绝对路径 " + Cwd, nameof(Cwd));
        var MatchList = Cwd.Length == 0
            ? WorkspaceList.Where(Workspace => Workspace.Default).ToList()
            : WorkspaceList.Where(Workspace => Workspace.Path.Length != 0 && ManagerPaths.Same(Workspace.Path, Cwd)).ToList();
        if (MatchList.Count == 0)
        {
            throw new InvalidOperationException(Cwd.Length == 0
                ? "DeepSeek Harness 未登记默认工作区"
                : "请先在 DeepSeek Harness 桌面添加该目录为工作区 " + Cwd);
        }
        if (MatchList.Count != 1) throw new InvalidOperationException("DSH 工作区登记重复 请在桌面核对 " + Cwd);

        string id = "session-" + Guid.NewGuid().ToString("D");
        await Client.CreateAsync(MatchList[0].Id, Title, id, Cancellation);
        var Session = await Client.SessionAsync(id, Cancellation);
        if (Cwd.Length != 0 && (Session.Cwd.Length == 0 || !ManagerPaths.Same(Session.Cwd, Cwd)))
            throw new InvalidDataException("DSH 创建的会话工作目录与请求不符 请在桌面核对 " + id);
        return new(Session.Id, Session.Title, Session.Cwd, Session.Running, DateTimeOffset.UtcNow);
    }

    public async Task<WorkbenchContextUsage?> ReadContextDetailsAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string Cwd,
        CancellationToken Cancellation)
    {
        using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
        var Projection = await Client.CallAsync("session/projections", new { request = new { sessionId = RequireSession(Seat) } }, Cancellation);
        var Values = Projection.Field("values");
        var Pressure = Values.Field("contextPressure");
        var DetailList = new List<WorkbenchContextDetail>();
        WorkbenchUsageSamples.AddCounts(DetailList, "占用分类（DSH 估算）", Values.Field("contextBreakdown"),
            ("systemTokens", "系统提示"), ("toolsTokens", "工具定义"), ("messageTokens", "消息"));
        var Usage = WorkbenchUsageSamples.FromCounts(WorkbenchUsageSamples.Count(Pressure, "pressureTokens"),
            WorkbenchUsageSamples.Count(Pressure, "contextWindow"));
        if (DetailList.Count == 0) return Usage;
        return (Usage ?? new WorkbenchContextUsage(null, null, null)) with { Details = DetailList };
    }

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
        var EventList = await DshWorkbenchHistory.ReadAsync(Client, RequireSession(Seat), -1, Cancellation);
        return DshWorkbenchHistory.Project(Seat, EventList);
    }
    #endregion

    #region Turns
    public async Task<WorkbenchCommandReceipt> SendMessageAsync(
        ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request,
        Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        if (Request.Model.Length != 0 || Request.Thinking.Length != 0)
            throw new NotSupportedException("DSH 沿用桌面会话模型和思考档位，请在 DSH 桌面调整");
        string sessionId = RequireSession(Seat);
        var Turn = new DshWorkbenchTurn(Request, OnEvent);
        if (!ActiveTurnDict.TryAdd(sessionId, Turn)) throw new InvalidOperationException("DSH 会话已有工作台请求 " + sessionId);
        try
        {
            var ContentList = new List<object>();
            if (Request.ProviderPrompt.Length != 0) ContentList.Add(new { type = "text", text = Request.ProviderPrompt });
            foreach (var Attachment in Request.Attachments)
            {
                string data = await Attachment.ReadBase64Async(Cancellation).ConfigureAwait(false);
                ContentList.Add(new { type = "image", mediaType = Attachment.MimeType, data, name = Attachment.FileName });
            }
            using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
            var Page = await Client.HistoryAsync(sessionId, Cancellation);
            var EventList = DshWorkbenchHistory.PageEvents(Page);
            var LastContext = EventList.LastOrDefault(Event => Event.Text("type") == "request/context");
            Turn.ContextWindow = WorkbenchUsageSamples.Count(LastContext.Field("data"), "contextWindow");
            Turn.Cursor = EventList.Count == 0 ? -1 : DshWorkbenchHistory.Sequence(EventList[^1]);
            using var Observation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation, Turn.ConfirmedCancellation);
            Exception? FollowError = null;
            using (var Follow = new DshWorkbenchFollow())
            {
                try
                {
                    await Follow.OpenAsync(Client.Connection, sessionId, Cancellation);
                }
                catch (Exception Error) when (IsFollowFailure(Error, Cancellation)) { FollowError = Error; }

                await Turn.DispatchGate.WaitAsync(Cancellation);
                try
                {
                    if (!Turn.CancellationAccepted)
                    {
                        if (Request.Cwd.Length != 0)
                        {
                            var Session = await Client.SessionAsync(sessionId, Cancellation);
                            if (Session.Cwd.Length == 0 || !ManagerPaths.Same(Session.Cwd, Request.Cwd))
                                throw new InvalidOperationException("DSH 会话工作目录与当前项目不符 请在 DeepSeek Harness 桌面核对 " + sessionId);
                        }
                        var State = await Client.CallAsync("session/state", new { request = new { sessionId } }, Cancellation);
                        if (DshDesktopClient.HasActiveWork(State)) throw new InvalidOperationException("DSH 会话正在处理其他请求 " + sessionId);
                        // 发起传输前即记录尝试，避免上游已受理但应答丢失时误判为 Failed
                        Turn.PromptSent = true;
                        await Client.PromptAsync(sessionId, Request.ClientRequestId, ContentList, Cancellation);
                    }
                }
                finally { Turn.DispatchGate.Release(); }
                if (!Turn.PromptSent) return await Turn.FinishAsync(eWorkbenchCommandState.Cancelled);
                await Turn.StartedAsync();

                Observation.CancelAfter(TimeSpan.FromMinutes(30));
                if (FollowError is null)
                {
                    (eWorkbenchCommandState State, string Error)? Completion = null;
                    try { Completion = await ReadFollowAsync(Follow, Turn, Observation.Token); }
                    catch (Exception Error) when (IsFollowFailure(Error, Observation.Token)) { FollowError = Error; }
                    if (Completion is { } Result) return await Turn.FinishAsync(Result.State, Result.Error);
                }
            }
            var FirstFollowError = FollowError ?? throw new InvalidOperationException("DSH follow 未提供轮次结果 " + sessionId);
            (eWorkbenchCommandState State, string Error)? ReconnectedCompletion = null;
            using (var Follow = new DshWorkbenchFollow())
            {
                try
                {
                    Turn.PrepareFollowReconnect();
                    await Follow.OpenAsync(Client.Connection, sessionId, Observation.Token);
                    ReconnectedCompletion = await ReadFollowAsync(Follow, Turn, Observation.Token);
                }
                catch (Exception Error) when (IsFollowFailure(Error, Observation.Token))
                {
                    LogFallback(sessionId, new AggregateException(FirstFollowError, Error));
                }
            }
            if (ReconnectedCompletion is { } Reconnected)
                return await Turn.FinishAsync(Reconnected.State, Reconnected.Error);
            await Turn.PublishHistoryFallbackAsync();
            var (eTerminalState, Detail) = await ReadUntilEndAsync(Client, sessionId, Turn, Observation.Token);
            return await Turn.FinishAsync(eTerminalState, Detail);
        }
        catch (Exception Error)
        {
            if (Turn.RemovedFromQueue) return await Turn.FinishAsync(eWorkbenchCommandState.Cancelled);
            return await Turn.FinishObservationErrorAsync("DSH", Error, Turn.PromptSent, Turn.CancellationAccepted, Cancellation);
        }
        finally
        {
            await Turn.DispatchGate.WaitAsync();
            try
            {
                ActiveTurnDict.TryRemove(sessionId, out _);
                Turn.FinishObservation();
            }
            finally { Turn.DispatchGate.Release(); }
        }
    }

    public async Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
    {
        string sessionId = RequireSession(Seat);
        if (ActiveTurnDict.TryGetValue(sessionId, out var Turn))
        {
            if (ClientRequestId is not null && ClientRequestId != Turn.Id)
                throw new InvalidOperationException("DSH 当前轮次属于其他请求 " + sessionId);
            await Turn.DispatchGate.WaitAsync(Cancellation);
            try
            {
                if (Turn.ObservationFinished || Turn.CancellationAccepted) return;
                if (Turn.PromptSent)
                {
                    using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
                    bool removedFromQueue = await Client.CancelRequestWithOutcomeAsync(sessionId, Turn.Id, Cancellation);
                    // 已从队列移除的未开始请求直接结束为 Cancelled；活跃轮次保留宽限期继续观察原生 turn/end
                    Turn.AcceptCancellation(Immediate: removedFromQueue, RemovedFromQueue: removedFromQueue);
                }
                else
                {
                    Turn.AcceptCancellation(Immediate: true);
                }
            }
            finally { Turn.DispatchGate.Release(); }
            return;
        }

        using var ExternalClient = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
        if (!string.IsNullOrWhiteSpace(ClientRequestId))
            await ExternalClient.CancelRequestAsync(sessionId, ClientRequestId, Cancellation);
        else
            await ExternalClient.StopSessionAsync(sessionId, Cancellation);
    }

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId,
        eWorkbenchApprovalDecision Decision, CancellationToken Cancellation) =>
        throw new NotSupportedException("请在 DeepSeek Harness 桌面处理工具审批");
    #endregion

    #region Connection and fallback
    public void Dispose() => LaunchGate.Dispose();

    private static async Task<(eWorkbenchCommandState State, string Error)> ReadFollowAsync(
        DshWorkbenchFollow Follow, DshWorkbenchTurn Turn, CancellationToken Cancellation)
    {
        while (true)
        {
            var Frame = await Follow.ReadAsync(Cancellation);
            var Completion = await Turn.ObserveFollowAsync(Frame);
            if (Completion is { } Result) return Result;
        }
    }

    private static async Task<(bool Ready, string Detail)> CheckAsync(DshSettings Settings, CancellationToken Cancellation)
    {
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var Client = new DshDesktopClient(await DshWebRuntime.EnsureAsync(Settings, Timeout.Token));
            await Client.CallAsync("session/list", new { _request = new { } }, Timeout.Token);
            return (true, "DSH 本机服务已连接");
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            return (false, Error is OperationCanceledException ? "DSH 桌面服务探测超时" : Error.Message);
        }
    }

    private static async Task<(eWorkbenchCommandState State, string Error)> ReadUntilEndAsync(
        DshDesktopClient Client, string SessionId, DshWorkbenchTurn Turn, CancellationToken Cancellation)
    {
        var FindInputUntil = DateTimeOffset.UtcNow.AddSeconds(20);
        int transportFailures = 0;
        while (true)
        {
            List<JsonElement> EventList;
            try
            {
                EventList = await DshWorkbenchHistory.ReadAsync(Client, SessionId, Turn.Cursor, Cancellation);
                transportFailures = 0;
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested && transportFailures < 2 &&
                Error is (HttpRequestException or OperationCanceledException))
            {
                transportFailures++;
                await Task.Delay(350, Cancellation);
                continue;
            }
            foreach (var Event in EventList)
            {
                var Completion = await Turn.ObserveDurableAsync(Event);
                if (Completion is { } Result) return Result;
            }
            if (!Turn.HasNativeTurn && DateTimeOffset.UtcNow >= FindInputUntil)
            {
                var State = await Client.CallAsync("session/state", new { request = new { sessionId = SessionId } }, Cancellation);
                if (!DshDesktopClient.HasActiveWork(State))
                    throw new IOException("DSH 桌面已空闲 但历史中尚未找到原请求 " + Turn.Id);
            }
            await Task.Delay(350, Cancellation);
        }
    }

    private static bool IsFollowFailure(Exception Error, CancellationToken Cancellation) =>
        !Cancellation.IsCancellationRequested && Error is (WebSocketException or HttpRequestException or
            IOException or InvalidDataException or JsonException or KeyNotFoundException or FormatException or OperationCanceledException);

    private static void LogFallback(string SessionId, Exception Error) =>
        Program.LogError(new IOException("DSH follow 重连失败 已切换到持久历史补齐 " + SessionId, Error));

    private static void RequireInstance(string InstanceId)
    {
        if (InstanceId != DshRelayRunner.InstanceId) throw new ArgumentException("未知 DSH 实例 " + InstanceId, nameof(InstanceId));
    }

    private static string RequireSession(WorkbenchSeatSession Seat) =>
        Seat.ExternalSessionId is { Length: > 0 } Id ? Id : throw new InvalidOperationException("工作台席位缺少 DSH 会话 ID " + Seat.Id);
    #endregion
}
