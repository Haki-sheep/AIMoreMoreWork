using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace CodexInstanceManager.Workbench;

public sealed class CodexWorkbenchProvider : IWorkbenchProvider
{
    private readonly record struct ConnectionKey(string InstanceId, string Home);
    private readonly record struct PendingThreadKey(ConnectionKey Profile, string ThreadId);

    private sealed class Connection(JsonRpcStdioClient Client) : IDisposable
    {
        public JsonRpcStdioClient Rpc { get; } = Client;
        public void Dispose() => Rpc.Dispose();
    }

    private sealed record PendingThread(Connection Connection, string Title);

    private sealed class TurnCancellationDeadline : IDisposable
    {
        private readonly TimeSpan Budget;
        private readonly System.Threading.Timer KillTimer;
        private readonly CancellationTokenRegistration Registration;
        private long startedAt;

        public TurnCancellationDeadline(CancellationToken Cancellation, JsonRpcStdioClient Rpc, TimeSpan Budget)
        {
            this.Budget = Budget;
            KillTimer = new(_ => Rpc.TerminateChild(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Registration = Cancellation.UnsafeRegister(static State => ((TurnCancellationDeadline)State!).Start(), this);
        }

        private void Start()
        {
            long now = Stopwatch.GetTimestamp();
            if (Interlocked.CompareExchange(ref startedAt, now, 0) == 0)
                KillTimer.Change(Remaining(0.9), Timeout.InfiniteTimeSpan);
        }

        public TimeSpan Remaining(double Fraction)
        {
            if (Volatile.Read(ref startedAt) == 0) Start();
            return TimeSpan.FromTicks(Math.Max(0, (Budget * Fraction - Stopwatch.GetElapsedTime(Volatile.Read(ref startedAt))).Ticks));
        }

        public void Dispose()
        {
            Registration.Dispose();
            KillTimer.Dispose();
        }
    }

    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PendingThreadTimeout = TimeSpan.FromMinutes(1);
    private readonly Func<string, CancellationToken, Task<Connection>> OpenConnection;
    private readonly TimeSpan TerminalWaitTimeout = TimeSpan.FromSeconds(10);
    private readonly Dictionary<ConnectionKey, Task<Connection>> ConnectionDict = new();
    private readonly Dictionary<PendingThreadKey, PendingThread> PendingThreadDict = new();
    private readonly Dictionary<PendingThreadKey, (string TurnId, JsonRpcStdioClient Rpc)> SteerTurnDict = new();
    private readonly CancellationTokenSource Lifetime = new();
    private readonly CliWorkbenchTurns Turns = new();
    private readonly CodexWorkbenchUserInputs UserInputs = new();
    private readonly object Gate = new();
    private bool disposed;

    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Codex;
    public bool SupportsEagerSessionCreation => true;
    private TimeSpan TerminalCleanupTimeout => TerminalWaitTimeout < CleanupTimeout ? TerminalWaitTimeout : CleanupTimeout;

    public CodexWorkbenchProvider() => OpenConnection = StartAsync;

    public CodexWorkbenchProvider(Func<string, ProcessStartInfo> PrepareAppServer, TimeSpan? TerminalWaitTimeout = null)
    {
        OpenConnection = (Home, Token) => OpenAsync(PrepareAppServer(Home), Home, Token);
        if (TerminalWaitTimeout is { } WaitTimeout)
        {
            if (WaitTimeout <= TimeSpan.Zero || WaitTimeout.TotalMilliseconds > uint.MaxValue - 1)
                throw new ArgumentOutOfRangeException(nameof(TerminalWaitTimeout));
            this.TerminalWaitTimeout = WaitTimeout;
        }
    }

    #region Sessions
    public async Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, Seat.InstanceId);
        string id = WorkbenchSessionFiles.Id(Seat);
        long? NativeArchiveFlag()
        {
            using var Db = ConversationDatabase.Open(Path.Combine(RequireHome(Profile), "state_5.sqlite"), true);
            using var Query = Db.CreateCommand();
            Query.CommandText = "SELECT archived FROM threads WHERE id=$id";
            Query.Parameters.AddWithValue("$id", id);
            return Query.ExecuteScalar() as long?;
        }
        long? flag = NativeArchiveFlag();
        if (Action == eWorkbenchSessionAction.Delete)
        {
            if (flag is null) return;
            await DesktopRelayBridge.CallLifecycleAsync(Profile, id, "delete_thread", new { threadId = id, hostId = "local", source = "codex" }, Cancellation);
            if (NativeArchiveFlag() is not null) throw new IOException("Codex 尚未确认永久删除 请稍后重试");
            return;
        }
        bool archive = Action == eWorkbenchSessionAction.Archive;
        if (flag == (archive ? 1L : 0L)) return;
        if (InstanceService.Find(Profile, InstanceService.ListRunning()) is not null)
        {
            await DesktopRelayBridge.CallLifecycleAsync(Profile, id, "set_thread_archived",
                new { threadId = id, hostId = "local", source = "codex", archived = archive }, Cancellation);
            return;
        }
        var Connection = await ConnectAsync(Profile, Cancellation);
        await Connection.Rpc.RequestAsync(archive ? "thread/archive" : "thread/unarchive", new { threadId = id }, Cancellation, RpcTimeout);
    }

    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        var TaskList = Settings.InstanceList.Select(async Profile =>
        {
            var Options = FormationModelOptions.Load(Settings, Profile.Id, []);
            var eAvailability = eWorkbenchAvailability.Ready;
            string defaultModel = Options.Default;
            string? defaultThinking = ReadConfiguredThinking(Profile);
            var ModelList = Options.Models.ToList();
            Dictionary<string, List<string>>? ModelThinkingDict = null;
            WorkbenchTargetQuota? Quota = null;
            string detail;
            try
            {
                var Connection = await ConnectAsync(Profile, Cancellation).ConfigureAwait(false);
                detail = "Codex app-server · stdio";
                var QuotaTask = ReadQuotaAsync(Connection.Rpc, Cancellation);
                using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
                Deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var CatalogList = new List<JsonElement>();
                    await foreach (var Model in ReadPagesAsync(Connection.Rpc, "model/list", Cursor => new { cursor = Cursor, limit = 100, includeHidden = false }, Deadline.Token).ConfigureAwait(false))
                        CatalogList.Add(Model);
                    if (CatalogList.Count > 0)
                    {
                        ModelList = CatalogList.Select(Model => CliWorkbenchJson.Or(Model.Text("model"), Model.Text("id")))
                            .Where(Id => Id.Length != 0).Distinct(StringComparer.Ordinal).ToList();
                        var Default = CatalogList.FirstOrDefault(Model => Model.Flag("isDefault"));
                        defaultModel = CliWorkbenchJson.Or(defaultModel, CliWorkbenchJson.Or(Default.Text("model"), Default.Text("id")));
                        var Configured = CatalogList.FirstOrDefault(Model => Model.Text("model") == defaultModel || Model.Text("id") == defaultModel);
                        defaultThinking ??= CliWorkbenchJson.Optional(Configured.Text("defaultReasoningEffort"));
                        ModelThinkingDict = new(StringComparer.Ordinal);
                        foreach (var Model in CatalogList)
                        {
                            string Id = CliWorkbenchJson.Or(Model.Text("model"), Model.Text("id"));
                            if (Id.Length == 0) continue;
                            var EffortList = Model.Field("supportedReasoningEfforts").Elements().Select(Effort => Effort.Text("reasoningEffort"))
                                .Where(Effort => Effort.Length != 0).Distinct(StringComparer.Ordinal).ToList();
                            ModelThinkingDict.TryAdd(Id, EffortList);
                            if (Model.Text("id") is { Length: > 0 } Alias) ModelThinkingDict.TryAdd(Alias, EffortList);
                        }
                    }
                }
                catch (Exception Error) when (!Cancellation.IsCancellationRequested)
                {
                    detail += " · 实时模型目录不可用";
                    if (Options.Issue is { Length: > 0 } Issue) detail += " · " + Issue;
                    Trace.TraceWarning("Workbench Codex model list {0}: {1}", Profile.Id, Error.Message);
                }
                Quota = await QuotaTask.ConfigureAwait(false);
            }
            catch (Exception Error) when (Error is IOException or TimeoutException or UnauthorizedAccessException or ArgumentException or
                                          InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                eAvailability = eWorkbenchAvailability.Unavailable;
                detail = Error.Message;
            }
            if (defaultModel.Length > 0 && !ModelList.Contains(defaultModel, StringComparer.Ordinal)) ModelList.Insert(0, defaultModel);
            ModelThinkingDict ??= FormationModelOptions.LoadModelThinking(Profile);
            var ThinkingHashList = ModelThinkingDict.Values.SelectMany(Efforts => Efforts).ToHashSet(StringComparer.Ordinal);
            var ThinkingList = RelayLimits.CodexThinkingList.Where(ThinkingHashList.Contains).ToList();
            var Capabilities = new WorkbenchProviderCapabilities(eWorkbenchStreamMode.Delta, true, true, true, true, true, true,
                "codex-home", true, SupportsImages: true, SupportsPermissionMode: true, SupportsSteer: true);
            return new WorkbenchAgentTarget("codex:" + Profile.Id, Kind, Profile.Id, Profile.Name, Profile.Badge, Profile.ColorHex, eAvailability,
                detail, defaultModel, ModelList, ThinkingList, Capabilities, "/avatars/codex.png", defaultThinking,
                ModelThinkingDict.Count == 0 ? null : ModelThinkingDict, Quota: Quota);
        });
        return (await Task.WhenAll(TaskList).ConfigureAwait(false)).ToList();
    }

    private static async Task<WorkbenchTargetQuota?> ReadQuotaAsync(JsonRpcStdioClient Rpc, CancellationToken Cancellation)
    {
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var Account = ReadAsync("account/read", new { refreshToken = false });
        var Limits = ReadAsync("account/rateLimits/read", new { });
        await Task.WhenAll(Account, Limits).ConfigureAwait(false);
        return WorkbenchQuotaReader.ReadCodex(await Account.ConfigureAwait(false), await Limits.ConfigureAwait(false), DateTimeOffset.UtcNow);

        async Task<JsonElement> ReadAsync(string Method, object Params)
        {
            try { return await Rpc.RequestAsync(Method, Params, Deadline.Token).ConfigureAwait(false); }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                Trace.TraceWarning("Workbench Codex quota {0}: {1}", Method, Error.GetType().Name);
                return default;
            }
        }
    }

    private static string? ReadConfiguredThinking(InstanceProfile Profile)
    {
        if (string.IsNullOrWhiteSpace(Profile.HomePath)) return null;
        try
        {
            string PathValue = Path.Combine(ManagerPaths.Normalize(Profile.HomePath), "config.toml");
            if (File.Exists(PathValue) && Toml.TryToModel<TomlTable>(File.ReadAllText(PathValue), out var Config, out _) &&
                Config.TryGetValue("model_reasoning_effort", out var Value) && Value is string Effort && RelayLimits.CodexThinkingList.Contains(Effort))
                return Effort;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Trace.TraceWarning("Workbench Codex effort config {0}: {1}", Profile.Id, Error.Message);
        }
        return null;
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, InstanceId);
        try
        {
            var Connection = await ConnectAsync(Profile, Cancellation).ConfigureAwait(false);
            var SessionDict = new Dictionary<string, WorkbenchExternalSession>(StringComparer.Ordinal);
            await foreach (var Thread in ReadPagesAsync(Connection.Rpc, "thread/list", Cursor => new
            {
                cursor = Cursor, limit = 100, archived = false, modelProviders = Array.Empty<string>(), cwd = CwdFilter
            }, Cancellation).ConfigureAwait(false))
            {
                var Session = ReadSession(InstanceId, Thread, "");
                if (CliWorkbenchJson.MatchesCwd(Session.Cwd, CwdFilter)) SessionDict.TryAdd(Session.ExternalSessionId, Session);
            }
            return SessionDict.Values.OrderByDescending(Item => Item.UpdatedAt).ToList();
        }
        catch (Exception Error) when ((Error is IOException or TimeoutException or System.ComponentModel.Win32Exception) &&
                                      File.Exists(Path.Combine(Profile.HomePath, "state_5.sqlite")))
        {
            return ReadStateSessions(Profile, CwdFilter, Cancellation);
        }
    }

    public async Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, InstanceId);
        string home = RequireHome(Profile);
        var Connection = await OpenDedicatedAsync(home, Cancellation).ConfigureAwait(false);
        string? threadId = null;
        try
        {
            var Config = Thinking.Length == 0 ? null : new { model_reasoning_effort = Thinking };
            var Response = await Connection.Rpc.RequestAsync("thread/start", new { cwd = Cwd, model = CliWorkbenchJson.Optional(Model), config = Config },
                Cancellation, RpcTimeout).ConfigureAwait(false);
            var Session = ReadSession(InstanceId, Response.GetProperty("thread"), Title);
            threadId = Session.ExternalSessionId;
            if (Title.Length > 0)
                await SetNameAsync(Connection.Rpc, threadId, Title, Cancellation).ConfigureAwait(false);
            var Key = new PendingThreadKey(ProfileKey(Profile, home), threadId);
            var Pending = new PendingThread(Connection, Title);
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                PendingThreadDict.Add(Key, Pending);
            }
            _ = ExpirePendingThreadAsync(Key, Pending, Lifetime.Token);
            return Session with { Title = CliWorkbenchJson.Or(Title, Session.Title) };
        }
        catch
        {
            await ReleaseThreadAsync(Connection, threadId).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<WorkbenchExternalSession?> MaterializeSessionAsync(ManagerSettings Settings, string InstanceId, string Title,
        string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        string home = RequireHome(RequireProfile(Settings, InstanceId));
        string threadId;
        using (var Connection = await OpenDedicatedAsync(home, Cancellation).ConfigureAwait(false))
        {
            var Config = Thinking.Length == 0 ? null : new { model_reasoning_effort = Thinking };
            var Started = await Connection.Rpc.RequestAsync("thread/start", new
            {
                cwd = Cwd, model = CliWorkbenchJson.Optional(Model), config = Config, ephemeral = false
            }, Cancellation, RpcTimeout).ConfigureAwait(false);
            threadId = Started.GetProperty("thread").RequiredText("id");
            try
            {
                await Connection.Rpc.RequestAsync("thread/name/set", new { threadId, name = Title },
                    Cancellation, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 较早版本可能已保存名称但迟报命名回执
                var Loaded = await Connection.Rpc.RequestAsync("thread/read", new { threadId, includeTurns = false },
                    Cancellation, RpcTimeout).ConfigureAwait(false);
                if (Loaded.GetProperty("thread").Text("name") != Title) throw;
            }
            await Connection.Rpc.RequestAsync("thread/unsubscribe", new { threadId }, Cancellation, RpcTimeout).ConfigureAwait(false);
            await Connection.Rpc.CloseInputAndWaitAsync(CleanupTimeout).WaitAsync(Cancellation).ConfigureAwait(false);
        }
        using var Reader = await OpenDedicatedAsync(home, Cancellation).ConfigureAwait(false);
        var Read = await Reader.Rpc.RequestAsync("thread/read", new { threadId, includeTurns = false }, Cancellation, RpcTimeout).ConfigureAwait(false);
        var Session = ReadSession(InstanceId, Read.GetProperty("thread"), "");
        if (Session.ExternalSessionId != threadId || Session.Title != Title)
            throw new InvalidDataException("无法从 Codex 原生存储确认空会话和标题");
        return Session;
    }

    public async Task RenameSessionAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string Title, CancellationToken Cancellation)
    {
        string threadId = CliWorkbenchJson.RequireSession(Seat);
        var Profile = RequireProfile(Settings, Seat.InstanceId);
        var Key = new PendingThreadKey(ProfileKey(Profile, RequireHome(Profile)), threadId);
        PendingThread? Pending;
        lock (Gate) PendingThreadDict.TryGetValue(Key, out Pending);
        var Connection = Pending?.Connection ?? await ConnectAsync(Profile, Cancellation).ConfigureAwait(false);
        await SetNameAsync(Connection.Rpc, threadId, Title, Cancellation).ConfigureAwait(false);
        if (Pending is not null)
            lock (Gate)
                if (PendingThreadDict.TryGetValue(Key, out var Current) && ReferenceEquals(Current.Connection, Pending.Connection))
                    PendingThreadDict[Key] = Pending with { Title = Title };
    }

    public async Task ReleaseUnusedSessionAsync(ManagerSettings Settings, string InstanceId, string ExternalSessionId)
    {
        var Profile = RequireProfile(Settings, InstanceId);
        var Key = new PendingThreadKey(ProfileKey(Profile, RequireHome(Profile)), ExternalSessionId);
        PendingThread? Pending;
        lock (Gate) PendingThreadDict.Remove(Key, out Pending);
        if (Pending is not null)
            await ReleaseThreadAsync(Pending.Connection, ExternalSessionId).ConfigureAwait(false);
    }

    private static Task<JsonElement> SetNameAsync(JsonRpcStdioClient Rpc, string ThreadId, string Title, CancellationToken Cancellation)
        => Rpc.RequestAsync("thread/name/set", new { threadId = ThreadId, name = Title }, Cancellation, RpcTimeout);

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        string threadId = CliWorkbenchJson.RequireSession(Seat);
        var Profile = RequireProfile(Settings, Seat.InstanceId);
        var Connection = await ConnectAsync(Profile, Cancellation).ConfigureAwait(false);
        return await ReadHistoryAsync(Profile, Seat, threadId, Connection, Cancellation).ConfigureAwait(false);
    }

    internal async Task<List<WorkbenchTranscriptItem>> LoadChildHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, Seat.InstanceId);
        using var Connection = await OpenDedicatedAsync(RequireHome(Profile), Cancellation).ConfigureAwait(false);
        return await ReadHistoryAsync(Profile, Seat, CliWorkbenchJson.RequireSession(Seat), Connection, Cancellation).ConfigureAwait(false);
    }

    private async Task<List<WorkbenchTranscriptItem>> ReadHistoryAsync(InstanceProfile Profile, WorkbenchSeatSession Seat, string threadId,
        Connection Connection, CancellationToken Cancellation)
    {
        JsonElement Response;
        try
        {
            Response = await Connection.Rpc.RequestAsync("thread/read", new { threadId, includeTurns = true }, Cancellation, RpcTimeout).ConfigureAwait(false);
        }
        catch (CliRpcException Error) when (Error.Message.Contains("rollout", StringComparison.OrdinalIgnoreCase) &&
                                           IsPendingThread(new(ProfileKey(Profile, RequireHome(Profile)), threadId)))
        {
            return [];
        }
        var Thread = Response.GetProperty("thread");
        var ItemList = new List<WorkbenchTranscriptItem>();
        var UpdatedAt = Thread.Field("updatedAt").Timestamp(Seat.UpdatedAt);
        if (Thread.Text("historyMode") == "paginated")
        {
            await foreach (var Turn in ReadPagesAsync(Connection.Rpc, "thread/turns/list", Cursor => new
            {
                threadId, cursor = Cursor, limit = 100, sortDirection = "asc", itemsView = "full"
            }, Cancellation).ConfigureAwait(false))
            {
                string turnId = Turn.RequiredText("id");
                if (Turn.Text("itemsView") is "notLoaded" or "summary")
                {
                    await foreach (var Entry in ReadPagesAsync(Connection.Rpc, "thread/items/list", Cursor => new
                    {
                        threadId, turnId, cursor = Cursor, limit = 100, sortDirection = "asc"
                    }, Cancellation).ConfigureAwait(false))
                        AppendItem(Entry.GetProperty("item"), turnId,
                            Entry.Field("completedAtMs").Timestamp(Entry.Field("startedAtMs").Timestamp(UpdatedAt)));
                }
                else AppendTurn(Turn);
            }
        }
        else
            foreach (var Turn in Thread.GetProperty("turns").EnumerateArray()) AppendTurn(Turn);
        return ItemList;

        void AppendTurn(JsonElement Turn)
        {
            string turnId = Turn.RequiredText("id");
            var Timestamp = Turn.Field("completedAt").Timestamp(Turn.Field("startedAt").Timestamp(UpdatedAt));
            foreach (var Item in Turn.GetProperty("items").EnumerateArray()) AppendItem(Item, turnId, Timestamp);
        }

        void AppendItem(JsonElement Item, string TurnId, DateTimeOffset Timestamp)
        {
            Cancellation.ThrowIfCancellationRequested();
            var Normalized = CodexWorkbenchStream.ReadItem(Item, Seat.Id, TurnId, true, Timestamp);
            if (Normalized is not null) ItemList.Add(Normalized with { Seq = ItemList.Count + 1 });
        }
    }

    private static async IAsyncEnumerable<JsonElement> ReadPagesAsync(JsonRpcStdioClient Rpc, string Method, Func<string?, object> CreateParams,
        [EnumeratorCancellation] CancellationToken Cancellation)
    {
        string? cursor = null;
        var CursorHashList = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var Page = await Rpc.RequestAsync(Method, CreateParams(cursor), Cancellation, RpcTimeout).ConfigureAwait(false);
            foreach (var Item in Page.GetProperty("data").EnumerateArray()) yield return Item;
            cursor = CliWorkbenchJson.Optional(Page.Text("nextCursor"));
            if (cursor is not null && !CursorHashList.Add(cursor)) throw new InvalidDataException("Codex " + Method + " 返回重复的分页游标");
        }
        while (cursor is not null);
    }
    #endregion

    #region Turns
    public Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request,
        Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, Seat.InstanceId);
        return Turns.RunAsync(Seat, Request, OnEvent, Turn => SendAsync(Profile, Seat, Turn), Cancellation);
    }

    private async Task<eWorkbenchCommandState> SendAsync(InstanceProfile Profile, WorkbenchSeatSession Seat, CliWorkbenchTurn Turn)
    {
        string threadId = Turn.SessionId;
        string home = RequireHome(Profile);
        var Key = new PendingThreadKey(ProfileKey(Profile, home), threadId);
        PendingThread? Pending;
        lock (Gate) PendingThreadDict.Remove(Key, out Pending);
        var Connection = Pending?.Connection ?? await OpenDedicatedAsync(home, Turn.Token).ConfigureAwait(false);
        var Rpc = Connection.Rpc;
        using var CancellationDeadline = new TurnCancellationDeadline(Turn.Token, Rpc, TerminalWaitTimeout);
        var Subscription = Rpc.Subscribe(Message => Message.Params.Text("threadId") == threadId);
        var Stream = new CodexWorkbenchStream(Rpc, Turn, Turns, UserInputs);
        string? title = Pending?.Title;
        string? nativeTurnId = null;
        bool mayHaveActiveTurn = false;
        try
        {
            if (Pending is null)
            {
                var Resumed = await Rpc.RequestAsync("thread/resume", new { threadId, excludeTurns = true }, Turn.Token, RpcTimeout).ConfigureAwait(false);
                if (Seat.Owner == eWorkbenchSeatOwner.Workbench && Seat.FormationMemberId is null &&
                    Resumed.Field("thread").Text("name").Length == 0)
                    title = Seat.Title;
            }
            Turn.Token.ThrowIfCancellationRequested();
            var InputList = ReadTurnInput(Turn.Request);
            string? planGuidance = WorkbenchPlans.GuidanceFor(Turn.Request.Prompt);
            var (Policy, Reviewer, Sandbox) = TurnPermissions(Turn.Request.PermissionMode);
            mayHaveActiveTurn = true;
            JsonElement Response;
            try
            {
                Response = await Rpc.RequestAsync("turn/start", new
                {
                    threadId,
                    cwd = Turn.Request.Cwd,
                    model = CliWorkbenchJson.Optional(CliWorkbenchJson.Or(Turn.Request.Model, Seat.Model)),
                    effort = CliWorkbenchJson.Optional(CliWorkbenchJson.Or(Turn.Request.Thinking, Seat.Thinking)),
                    approvalPolicy = Policy,
                    approvalsReviewer = Reviewer,
                    sandboxPolicy = Sandbox,
                    additionalContext = planGuidance is null ? null : new { miedeck_plan = new { kind = "application", value = planGuidance } },
                    input = InputList
                }, Turn.Token, RpcTimeout).ConfigureAwait(false);
            }
            catch (CliRpcException)
            {
                mayHaveActiveTurn = false;
                throw;
            }
            nativeTurnId = Response.GetProperty("turn").RequiredText("id");
            Turn.Id = nativeTurnId;
            lock (Gate) SteerTurnDict.Add(Key, (nativeTurnId, Rpc));
            await Turn.StartedAsync().ConfigureAwait(false);
            await foreach (var Message in Subscription.Reader.ReadAllAsync(Turn.Token).ConfigureAwait(false))
            {
                if (TerminalTurnState(Message, nativeTurnId) is not null) mayHaveActiveTurn = false;
                var State = await Stream.ReadAsync(Message).ConfigureAwait(false);
                if (State is { } eState) return eState;
            }
            throw new EndOfStreamException("Codex 轮次结束事件缺失 " + Turn.Id);
        }
        catch (OperationCanceledException) when (Turn.Token.IsCancellationRequested && !Lifetime.IsCancellationRequested && nativeTurnId is not null && mayHaveActiveTurn)
        {
            using var InterruptDeadline = new CancellationTokenSource(CancellationDeadline.Remaining(0.65));
            var Terminal = await InterruptTurnAsync(Rpc, Subscription, Stream, threadId, nativeTurnId, InterruptDeadline.Token).ConfigureAwait(false);
            if (Terminal is null)
                throw new CliTurnDeliveryException("未确认 Codex 轮次已停止 " + nativeTurnId, new TimeoutException());
            mayHaveActiveTurn = false;
            return await Stream.ReadAsync(Terminal).ConfigureAwait(false) ??
                throw new InvalidDataException("Codex 中断后的终态事件缺少轮次结果 " + nativeTurnId);
        }
        catch (Exception Error) when (mayHaveActiveTurn)
        {
            throw new CliTurnDeliveryException("无法确认 Codex 轮次结果 · " + Error.Message, Error);
        }
        finally
        {
            lock (Gate) SteerTurnDict.Remove(Key);
            bool releasedOnCancel = Turn.Token.IsCancellationRequested;
            if (releasedOnCancel)
            {
                Subscription.Dispose();
                await ReleaseCancelledThreadAsync(Connection, threadId, nativeTurnId is not null && !mayHaveActiveTurn ? title : null,
                    CancellationDeadline).ConfigureAwait(false);
            }
            try
            {
                await UserInputs.CloseAsync(Turn).ConfigureAwait(false);
                await Stream.FlushToolOutputsAsync().ConfigureAwait(false);
            }
            finally
            {
                if (releasedOnCancel) Connection.Dispose();
                else if (Turn.Token.IsCancellationRequested)
                {
                    Subscription.Dispose();
                    await ReleaseCancelledThreadAsync(Connection, threadId, nativeTurnId is not null && !mayHaveActiveTurn ? title : null,
                        CancellationDeadline).ConfigureAwait(false);
                }
                else if (mayHaveActiveTurn && Rpc.IsHealthy && !Lifetime.IsCancellationRequested)
                    _ = ReleaseAfterTerminalAsync(Connection, Subscription, threadId, nativeTurnId, title, Lifetime.Token);
                else
                {
                    Subscription.Dispose();
                    if (nativeTurnId is not null && !mayHaveActiveTurn)
                        await RefreshFirstTurnTitleAsync(Rpc, threadId, title).ConfigureAwait(false);
                    await ReleaseThreadAsync(Connection, mayHaveActiveTurn ? null : threadId).ConfigureAwait(false);
                }
            }
        }
    }

    public async Task SteerAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ExpectedTurnId, WorkbenchSendRequest Request,
        CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, Seat.InstanceId);
        string threadId = CliWorkbenchJson.RequireSession(Seat);
        var Key = new PendingThreadKey(ProfileKey(Profile, RequireHome(Profile)), threadId);
        JsonRpcStdioClient Rpc;
        lock (Gate)
        {
            if (!SteerTurnDict.TryGetValue(Key, out var Active) || Active.TurnId != ExpectedTurnId)
                throw new WorkbenchSteerTurnEndedException();
            Rpc = Active.Rpc;
        }
        var Response = await Rpc.RequestAsync("turn/steer", new
        {
            threadId, expectedTurnId = ExpectedTurnId, input = ReadTurnInput(Request)
        }, Cancellation, RpcTimeout).ConfigureAwait(false);
        if (Response.RequiredText("turnId") != ExpectedTurnId)
            throw new InvalidDataException("Codex 引导回执的轮次 ID 不一致");
    }

    private static List<object> ReadTurnInput(WorkbenchSendRequest Request)
    {
        var InputList = new List<object>();
        if (Request.ProviderPrompt.Length != 0)
            InputList.Add(new { type = "text", text = Request.ProviderPrompt, text_elements = Array.Empty<object>() });
        foreach (var Attachment in Request.Attachments)
        {
            using var FileStream = Attachment.OpenRead();
            InputList.Add(new { type = "localImage", path = Attachment.LocalPath });
        }
        return InputList;
    }

    private static (string? Policy, string? Reviewer, object? Sandbox) TurnPermissions(eWorkbenchPermissionMode? Mode) => Mode switch
    {
        null => (null, null, null),
        eWorkbenchPermissionMode.Ask => ("on-request", "user", new { type = "workspaceWrite", networkAccess = false }),
        eWorkbenchPermissionMode.Auto => ("on-request", "auto_review", new { type = "workspaceWrite", networkAccess = false }),
        eWorkbenchPermissionMode.Full => ("never", "user", new { type = "dangerFullAccess" }),
        _ => throw new ArgumentOutOfRangeException(nameof(Mode))
    };

    private static eWorkbenchCommandState? TerminalTurnState(JsonRpcStdioClient.Message Message, string? TurnId)
    {
        if (Message.Method is not ("turn/completed" or "turn/failed")) return null;
        var Turn = Message.Params.Field("turn");
        string id = CliWorkbenchJson.Or(Message.Params.Text("turnId"), Turn.Text("id"));
        if (id.Length == 0 || TurnId is not null && id != TurnId) return null;
        if (Message.Method == "turn/failed") return eWorkbenchCommandState.Failed;
        return Turn.Text("status") switch
        {
            "failed" => eWorkbenchCommandState.Failed,
            "interrupted" or "cancelled" => eWorkbenchCommandState.Cancelled,
            _ => eWorkbenchCommandState.Completed
        };
    }

    private static async Task<JsonRpcStdioClient.Message?> InterruptTurnAsync(JsonRpcStdioClient Rpc,
        JsonRpcStdioClient.Subscription Subscription, CodexWorkbenchStream Stream, string ThreadId, string TurnId, CancellationToken Cancellation)
    {
        try
        {
            while (Subscription.Reader.TryRead(out var Pending))
            {
                Cancellation.ThrowIfCancellationRequested();
                if (await ObserveAsync(Pending).ConfigureAwait(false)) return Pending;
            }
            try { await Rpc.RequestAsync("turn/interrupt", new { threadId = ThreadId, turnId = TurnId }, Cancellation).ConfigureAwait(false); }
            catch (CliRpcException) when (Rpc.IsHealthy) { }
            await foreach (var Message in Subscription.Reader.ReadAllAsync(Cancellation).ConfigureAwait(false))
            {
                Cancellation.ThrowIfCancellationRequested();
                if (await ObserveAsync(Message).ConfigureAwait(false)) return Message;
            }
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or InvalidOperationException)
        {
            Trace.TraceWarning("Workbench Codex interrupt {0}: {1}", ThreadId, Error.Message);
        }
        for (int index = 0; index < 256 && Subscription.Reader.TryRead(out var Pending); index++)
            if (TerminalTurnState(Pending, TurnId) is not null) return Pending;
        return null;

        async Task<bool> ObserveAsync(JsonRpcStdioClient.Message Message)
        {
            if (Message.Id.ValueKind != JsonValueKind.Undefined ||
                CliWorkbenchJson.Or(Message.Params.Text("turnId"), Message.Params.Field("turn").Text("id")) != TurnId) return false;
            if (TerminalTurnState(Message, TurnId) is not null) return true;
            if (Message.Method is "item/started" or "item/completed" or "item/commandExecution/outputDelta" or
                "item/fileChange/outputDelta" or "item/mcpToolCall/progress" or "serverRequest/resolved")
                await Stream.ReadAsync(Message).ConfigureAwait(false);
            return false;
        }
    }

    private static async Task ReleaseCancelledThreadAsync(Connection Connection, string ThreadId, string? Title,
        TurnCancellationDeadline Deadline)
    {
        var Rpc = Connection.Rpc;
        using var UnsubscribeDeadline = new CancellationTokenSource(Deadline.Remaining(0.82));
        try
        {
            if (Rpc.IsHealthy)
                await Rpc.RequestAsync("thread/unsubscribe", new { threadId = ThreadId }, UnsubscribeDeadline.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(Title) && Rpc.IsHealthy)
                await SetNameAsync(Rpc, ThreadId, Title, UnsubscribeDeadline.Token).ConfigureAwait(false);
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or InvalidOperationException)
        {
            Trace.TraceWarning("Workbench Codex cancelled unsubscribe {0}: {1}", ThreadId, Error.Message);
        }

        using var GracefulDeadline = new CancellationTokenSource(Deadline.Remaining(0.9));
        try
        {
            await Rpc.CloseInputAndWaitAsync(GracefulDeadline.Token).ConfigureAwait(false);
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            try { await Rpc.TerminateAndWaitAsync(Deadline.Remaining(1)).ConfigureAwait(false); }
            catch (Exception ReapError) when (ReapError is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Trace.TraceWarning("Workbench Codex cancelled close {0}: {1}", ThreadId, ReapError.Message);
            }
        }
        finally { Connection.Dispose(); }
    }

    private async Task ReleaseAfterTerminalAsync(Connection Connection, JsonRpcStdioClient.Subscription Subscription,
        string ThreadId, string? TurnId, string? Title, CancellationToken Cancellation)
    {
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TerminalWaitTimeout);
        bool settled = false;
        try
        {
            await foreach (var Message in Subscription.Reader.ReadAllAsync(Deadline.Token).ConfigureAwait(false))
            {
                Deadline.Token.ThrowIfCancellationRequested();
                if (TerminalTurnState(Message, TurnId) is null) continue;
                settled = true;
                await RefreshFirstTurnTitleAsync(Connection.Rpc, ThreadId, Title).ConfigureAwait(false);
                break;
            }
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or InvalidOperationException)
        {
            Trace.TraceWarning("Workbench Codex deferred release {0}: {1}", ThreadId, Error.Message);
        }
        finally
        {
            Subscription.Dispose();
            await ReleaseThreadAsync(Connection, ThreadId, settled ? null : TerminalCleanupTimeout).ConfigureAwait(false);
        }
    }

    private static async Task RefreshFirstTurnTitleAsync(JsonRpcStdioClient Rpc, string ThreadId, string? Title)
    {
        if (string.IsNullOrEmpty(Title) || !Rpc.IsHealthy) return;
        try
        {
            using var Deadline = new CancellationTokenSource(CleanupTimeout);
            await SetNameAsync(Rpc, ThreadId, Title, Deadline.Token).ConfigureAwait(false);
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            Trace.TraceWarning("Workbench Codex persisted title {0}: {1}", ThreadId, Error.Message);
        }
    }

    public Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
        => Turns.CancelAsync(Seat, ClientRequestId, Cancellation);

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId, eWorkbenchApprovalDecision Decision, CancellationToken Cancellation)
        => Turns.RespondAsync(Seat, ApprovalId, Decision, Cancellation);

    public Task<bool> TryAnswerUserInputAsync(WorkbenchSeatSession Seat, string ItemId, IReadOnlyDictionary<string, string> AnswerDict,
        CancellationToken Cancellation) => UserInputs.TryAnswerAsync(Seat.Id, ItemId, AnswerDict, Cancellation);

    public Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
    {
        var Profile = RequireProfile(Settings, InstanceId);
        return Task.Run(() => InstanceService.Launch(Profile), Cancellation);
    }
    #endregion

    #region Connection
    public void Dispose()
    {
        Task<Connection>[] ConnectionList;
        PendingThread[] PendingList;
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            ConnectionList = ConnectionDict.Values.ToArray();
            ConnectionDict.Clear();
            PendingList = PendingThreadDict.Values.ToArray();
            PendingThreadDict.Clear();
        }
        Turns.Dispose();
        Lifetime.Cancel();
        foreach (var Pending in PendingList) Pending.Connection.Dispose();
        foreach (var Opening in ConnectionList)
        {
            if (Opening.IsCompletedSuccessfully) Opening.Result.Dispose();
            else _ = CloseWhenReadyAsync(Opening);
        }
    }

    private async Task<Connection> ConnectAsync(InstanceProfile Profile, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        string home = RequireHome(Profile);
        var Key = ProfileKey(Profile, home);
        Task<Connection> Opening;
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ConnectionDict.TryGetValue(Key, out var Previous) || Previous.IsFaulted || Previous.IsCanceled ||
                Previous.IsCompletedSuccessfully && !Previous.Result.Rpc.IsHealthy)
            {
                if (Previous?.IsCompletedSuccessfully == true) Previous.Result.Dispose();
                Opening = Task.Run(() => OpenConnection(home, Lifetime.Token), Lifetime.Token);
                ConnectionDict[Key] = Opening;
            }
            else Opening = Previous;
        }
        return await Opening.WaitAsync(Cancellation).ConfigureAwait(false);
    }

    private async Task<Connection> OpenDedicatedAsync(string Home, CancellationToken Cancellation)
    {
        using var Linked = CancellationTokenSource.CreateLinkedTokenSource(Cancellation, Lifetime.Token);
        return await Task.Run(() => OpenConnection(Home, Linked.Token), Linked.Token).ConfigureAwait(false);
    }

    private bool IsPendingThread(PendingThreadKey Key)
    {
        lock (Gate) return PendingThreadDict.ContainsKey(Key);
    }

    private async Task ExpirePendingThreadAsync(PendingThreadKey Key, PendingThread Pending, CancellationToken Cancellation)
    {
        try { await Task.Delay(PendingThreadTimeout, Cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { return; }
        lock (Gate)
        {
            if (!PendingThreadDict.TryGetValue(Key, out var Current) || !ReferenceEquals(Current.Connection, Pending.Connection)) return;
            PendingThreadDict.Remove(Key);
        }
        await ReleaseThreadAsync(Pending.Connection, Key.ThreadId).ConfigureAwait(false);
    }

    private static async Task ReleaseThreadAsync(Connection Connection, string? ThreadId, TimeSpan? ForcedReapTimeout = null)
    {
        var Rpc = Connection.Rpc;
        if (ThreadId is not null && Rpc.IsHealthy)
        {
            try
            {
                await Rpc.RequestAsync("thread/unsubscribe", new { threadId = ThreadId },
                    CancellationToken.None, ForcedReapTimeout ?? CleanupTimeout).ConfigureAwait(false);
            }
            catch (Exception Error) when (Error is IOException or TimeoutException or InvalidOperationException)
            {
                Trace.TraceWarning("Workbench Codex unsubscribe {0}: {1}", ThreadId, Error.Message);
            }
        }
        // 原生退订仅移除订阅者 独立进程退出才释放实际驻留线程
        try
        {
            if (ForcedReapTimeout is { } ReapTimeout) await Rpc.TerminateAndWaitAsync(ReapTimeout).ConfigureAwait(false);
            else await Rpc.CloseInputAndWaitAsync(CleanupTimeout).ConfigureAwait(false);
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning("Workbench Codex app-server close {0}: {1}", ThreadId, Error.Message);
        }
    }

    private static async Task<Connection> StartAsync(string Home, CancellationToken Cancellation)
    {
        var ErrorList = new List<Exception>();
        foreach (string PathValue in CliPathList().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Cancellation.ThrowIfCancellationRequested();
            try { return await OpenAsync(PathValue, Home, Cancellation).ConfigureAwait(false); }
            catch (Exception Error) when (Error is IOException or TimeoutException or UnauthorizedAccessException or
                                          InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                ErrorList.Add(new IOException(PathValue + " · " + Error.Message, Error));
            }
        }
        if (ErrorList.Count == 0) throw new FileNotFoundException("未找到 Codex CLI 请检查 PATH、Codex 安装目录或 npm 全局安装");
        throw new IOException("Codex app-server 无法启动 · " + string.Join("；", ErrorList.Select(Error => Error.Message)), new AggregateException(ErrorList));
    }

    private static Task<Connection> OpenAsync(string PathValue, string Home, CancellationToken Cancellation)
    {
        var Info = new ProcessStartInfo(PathValue) { WorkingDirectory = Home };
        if (OperatingSystem.IsWindows())
        {
            string? inheritedPath = Info.Environment.TryGetValue("PATH", out string? Value) ? Value : null;
            string childPath = BuildWindowsToolPath(inheritedPath, Path.GetDirectoryName(PathValue), WorkbenchGitService.FindWindowsGitInstallation());
            if (childPath != inheritedPath && childPath.Length != 0) Info.Environment["PATH"] = childPath;
        }
        if (Path.GetExtension(PathValue).Equals(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            if (PathValue.Contains('%')) throw new InvalidOperationException("Codex 批处理启动路径包含 cmd 环境展开字符 " + PathValue);
            Info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Info.Arguments = "/d /s /c \"\"" + PathValue + "\" app-server -c features.default_mode_request_user_input=true\"";
        }
        else
        {
            Info.ArgumentList.Add("app-server");
            Info.ArgumentList.Add("-c");
            Info.ArgumentList.Add("features.default_mode_request_user_input=true");
        }
        return OpenAsync(Info, Home, Cancellation);
    }

    internal static string BuildWindowsToolPath(string? InheritedPath, string? CodexDirectory, string? GitExecutable)
    {
        var DirectoryList = new List<string>();
        if (!string.IsNullOrWhiteSpace(InheritedPath)) DirectoryList.AddRange(InheritedPath.Split(Path.PathSeparator));
        if (GitExecutable is not null && File.Exists(GitExecutable)) AppendToolDirectory(Path.GetDirectoryName(GitExecutable), "git");
        AppendToolDirectory(CodexDirectory, "rg");
        return string.Join(Path.PathSeparator, DirectoryList);

        void AppendToolDirectory(string? DirectoryPath, string Name)
        {
            if (DirectoryPath is null || !Path.IsPathFullyQualified(DirectoryPath) || !File.Exists(Path.Combine(DirectoryPath, Name + ".exe")))
                return;
            if (DirectoryList.Any(Entry =>
            {
                string root = Entry.Trim().Trim('"');
                return Path.IsPathFullyQualified(root) &&
                    (File.Exists(Path.Combine(root, Name + ".exe")) || File.Exists(Path.Combine(root, Name + ".cmd")) ||
                     File.Exists(Path.Combine(root, Name + ".bat")) || File.Exists(Path.Combine(root, Name + ".com")));
            })) return;
            DirectoryList.Add(DirectoryPath);
        }
    }

    private static async Task<Connection> OpenAsync(ProcessStartInfo Info, string Home, CancellationToken Cancellation)
    {
        Info.Environment["CODEX_HOME"] = Home;
        Info.Environment.Remove("CODEX_THREAD_ID");
        var Rpc = new JsonRpcStdioClient(Info, "Codex app-server", false);
        try
        {
            var Response = await Rpc.RequestAsync("initialize", new
            {
                clientInfo = new { name = "aimoremorework_workbench", title = "AIMoreMoreWork Workbench", version = WorkbenchProtocol.Version },
                capabilities = new { experimentalApi = true }
            }, Cancellation, RpcTimeout).ConfigureAwait(false);
            string reportedHome = Response.Text("codexHome");
            if (reportedHome.Length > 0 && !CliWorkbenchJson.MatchesCwd(reportedHome, Home))
                throw new InvalidDataException("Codex app-server 报告的 CODEX_HOME 与实例配置不一致 " + reportedHome);
            await Rpc.NotifyAsync("initialized", null, Cancellation).ConfigureAwait(false);
            return new(Rpc);
        }
        catch { Rpc.Dispose(); throw; }
    }

    private static async Task CloseWhenReadyAsync(Task<Connection> Opening)
    {
        try { (await Opening.ConfigureAwait(false)).Dispose(); }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    #endregion

    #region Discovery
    private static InstanceProfile RequireProfile(ManagerSettings Settings, string InstanceId)
        => Settings.InstanceList.FirstOrDefault(Item => Item.Id == InstanceId) ?? throw new ArgumentException("未登记的 Codex 实例 " + InstanceId, nameof(InstanceId));

    private static string RequireHome(InstanceProfile Profile)
    {
        if (string.IsNullOrWhiteSpace(Profile.HomePath)) throw new InvalidOperationException("Codex 实例未配置 CODEX_HOME " + Profile.Name);
        string home = ManagerPaths.Normalize(Profile.HomePath);
        if (!Directory.Exists(home)) throw new DirectoryNotFoundException("Codex 实例目录不存在 " + home);
        return home;
    }

    private static ConnectionKey ProfileKey(InstanceProfile Profile, string Home) => new(Profile.Id, Home.ToUpperInvariant());

    private static IEnumerable<string> CliPathList()
    {
        var NameList = new[] { "codex.exe", "codex.cmd" };
        var PathFolders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Folder => Folder.Trim().Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
        foreach (string Name in NameList)
        {
            foreach (string Folder in PathFolders)
            {
                string path = Path.Combine(Folder, Name);
                if (File.Exists(path)) yield return path;
            }
        }
        foreach (string PathValue in GetDesktopCachedCliPaths(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
            yield return PathValue;
        string? desktopCli = null;
        try
        {
            desktopCli = Path.Combine(Path.GetDirectoryName(InstanceService.ResolveAppPath())!, "resources", "codex.exe");
        }
        catch (IOException) { }
        if (desktopCli is not null && File.Exists(desktopCli)) yield return desktopCli;
        var FolderList = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
            Path.Combine(ManagerPaths.DefaultHome, "bin")
        };
        foreach (string Folder in FolderList)
            foreach (string Name in NameList)
            {
                string path = Path.Combine(Folder, Name);
                if (File.Exists(path)) yield return path;
            }
    }

    internal static IEnumerable<string> GetDesktopCachedCliPaths(string LocalAppData)
    {
        string Root = Path.Combine(LocalAppData, "OpenAI", "Codex", "bin");
        if (!Directory.Exists(Root)) return Array.Empty<string>();
        return Directory.EnumerateDirectories(Root)
            .Select(Folder => new FileInfo(Path.Combine(Folder, "codex.exe")))
            .Where(File => File.Exists)
            .OrderByDescending(File => File.LastWriteTimeUtc)
            .ThenBy(File => File.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(File => File.FullName);
    }

    private WorkbenchExternalSession ReadSession(string InstanceId, JsonElement Thread, string Title)
    {
        string id = Thread.RequiredText("id");
        string title = CliWorkbenchJson.Or(Thread.Text("name"), CliWorkbenchJson.Or(Thread.Text("preview"), CliWorkbenchJson.Or(Title, id)));
        bool running = Thread.Field("status").Text("type") == "active" || Turns.IsRunning(InstanceId, id);
        return new(id, title, Thread.Text("cwd"), running, Thread.Field("updatedAt").Timestamp(DateTimeOffset.UtcNow));
    }

    private List<WorkbenchExternalSession> ReadStateSessions(InstanceProfile Profile, string? CwdFilter, CancellationToken Cancellation)
    {
        using var Database = ConversationDatabase.Open(Path.Combine(Profile.HomePath, "state_5.sqlite"), true);
        using var Command = Database.CreateCommand();
        Command.CommandText = "SELECT id, COALESCE(NULLIF(name,''), NULLIF(title,''), id), cwd, updated_at FROM threads WHERE archived=0 ORDER BY updated_at DESC,id";
        using var Reader = Command.ExecuteReader();
        var SessionList = new List<WorkbenchExternalSession>();
        while (Reader.Read())
        {
            Cancellation.ThrowIfCancellationRequested();
            string id = Reader.GetString(0), cwd = Reader.GetString(2);
            if (!CliWorkbenchJson.MatchesCwd(cwd, CwdFilter)) continue;
            long timestamp = Reader.GetInt64(3);
            var UpdatedAt = timestamp > 100_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp) : DateTimeOffset.FromUnixTimeSeconds(timestamp);
            SessionList.Add(new(id, Reader.GetString(1), cwd, Turns.IsRunning(Profile.Id, id), UpdatedAt));
        }
        return SessionList;
    }
    #endregion
}
