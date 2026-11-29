using System.Collections.Concurrent;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed class AntigravityWorkbenchProvider : IWorkbenchProvider
{
    public Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        RequireInstance(Seat.InstanceId);
        return AntigravitySessionLifecycle.ApplyAsync(Seat, Action, Cancellation);
    }

    private static readonly WorkbenchProviderCapabilities Capabilities = new(
        eWorkbenchStreamMode.Snapshot, true, false, true, false, false, true, "本机未归档 Cascade 会话", true);
    private readonly ConcurrentDictionary<string, AntigravityTurn> ActiveTurnDict = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim LaunchGate = new(1);
    private readonly CliWorkbenchTurns CliTurns = new();
    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Antigravity;

    private sealed class AntigravityTurn(WorkbenchSendRequest Request, Func<WorkbenchProviderEvent, Task> OnEvent)
        : DesktopWorkbenchTurn(Request, OnEvent)
    {
        private volatile bool Cancelled;
        public int Offset { get; set; }
        public bool PromptSent { get; set; }
        public bool CancellationAccepted => Cancelled;
        public SemaphoreSlim DispatchGate { get; } = new(1);
        public void AcceptCancellation() => Cancelled = true;
    }

    #region Targets and sessions
    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        var eAvailability = eWorkbenchAvailability.Offline;
        string detail;
        AntigravityWorkbenchModels? Models = null;
        WorkbenchTargetQuota? Quota = null;
        using var Discovery = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Discovery.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var Client = await Task.Run(AntigravityDesktopClient.TryConnect, Discovery.Token).ConfigureAwait(false);
            if (Client is null)
            {
                using var Cli = await AntigravityAcpClient.OpenAsync(Cancellation);
                await Cli.SessionsAsync(Cancellation);
                return [new(AntigravityRelayRunner.InstanceId, Kind, AntigravityRelayRunner.InstanceId, AntigravityRelayRunner.Name,
                    "AG", "#4285F4", eWorkbenchAvailability.Ready, "Antigravity CLI · ACP", "", [], [],
                    Capabilities with { StreamMode = eWorkbenchStreamMode.Delta, SupportsImages = true, SupportsApprovals = true },
                    "/avatars/gemini.png")];
            }
            var Status = await Client.UserStatusAsync(Discovery.Token).ConfigureAwait(false);
            eAvailability = Status.ValueKind == JsonValueKind.Object ? eWorkbenchAvailability.Ready : eWorkbenchAvailability.NeedsLogin;
            detail = eAvailability == eWorkbenchAvailability.Ready ? "Antigravity App 已登录 " + Client.Version : "请登录 Antigravity App";
            if (eAvailability == eWorkbenchAvailability.Ready)
            {
                var QuotaTask = ReadQuotaSummaryAsync(Client, Discovery.Token);
                using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
                Deadline.CancelAfter(TimeSpan.FromSeconds(4));
                JsonElement Config = default;
                try
                {
                    Config = await Client.ModelConfigAsync(Deadline.Token).ConfigureAwait(false);
                    Models = new(Config);
                }
                catch (Exception Error) when (!Cancellation.IsCancellationRequested)
                {
                    detail += " · 模型目录不可用 " + Error.Message;
                }
                Quota = WorkbenchQuotaReader.ReadAntigravity(Status, await QuotaTask.ConfigureAwait(false), Config, DateTimeOffset.UtcNow);
            }
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            detail = Error is OperationCanceledException ? "Antigravity App 桌面服务探测超时" : Error.Message;
        }
        return [new(AntigravityRelayRunner.InstanceId, Kind, AntigravityRelayRunner.InstanceId, AntigravityRelayRunner.Name,
            "AG", "#4285F4", eAvailability, detail, Models?.DefaultModel ?? "", Models?.ModelList ?? [], Models?.ThinkingList ?? [],
            Capabilities with { SupportsModelSelection = Models?.ModelList.Count > 0, SupportsThinking = Models?.ThinkingList.Count > 0,
                SupportsImages = Models?.SupportsImages == true },
            "/avatars/gemini.png", Models?.DefaultThinking, Models?.ModelThinkingDict, Models?.AliasDict, Quota)];

        async Task<JsonElement> ReadQuotaSummaryAsync(AntigravityDesktopClient Client, CancellationToken QuotaDeadline)
        {
            try { return await Client.QuotaSummaryAsync(QuotaDeadline).ConfigureAwait(false); }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceWarning("Workbench Antigravity quota: {0}", Error.GetType().Name);
                return default;
            }
        }
    }

    public async Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        await LaunchGate.WaitAsync(Cancellation);
        try
        {
            DesktopAppLauncher.Open("Antigravity", "antigravity",
                PathValue => File.Exists(Path.Combine(Path.GetDirectoryName(PathValue)!, "resources", "bin", "language_server.exe")));
        }
        finally { LaunchGate.Release(); }
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(
        ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        return (await AntigravityAcpClient.ListAvailableAsync(Cancellation)).Where(Session =>
            string.IsNullOrWhiteSpace(CwdFilter) || Session.Cwd.Length != 0 && ManagerPaths.Same(Session.Cwd, CwdFilter))
            .Select(Session => new WorkbenchExternalSession(Session.Id, Session.Title, Session.Cwd, Session.Running, Session.UpdatedAt)).ToList();
    }

    public async Task<WorkbenchExternalSession> CreateSessionAsync(
        ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        using var Client = AntigravityDesktopClient.TryConnect();
        if (Client is null)
        {
            using var Cli = await AntigravityAcpClient.OpenAsync(Cancellation);
            string sessionId = await Cli.CreateAsync(Cwd, Cancellation);
            return new(sessionId, Title, Cwd, false, DateTimeOffset.UtcNow);
        }
        string id = Guid.NewGuid().ToString("D");
        string cwd = Cwd.Length == 0 ? "" : ManagerPaths.Normalize(Cwd);
        await Client.CreateAsync(id, Title, cwd, Cancellation);
        return new(id, Title, cwd, false, DateTimeOffset.UtcNow);
    }

    public bool SupportsEagerSessionCreation => true;

    public async Task<WorkbenchExternalSession?> MaterializeSessionAsync(ManagerSettings Settings, string InstanceId, string Title,
        string Cwd, string Model, string Thinking, CancellationToken Cancellation) =>
        await CreateSessionAsync(Settings, InstanceId, Title, Cwd, Model, Thinking, Cancellation).ConfigureAwait(false);

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        string id = RequireSession(Seat);
        using var Client = AntigravityDesktopClient.TryConnect();
        if (Client is null)
        {
            using var Cli = await AntigravityAcpClient.OpenAsync(Cancellation);
            var Session = (await Cli.SessionsAsync(Cancellation)).Single(Item => Item.Id == id);
            return await Cli.HistoryAsync(Seat.Id, id, Session.Cwd, Cancellation);
        }
        var Snapshot = await Client.TrajectoryAsync(id, Cancellation);
        var StepList = await Client.StepsAsync(id, 0, AntigravityDesktopClient.StepCount(Snapshot), false, Cancellation);
        return AntigravityWorkbenchHistory.Project(Seat.Id, StepList);
    }

    internal async Task<List<WorkbenchTranscriptItem>> LoadChildHistoryAsync(WorkbenchSeatSession Parent, string ChildId, CancellationToken Cancellation)
    {
        string parentId = RequireSession(Parent);
        using var Client = AntigravityDesktopClient.Connect();
        var Snapshot = await Client.TrajectoryAsync(ChildId, Cancellation).ConfigureAwait(false);
        string reportedParent = Snapshot.DesktopField("trajectory").DesktopField("metadata").DesktopText("parentConversationId");
        if (!parentId.Equals(reportedParent, StringComparison.OrdinalIgnoreCase)) return [];
        var StepList = await Client.StepsAsync(ChildId, 0, AntigravityDesktopClient.StepCount(Snapshot), false, Cancellation).ConfigureAwait(false);
        return AntigravityWorkbenchHistory.Project(Parent.Id, StepList);
    }
    #endregion

    #region Turns
    public async Task<WorkbenchAttachmentValidationError?> ValidateAttachmentsAsync(
        ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request, CancellationToken Cancellation)
    {
        using var Client = AntigravityDesktopClient.TryConnect();
        if (Client is null) return null;
        var Models = new AntigravityWorkbenchModels(await Client.ModelConfigAsync(Cancellation).ConfigureAwait(false));
        var Model = Request.Model.Length != 0 ? Models.FindVariant(Request.Model, Request.Thinking)
            : await ResolveTurnModelAsync(Client, Models, Seat.ExternalSessionId, Request, null, Cancellation).ConfigureAwait(false);
        return Models.ValidateImages(Model, Request.Attachments.Select(Attachment => Attachment.MimeType));
    }

    public async Task<WorkbenchCommandReceipt> SendMessageAsync(
        ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request,
        Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        string id = RequireSession(Seat);
        using var Client = AntigravityDesktopClient.TryConnect();
        if (Client is null)
        {
            return await CliTurns.RunAsync(Seat, Request, OnEvent, async Turn =>
            {
                using var Cli = await AntigravityAcpClient.OpenAsync(Turn.Token);
                var ContentList = new List<object>();
                if (Request.ProviderPrompt.Length != 0) ContentList.Add(new { type = "text", text = Request.ProviderPrompt });
                foreach (var Attachment in Request.Attachments)
                    ContentList.Add(new { type = "image", data = await Attachment.ReadBase64Async(Turn.Token), mimeType = Attachment.MimeType });
                var Stream = Cli.Stream(Turn, CliTurns);
                var eState = await Cli.PromptAsync(id, Request.Cwd, ContentList, Request.Model, Request.Thinking,
                    Turn.StartedAsync, Message => Stream.ReadAsync(Message, Turn.Token), Turn.Token, Stream.ReportPromptUsageAsync);
                await Stream.FinishChunkAsync();
                return eState;
            }, Cancellation);
        }
        var Turn = new AntigravityTurn(Request, OnEvent);
        if (!ActiveTurnDict.TryAdd(id, Turn)) throw new InvalidOperationException("Antigravity 会话已有工作台请求 " + id);
        try
        {
            var Before = await Client.TrajectoryAsync(id, Cancellation);
            if (Request.Cwd.Length != 0)
            {
                string actualCwd = AntigravityDesktopClient.Workspace(Before);
                if (actualCwd.Length == 0 || !ManagerPaths.Same(actualCwd, Request.Cwd))
                    throw new InvalidOperationException("Antigravity 会话工作目录为空或与当前工作区不符，禁止跨项目写入 " + id);
            }
            if (!AntigravityDesktopClient.IsIdle(Before)) throw new InvalidOperationException("Antigravity 桌面会话正在执行 " + id);
            Turn.Offset = AntigravityDesktopClient.StepCount(Before);
            AntigravityWorkbenchModels? Models = Request.Model.Length != 0 || Request.Thinking.Length != 0 || Request.Attachments.Count != 0
                ? new(await Client.ModelConfigAsync(Cancellation)) : null;
            var Model = await ResolveTurnModelAsync(Client, Models, id, Request, Turn.Offset, Cancellation).ConfigureAwait(false);
            if (Request.Attachments.Count != 0 && Models!.ValidateImages(Model, Request.Attachments.Select(Attachment => Attachment.MimeType)) is { } ImageError)
                throw new NotSupportedException(ImageError.Message);
            var MediaList = new List<AntigravityPromptMedia>();
            foreach (var Attachment in Request.Attachments)
            {
                string data = await Attachment.ReadBase64Async(Cancellation).ConfigureAwait(false);
                MediaList.Add(new(Attachment.MimeType, data, Attachment.FileName));
            }

            await Turn.DispatchGate.WaitAsync(Cancellation);
            try
            {
                if (!Turn.CancellationAccepted)
                {
                    var Check = await Client.TrajectoryAsync(id, Cancellation);
                    if (!AntigravityDesktopClient.IsIdle(Check) || AntigravityDesktopClient.StepCount(Check) != Turn.Offset)
                        throw new InvalidOperationException("Antigravity 会话在发送前已变化 " + id);
                    // 发起传输前即记录尝试，避免上游已受理但应答丢失时误判为 Failed
                    Turn.PromptSent = true;
                    await Client.PromptAsync(id, Request.ClientRequestId, Request.ProviderPrompt, Model, MediaList, Cancellation);
                }
            }
            finally { Turn.DispatchGate.Release(); }
            if (!Turn.PromptSent) return await Turn.FinishAsync(eWorkbenchCommandState.Cancelled);
            await Turn.StartedAsync();

            using var Observation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Observation.CancelAfter(TimeSpan.FromMinutes(30));
            var (eState, Error) = await ReadUntilSettledAsync(Client, id, Seat.Id, Turn, Observation.Token);
            return await Turn.FinishAsync(eState, Error);
        }
        catch (Exception Error)
        {
            return await Turn.FinishObservationErrorAsync("Antigravity", Error, Turn.PromptSent, Turn.CancellationAccepted, Cancellation);
        }
        finally { ActiveTurnDict.TryRemove(id, out _); }
    }

    private static async Task<JsonElement> ResolveTurnModelAsync(AntigravityDesktopClient Client, AntigravityWorkbenchModels? Models,
        string? SessionId, WorkbenchSendRequest Request, int? StepCount, CancellationToken Cancellation)
    {
        if (Request.Model.Length != 0) return Models!.Resolve(Request.Model, Request.Thinking);
        if (string.IsNullOrEmpty(SessionId)) return Models!.DefaultModel.Length == 0 ? default : Models.Resolve(Models.DefaultModel, Request.Thinking);
        int stepCount = StepCount ?? AntigravityDesktopClient.StepCount(await Client.TrajectoryAsync(SessionId, Cancellation).ConfigureAwait(false));
        int lastInput = stepCount == 0 ? -1 : await LastInputAsync(Client, SessionId, Cancellation).ConfigureAwait(false);
        var Model = await Client.ModelAsync(SessionId, lastInput, stepCount, Cancellation).ConfigureAwait(false);
        return Request.Thinking.Length == 0 ? Model : Models!.Resolve(Models.ModelId(Model), Request.Thinking);
    }

    public async Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
    {
        string id = RequireSession(Seat);
        if (CliTurns.IsRunning(Seat.InstanceId, id))
        {
            await CliTurns.CancelAsync(Seat, ClientRequestId, Cancellation);
            return;
        }
        if (ActiveTurnDict.TryGetValue(id, out var Turn))
        {
            if (ClientRequestId is not null && ClientRequestId != Turn.Id)
                throw new InvalidOperationException("Antigravity 当前轮次属于其他请求 " + id);
            await Turn.DispatchGate.WaitAsync(Cancellation);
            try
            {
                if (Turn.CancellationAccepted) return;
                if (!Turn.PromptSent || await CancelOwnedAsync(id, Turn.Id, Turn.Offset, Cancellation))
                    Turn.AcceptCancellation();
            }
            finally { Turn.DispatchGate.Release(); }
            return;
        }

        if (!string.IsNullOrWhiteSpace(ClientRequestId))
        {
            await CancelOwnedAsync(id, ClientRequestId, null, Cancellation);
            return;
        }
        using var Client = AntigravityDesktopClient.Connect();
        await Client.CancelAsync(id, Cancellation);
    }

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId,
        eWorkbenchApprovalDecision Decision, CancellationToken Cancellation) =>
        CliTurns.IsRunning(Seat.InstanceId, RequireSession(Seat)) ? CliTurns.RespondAsync(Seat, ApprovalId, Decision, Cancellation)
            : throw new NotSupportedException("请在 Antigravity App 处理工具审批");

    private static async Task<bool> CancelOwnedAsync(string Id, string RequestId, int? Offset, CancellationToken Cancellation)
    {
        using var Client = AntigravityDesktopClient.Connect();
        var Deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (true)
        {
            var Snapshot = await Client.TrajectoryAsync(Id, Cancellation);
            bool idle = AntigravityDesktopClient.IsIdle(Snapshot);
            if (idle && Offset is null) return false;
            int end = AntigravityDesktopClient.StepCount(Snapshot);
            int start = Offset ?? await LastInputAsync(Client, Id, Cancellation);
            if (start >= 0 && start < end)
            {
                var StepList = await Client.StepsAsync(Id, start, Offset.HasValue ? end : start + 1, false, Cancellation);
                var LastInput = StepList.LastOrDefault(AntigravityWorkbenchHistory.IsUserInput);
                if (LastInput.ValueKind == JsonValueKind.Object)
                {
                    if (AntigravityWorkbenchHistory.RequestId(LastInput) != RequestId)
                        throw new InvalidOperationException("Antigravity 活动轮次属于其他请求 " + Id);
                    if (idle) return false;
                    await Client.CancelAsync(Id, Cancellation);
                    return true;
                }
            }
            if (DateTimeOffset.UtcNow >= Deadline) throw new InvalidOperationException("无法确认 Antigravity 活动轮次属于请求 " + RequestId);
            await Task.Delay(200, Cancellation);
        }
    }
    #endregion

    #region Snapshot observation
    private static async Task<(eWorkbenchCommandState State, string Error)> ReadUntilSettledAsync(
        AntigravityDesktopClient Client, string Id, string SeatId, AntigravityTurn Turn, CancellationToken Cancellation)
    {
        var StepDict = new Dictionary<int, string>();
        var PendingHashList = new HashSet<int>();
        var FailureDict = new SortedDictionary<int, string>();
        var CancelledHashList = new HashSet<int>();
        var FindInputUntil = DateTimeOffset.UtcNow.AddSeconds(15);
        int? inputIndex = null;
        int previousEnd = Turn.Offset;
        int stablePolls = 0;
        while (true)
        {
            var Snapshot = await Client.TrajectoryAsync(Id, Cancellation);
            int end = AntigravityDesktopClient.StepCount(Snapshot);
            if (end < previousEnd) throw new InvalidDataException("Antigravity 观察期间步骤数量减少 " + Id);
            int start = Math.Max(Turn.Offset, previousEnd - 4);
            if (PendingHashList.Count != 0) start = Math.Min(start, PendingHashList.Min());
            var StepList = await Client.StepsAsync(Id, start, end, false, Cancellation);
            bool changed = end != previousEnd;
            for (int stepIndex = 0; stepIndex < StepList.Count; stepIndex++)
            {
                var Step = StepList[stepIndex];
                int index = start + stepIndex;
                if (AntigravityWorkbenchHistory.IsUserInput(Step))
                {
                    string requestId = AntigravityWorkbenchHistory.RequestId(Step);
                    if (inputIndex is { } Owned && index > Owned)
                        throw new InvalidOperationException("Antigravity 本轮尚未收敛 桌面已收到下一条用户输入 " + Id);
                    if (requestId == Turn.Id) inputIndex = index;
                    continue;
                }
                if (inputIndex is not { } Input || index < Input) continue;

                string shape = Step.GetRawText();
                if (StepDict.GetValueOrDefault(index) == shape) continue;
                StepDict[index] = shape;
                changed = true;
                var eStatus = AntigravityWorkbenchHistory.Status(Step);
                if (eStatus is eWorkbenchItemStatus.Pending or eWorkbenchItemStatus.Running) PendingHashList.Add(index);
                else PendingHashList.Remove(index);
                if (eStatus == eWorkbenchItemStatus.Cancelled) CancelledHashList.Add(index);
                else CancelledHashList.Remove(index);
                string failure = AntigravityWorkbenchHistory.Failure(Step);
                if (failure.Length != 0) FailureDict[index] = failure;
                else FailureDict.Remove(index);
                var ItemList = AntigravityWorkbenchHistory.Items(Step, index, SeatId, Turn.Id).ToList();
                foreach (var Item in ItemList)
                {
                    bool deltas = Item.Kind is eWorkbenchItemKind.AssistantMessage or eWorkbenchItemKind.Reasoning;
                    await Turn.PublishAsync(Item, AppendText: deltas && Item.Status == eWorkbenchItemStatus.Streaming);
                }
                string itemId = AntigravityWorkbenchHistory.ItemId(index);
                foreach (string candidateId in new[] { itemId, itemId + "-reasoning" })
                {
                    if (Turn.FindItem(candidateId) is { } Previous &&
                        Previous.Kind is (eWorkbenchItemKind.AssistantMessage or eWorkbenchItemKind.Reasoning) &&
                        ItemList.All(Item => Item.ItemId != candidateId))
                        await Turn.PublishAsync(Previous with { Text = "", Status = eStatus, UpdatedAt = DateTimeOffset.UtcNow });
                }
            }
            previousEnd = end;

            bool idle = AntigravityDesktopClient.IsIdle(Snapshot);
            if (idle && inputIndex is null && DateTimeOffset.UtcNow >= FindInputUntil)
                throw new IOException("Antigravity 桌面步骤中尚未找到原请求 " + Turn.Id);
            stablePolls = idle && !changed && PendingHashList.Count == 0 ? stablePolls + 1 : 0;
            if (stablePolls >= 2 && inputIndex.HasValue)
            {
                if (Turn.CancellationAccepted || CancelledHashList.Count != 0) return (eWorkbenchCommandState.Cancelled, "");
                if (FailureDict.Count != 0) return (eWorkbenchCommandState.Failed, FailureDict.Last().Value);
                return (eWorkbenchCommandState.Completed, "");
            }
            await Task.Delay(350, Cancellation);
        }
    }
    #endregion

    #region Connection
    public void Dispose() { CliTurns.Dispose(); LaunchGate.Dispose(); }

    private static async Task<int> LastInputAsync(AntigravityDesktopClient Client, string SessionId, CancellationToken Cancellation) =>
        (await Client.SessionsAsync(Cancellation)).Single(Session => Session.Id == SessionId).LastInput;

    private static void RequireInstance(string InstanceId)
    {
        if (InstanceId != AntigravityRelayRunner.InstanceId) throw new ArgumentException("未知 Antigravity 实例 " + InstanceId, nameof(InstanceId));
    }

    private static string RequireSession(WorkbenchSeatSession Seat) =>
        Seat.ExternalSessionId is { Length: > 0 } Id ? Id : throw new InvalidOperationException("工作台席位缺少 Antigravity 会话 ID " + Seat.Id);
    #endregion
}
