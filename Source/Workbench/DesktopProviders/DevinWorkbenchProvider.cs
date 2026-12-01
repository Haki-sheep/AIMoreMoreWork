using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed class DevinWorkbenchProvider : IWorkbenchProvider
{
    public const string Instance = "devin";
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(15);
    private readonly object LifecycleGate = new();
    private readonly Dictionary<string, JsonRpcStdioClient> FreshSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveTurn> Active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingApproval> Approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> SessionDirectories = new(StringComparer.Ordinal);
    private readonly DevinConnection Connection;
    private readonly Func<CancellationToken, Task<DevinAcpProbeResult>>? ProbeAcpOverride;
    private readonly SemaphoreSlim StatusGate = new(1, 1);
    private WorkbenchDevinConnectionStatus? StatusCache;
    private DateTimeOffset StatusCacheAt;
    private bool Disposed;

    public DevinWorkbenchProvider(DevinConnectionOptions? Options = null)
    {
        Options ??= DevinConnectionOptions.Default;
        Connection = new(Options);
        ProbeAcpOverride = Options.ProbeAcp;
    }

    private sealed record ActiveTurn(string SeatId, string RequestId, JsonRpcStdioClient Client,
        CancellationTokenSource ApprovalLifetime)
    {
        public SemaphoreSlim DispatchGate { get; } = new(1, 1);
        public bool PromptStarted { get; set; }
        public bool CancelRequested { get; set; }
        public bool Finished { get; set; }
    }
    private sealed record PendingApproval(string SeatId, TaskCompletionSource<eWorkbenchApprovalDecision> Decision);

    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Devin;

    public async Task<WorkbenchDevinConnectionStatus> ReadConnectionStatusAsync(CancellationToken Cancellation, bool Refresh = false)
    {
        if (!Refresh && StatusCache is not null && DateTimeOffset.UtcNow - StatusCacheAt < TimeSpan.FromSeconds(20))
            return StatusCache;
        await StatusGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            if (!Refresh && StatusCache is not null && DateTimeOffset.UtcNow - StatusCacheAt < TimeSpan.FromSeconds(20))
                return StatusCache;
            var status = await BuildConnectionStatusAsync(Cancellation, Refresh).ConfigureAwait(false);
            StatusCache = status;
            StatusCacheAt = DateTimeOffset.UtcNow;
            return status;
        }
        finally { StatusGate.Release(); }
    }

    private async Task<WorkbenchDevinConnectionStatus> BuildConnectionStatusAsync(CancellationToken Cancellation, bool Refresh)
    {
        IDevinCli cli;
        try { cli = Connection.LocateCli(); }
        catch (DevinException error) when (error.Code is "cli_missing" or "cli_layout_mismatch" or "cli_config_invalid")
        {
            return new(null, "none", null, "cliMissing", eWorkbenchAvailability.Unavailable, error.Message, "", false, "none",
                error.Message, false, false, null, "", false);
        }

        string loginCommand = "\"" + cli.Path + "\" auth login";
        var login = Connection.LoginSnapshot();
        if (login?.State == "loginPending")
        {
            return new(cli.Path, cli.Source, cli.DesktopPath, "loginPending", eWorkbenchAvailability.NeedsLogin,
                login.Detail, "", false, "none", "", false, true, login.LoginUrl, loginCommand, false);
        }

        string version;
        try { version = await Connection.ReadVersionAsync(cli, Refresh, Cancellation).ConfigureAwait(false); }
        catch (Exception error) when (!Cancellation.IsCancellationRequested)
        {
            return new(cli.Path, cli.Source, cli.DesktopPath, "offline", eWorkbenchAvailability.Offline,
                "Devin CLI 无响应，请重试或打开 Devin Desktop", "", false, "none", SafeDetail(error), true, false,
                login?.LoginUrl, loginCommand, false);
        }

        bool environmentCredential = !string.IsNullOrWhiteSpace(Connection.ReadEnvironment("WINDSURF_API_KEY"));
        bool? loggedIn = null;
        if (!environmentCredential)
        {
            loggedIn = await Connection.ReadLoggedInAsync(cli, Refresh, Cancellation).ConfigureAwait(false);
            if (loggedIn == false)
            {
                string detail = login?.State == "failed" ? login.Detail : "需要登录 Devin。点「登录 Devin」会在浏览器完成授权。";
                if (login?.State is "cancelled" or "timeout") detail = login.Detail;
                return new(cli.Path, cli.Source, cli.DesktopPath, "needsLogin", eWorkbenchAvailability.NeedsLogin,
                    detail, version, false, "none", "", true, false, null, loginCommand, false);
            }
            if (loggedIn is null)
            {
                return new(cli.Path, cli.Source, cli.DesktopPath, "offline", eWorkbenchAvailability.Offline,
                    "Devin CLI 登录态探测失败，请重试或打开 Devin Desktop", version, false, "none", "", true, false,
                    null, loginCommand, false);
            }
        }

        try
        {
            string agentVersion;
            if (ProbeAcpOverride is not null)
            {
                var probe = await ProbeAcpOverride(Cancellation).ConfigureAwait(false);
                if (!probe.CanReuse) throw new NotSupportedException("Devin ACP 版本缺少会话加载或列表能力");
                agentVersion = probe.Version;
            }
            else
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
                deadline.CancelAfter(ControlTimeout);
                using var client = Connect("", deadline.Token);
                var init = await InitializeAsync(client, deadline.Token).ConfigureAwait(false);
                if (!CanReuse(init)) throw new NotSupportedException("Devin ACP 版本缺少会话加载或列表能力");
                agentVersion = init.DesktopField("agentInfo").DesktopText("version");
            }
            if (agentVersion.Length != 0) version = agentVersion;
            string state = environmentCredential ? "envCredential" : "ready";
            string detail = environmentCredential
                ? "凭据来自 WINDSURF_API_KEY（环境变量） · Devin ACP " + version
                : "Devin ACP " + version + " · 会话在本地 ACP 进程运行";
            return new(cli.Path, cli.Source, cli.DesktopPath, state, eWorkbenchAvailability.Ready, detail, version,
                loggedIn == true, environmentCredential ? "environment" : "cli", "", false, false, null, loginCommand, false);
        }
        catch (NotSupportedException error)
        {
            return new(cli.Path, cli.Source, cli.DesktopPath, "incompatible", eWorkbenchAvailability.Unavailable,
                error.Message, version, loggedIn == true, environmentCredential ? "environment" : "cli", "", false, false,
                null, loginCommand, false);
        }
        catch (Exception error) when (!Cancellation.IsCancellationRequested)
        {
            return new(cli.Path, cli.Source, cli.DesktopPath, "offline", eWorkbenchAvailability.Offline,
                "Devin ACP 无响应，请重试或打开 Devin Desktop", version, loggedIn == true,
                environmentCredential ? "environment" : "cli", SafeDetail(error), false, false, null, loginCommand, false);
        }
    }

    public async Task<WorkbenchDevinConnectionStatus> LoginAsync(CancellationToken Cancellation)
    {
        var snapshot = Connection.StartLogin();
        InvalidateStatus();
        _ = snapshot.Completion.ContinueWith(_ => InvalidateStatus(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await ReadConnectionStatusAsync(Cancellation, Refresh: true).ConfigureAwait(false);
    }

    public async Task<WorkbenchDevinConnectionStatus> CancelLoginAsync(CancellationToken Cancellation)
    {
        Connection.CancelLogin();
        InvalidateStatus();
        await Task.Delay(150, Cancellation).ConfigureAwait(false);
        return await ReadConnectionStatusAsync(Cancellation, Refresh: true).ConfigureAwait(false);
    }

    private void InvalidateStatus()
    {
        StatusCache = null;
        StatusCacheAt = DateTimeOffset.MinValue;
    }

    private static string SafeDetail(Exception Error)
    {
        string detail = Error.Message.ReplaceLineEndings(" ").Trim();
        return detail.Length <= 180 ? detail : detail[..180] + "…";
    }

    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        var status = await ReadConnectionStatusAsync(Cancellation).ConfigureAwait(false);
        bool canReuse = status.State is "ready" or "envCredential";
        return [new(Instance, Kind, Instance, "Devin Local（ACP）", "DV", "#6252a6", status.Availability, status.StatusDetail, "", [], [],
            new(eWorkbenchStreamMode.Delta, false, true, true, false, false, canReuse, "Devin Local ACP 会话", true))];
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId,
        string? CwdFilter, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        using var client = Connect(CwdFilter ?? "", Cancellation);
        RequireReuse(await InitializeAsync(client, Cancellation));
        var sessions = new List<WorkbenchExternalSession>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string cursor = "";
        do
        {
            var args = new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(CwdFilter)) args["cwd"] = CwdFilter;
            if (cursor.Length != 0) args["cursor"] = cursor;
            var result = await client.RequestAsync("session/list", args, Cancellation, ControlTimeout);
            foreach (var row in result.DesktopField("sessions").ArrayItems())
            {
                string id = row.DesktopText("sessionId");
                string cwd = row.DesktopText("cwd");
                if (id.Length == 0 || cwd.Length == 0 ||
                    !string.IsNullOrWhiteSpace(CwdFilter) && !ManagerPaths.Same(CwdFilter, cwd)) continue;
                SessionDirectories[id] = cwd;
                sessions.Add(new(id, DesktopWorkbenchJson.FirstText(row.DesktopText("title"), id), cwd, false,
                    DesktopWorkbenchJson.ReadTimestamp(row.DesktopField("updatedAt"), DateTimeOffset.MinValue)));
            }
            cursor = result.DesktopText("nextCursor");
            if (cursor.Length != 0 && !cursors.Add(cursor)) throw new InvalidDataException("Devin ACP 返回重复分页游标");
        } while (cursor.Length != 0);
        return sessions;
    }

    public async Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title,
        string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        string cwd = OpenCodeWorkbenchProvider.RequireDirectory(Cwd);
        var client = Connect(cwd, Cancellation);
        try
        {
            RequireReuse(await InitializeAsync(client, Cancellation));
            var result = await client.RequestAsync("session/new", new { cwd, mcpServers = Array.Empty<object>() }, Cancellation, ControlTimeout);
            string id = result.DesktopText("sessionId");
            if (id.Length == 0) throw new InvalidDataException("Devin ACP 未返回原生会话 ID");
            lock (LifecycleGate)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                // Devin may persist an empty session only when its first prompt starts.
                FreshSessions.Add(id, client);
                SessionDirectories[id] = cwd;
            }
            return new(id, Title, cwd, false, DateTimeOffset.UtcNow);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task ReleaseUnusedSessionAsync(ManagerSettings Settings, string InstanceId, string ExternalSessionId)
    {
        RequireInstance(InstanceId);
        JsonRpcStdioClient? client;
        lock (LifecycleGate)
        {
            if (FreshSessions.Remove(ExternalSessionId, out client))
                SessionDirectories.TryRemove(ExternalSessionId, out _);
        }
        client?.Dispose();
        return Task.CompletedTask;
    }

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        RequireInstance(Seat.InstanceId);
        string id = SessionId(Seat);
        lock (LifecycleGate)
            if (FreshSessions.ContainsKey(id)) return [];
        if (!SessionDirectories.TryGetValue(id, out string? cwd))
        {
            var sessions = await ListExternalSessionsAsync(Settings, Instance, null, Cancellation);
            cwd = sessions.Find(session => session.ExternalSessionId == id)?.Cwd
                ?? throw new InvalidOperationException("找不到 Devin ACP 原生会话 " + id);
        }
        using var client = Connect(cwd, Cancellation);
        RequireReuse(await InitializeAsync(client, Cancellation));
        using var subscription = client.Subscribe(message => MatchesSession(message, id));
        await LoadAsync(client, id, cwd, Cancellation);
        var items = new List<WorkbenchTranscriptItem>();
        while (subscription.Reader.TryRead(out var message))
        {
            var update = message.Params.DesktopField("update");
            string text = update.DesktopField("content").DesktopText("text");
            switch (update.DesktopText("sessionUpdate"))
            {
                case "user_message_chunk": Append(eWorkbenchItemKind.UserMessage, text); break;
                case "agent_message_chunk": Append(eWorkbenchItemKind.AssistantMessage, text); break;
            }
        }
        return items;

        void Append(eWorkbenchItemKind Kind, string Text)
        {
            if (Text.Length == 0) return;
            if (items.Count != 0 && items[^1].Kind == Kind)
            {
                items[^1] = items[^1] with { Text = items[^1].Text + Text };
                return;
            }
            string itemId = id + ":history:" + items.Count;
            items.Add(new(itemId, Seat.Id, itemId, Kind, eWorkbenchItemStatus.Completed, Text, null, null, 0, Seat.UpdatedAt));
        }
    }

    public async Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat,
        WorkbenchSendRequest Request, Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        RequireInstance(Seat.InstanceId);
        string id = SessionId(Seat);
        string cwd = OpenCodeWorkbenchProvider.RequireDirectory(Request.Cwd);
        var turn = new DesktopWorkbenchTurn(Request, OnEvent);
        bool submitted = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        using var approvalLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        try
        {
            if (SessionDirectories.TryGetValue(id, out var directory) && !ManagerPaths.Same(directory, cwd))
                throw new InvalidOperationException("Devin ACP 原生会话工作目录与目标不一致");
            ActiveTurn active;
            bool fresh;
            lock (LifecycleGate)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                if (Active.ContainsKey(id)) throw new InvalidOperationException("Devin ACP 会话已有 MieDeck 轮次");
                fresh = FreshSessions.Remove(id, out var existing);
                active = new(Seat.Id, Request.ClientRequestId, existing ?? Connect(cwd, deadline.Token), approvalLifetime);
                Active[id] = active;
            }
            using var client = active.Client;
            try
            {
                if (!fresh)
                {
                    RequireReuse(await InitializeAsync(client, deadline.Token));
                    // Subscribe to turn output after the load has replayed history.
                    await LoadAsync(client, id, cwd, deadline.Token);
                }
                await turn.StartedAsync();
                using var subscription = client.Subscribe(message => message.Id.ValueKind is JsonValueKind.Number or JsonValueKind.String
                    || MatchesSession(message, id));
                Task<JsonElement> response;
                await active.DispatchGate.WaitAsync(deadline.Token);
                try
                {
                    if (active.CancelRequested) return await turn.FinishAsync(eWorkbenchCommandState.Cancelled);
                    submitted = active.PromptStarted = true;
                    response = client.RequestAsync("session/prompt",
                        new { sessionId = id, prompt = new[] { new { type = "text", text = Request.ProviderPrompt } } }, deadline.Token);
                }
                finally { active.DispatchGate.Release(); }
                string itemId = turn.Id + ":assistant";
                var reply = new System.Text.StringBuilder();
                try
                {
                    while (!response.IsCompleted)
                    {
                        var ready = subscription.Reader.WaitToReadAsync(deadline.Token).AsTask();
                        if (await Task.WhenAny(response, ready) == response) break;
                        if (!await ready) break;
                        while (subscription.Reader.TryRead(out var message)) await HandleAsync(message);
                    }
                    var result = await response;
                    while (subscription.Reader.TryRead(out var message)) await HandleAsync(message);
                    return result.DesktopText("stopReason") switch
                    {
                        "end_turn" => await turn.FinishAsync(eWorkbenchCommandState.Completed),
                        "cancelled" => await turn.FinishAsync(eWorkbenchCommandState.Cancelled),
                        var reason => await turn.FinishAsync(eWorkbenchCommandState.Failed, "Devin ACP 轮次结束 · " + reason)
                    };
                }
                finally
                {
                    deadline.Cancel();
                    try { await response; } catch (Exception) { /* The observation path reports the failure. */ }
                }

                async Task HandleAsync(JsonRpcStdioClient.Message Message)
                {
                    if (Message.Method == "session/request_permission" && MatchesSession(Message, id))
                    {
                        await HandleApprovalAsync(client, Seat, turn.Id, Message, OnEvent, approvalLifetime.Token, deadline.Token);
                        return;
                    }
                    if (Message.Id.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    {
                        await client.RejectAsync(Message.Id, -32601, "Unsupported ACP client request", deadline.Token);
                        return;
                    }
                    var update = Message.Params.DesktopField("update");
                    if (update.DesktopText("sessionUpdate") != "agent_message_chunk") return;
                    string text = update.DesktopField("content").DesktopText("text");
                    if (text.Length == 0) return;
                    reply.Append(text);
                    await turn.PublishAsync(new(itemId, Seat.Id, turn.Id, eWorkbenchItemKind.AssistantMessage,
                        eWorkbenchItemStatus.Streaming, reply.ToString(), null, null, 0, DateTimeOffset.UtcNow), AppendText: true);
                }
            }
            finally
            {
                await active.DispatchGate.WaitAsync();
                try
                {
                    active.Finished = true;
                    Active.TryRemove(id, out _);
                }
                finally { active.DispatchGate.Release(); }
            }
        }
        catch (DevinApprovalRequiredException error)
        {
            return await turn.FinishAsync(eWorkbenchCommandState.Failed, error.Message);
        }
        catch (CliRpcException error) when (submitted)
        {
            return await turn.FinishAsync(eWorkbenchCommandState.Failed, error.Message);
        }
        catch (Exception error)
        {
            return await turn.FinishObservationErrorAsync("Devin ACP", error, submitted, false, Cancellation);
        }
    }

    private async Task HandleApprovalAsync(JsonRpcStdioClient Client, WorkbenchSeatSession Seat, string TurnId,
        JsonRpcStdioClient.Message Message, Func<WorkbenchProviderEvent, Task> OnEvent,
        CancellationToken ApprovalCancellation, CancellationToken TransportCancellation)
    {
        var id = TurnId + ":approval:" + Message.Id.GetRawText();
        var pending = new PendingApproval(Seat.Id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!Approvals.TryAdd(id, pending)) throw new InvalidDataException("Devin ACP 审批 ID 重复");
        try
        {
            var tool = Message.Params.DesktopField("toolCall");
            var detail = new WorkbenchApprovalDetail(id, "session/request_permission", tool.DesktopText("title"),
                "Devin Local 请求批准本次工具操作", "", "", false, null);
            eWorkbenchApprovalDecision? decision = null;
            if (Seat.Owner != eWorkbenchSeatOwner.Relay)
            {
                await OnEvent(new(TurnId, id, WorkbenchEventTypes.ApprovalRequested, detail));
                try { decision = await pending.Decision.Task.WaitAsync(ApprovalCancellation); }
                catch (OperationCanceledException) when (ApprovalCancellation.IsCancellationRequested) { }
            }
            string option = decision is null ? "" : Message.Params.DesktopField("options").ArrayItems()
                .FirstOrDefault(entry => entry.DesktopText("kind") == (decision == eWorkbenchApprovalDecision.Approve ? "allow_once" : "reject_once"))
                .DesktopText("optionId");
            object outcome = option.Length == 0 ? new { outcome = "cancelled" } : new { outcome = "selected", optionId = option };
            await Client.RespondAsync(Message.Id, new { outcome }, TransportCancellation);
            if (Seat.Owner == eWorkbenchSeatOwner.Relay)
                throw new DevinApprovalRequiredException();
            await OnEvent(new(TurnId, id, WorkbenchEventTypes.ApprovalResolved, detail with { Resolved = true, Decision = decision }));
        }
        finally { Approvals.TryRemove(id, out _); }
    }

    private sealed class DevinApprovalRequiredException : InvalidOperationException
    {
        public DevinApprovalRequiredException() : base("Devin ACP 需要工具审批，请通过工作台发送") { }
    }

    public async Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
    {
        string id = SessionId(Seat);
        if (!Active.TryGetValue(id, out var turn) || turn.SeatId != Seat.Id ||
            ClientRequestId is not null && ClientRequestId != turn.RequestId) return;
        await turn.DispatchGate.WaitAsync(Cancellation);
        try
        {
            if (turn.Finished || turn.CancelRequested) return;
            if (turn.PromptStarted)
                await turn.Client.NotifyAsync("session/cancel", new { sessionId = id }, Cancellation);
            turn.CancelRequested = true;
            turn.ApprovalLifetime.Cancel();
        }
        finally { turn.DispatchGate.Release(); }
    }

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId,
        eWorkbenchApprovalDecision Decision, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (!Approvals.TryGetValue(ApprovalId, out var pending) || pending.SeatId != Seat.Id || !pending.Decision.TrySetResult(Decision))
            throw new InvalidOperationException("此席位没有待处理的 Devin ACP 审批");
        return Task.CompletedTask;
    }

    private static Task<JsonElement> InitializeAsync(JsonRpcStdioClient Client, CancellationToken Cancellation) =>
        Client.RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "MieDeck", version = "2.0.0" } },
            Cancellation, ControlTimeout);

    private static bool CanReuse(JsonElement Init)
    {
        var capabilities = Init.DesktopField("agentCapabilities");
        return Init.DesktopField("protocolVersion").ValueKind == JsonValueKind.Number && Init.GetProperty("protocolVersion").GetInt32() == 1
            && capabilities.DesktopField("loadSession").ValueKind == JsonValueKind.True
            && capabilities.DesktopField("sessionCapabilities").DesktopField("list").ValueKind == JsonValueKind.Object;
    }

    private static void RequireReuse(JsonElement Init)
    {
        if (!CanReuse(Init)) throw new NotSupportedException("Devin ACP 版本缺少会话加载或列表能力");
    }

    private static async Task LoadAsync(JsonRpcStdioClient Client, string Id, string Cwd, CancellationToken Cancellation)
    {
        try
        {
            await Client.RequestAsync("session/load", new { sessionId = Id, cwd = Cwd, mcpServers = Array.Empty<object>() },
                Cancellation, ControlTimeout);
        }
        catch (CliRpcException error) when (error.CodeValue == -32015)
        {
            throw new WorkbenchSessionBusyException(Instance, Id, "Devin Desktop 或 CLI",
                "Devin 会话 " + Id + " 仍在另一进程中打开。请等待轮次结束，关闭原会话后再挂载。");
        }
    }

    private static bool MatchesSession(JsonRpcStdioClient.Message Message, string Id) =>
        Message.Params.DesktopText("sessionId") == Id && Message.Method is "session/update" or "session/request_permission";

    private JsonRpcStdioClient Connect(string Cwd, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        return new JsonRpcStdioClient(StartInfo(Cwd, "acp"), "Devin ACP", true);
    }

    private ProcessStartInfo StartInfo(string Cwd, params string[] Args)
    {
        var cli = Connection.LocateCli();
        return cli.CreateStartInfo(Cwd, Args);
    }

    private static string SessionId(WorkbenchSeatSession Seat) => Seat.ExternalSessionId
        ?? throw new InvalidOperationException("缺少 Devin ACP 原生会话 ID");

    private static void RequireInstance(string Id)
    {
        if (Id != Instance) throw new InvalidOperationException("无效的 Devin 实例");
    }

    public async Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        Cancellation.ThrowIfCancellationRequested();
        var cli = Connection.LocateCli();
        if (cli.DesktopPath is not null && File.Exists(cli.DesktopPath))
        {
            Process.Start(new ProcessStartInfo(cli.DesktopPath) { UseShellExecute = true });
        }
        else
        {
            DesktopAppLauncher.Open("Devin", "Devin", path => File.Exists(DevinCliLocator.CompanionCliPath(path)));
        }
        await Task.Delay(400, Cancellation).ConfigureAwait(false);
    }

    public void Dispose()
    {
        List<JsonRpcStdioClient> clients;
        lock (LifecycleGate)
        {
            if (Disposed) return;
            Disposed = true;
            clients = [.. FreshSessions.Values, .. Active.Values.Select(turn => turn.Client)];
            FreshSessions.Clear();
        }
        foreach (var client in clients) client.Dispose();
    }
}
