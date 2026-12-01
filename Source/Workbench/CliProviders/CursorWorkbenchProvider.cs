using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexInstanceManager.Workbench;

public sealed class CursorWorkbenchProvider : IWorkbenchProvider, IWorkbenchFormationModelResolver
{
    private readonly record struct EndpointKey(string Path, string Cwd, string? SessionId, eWorkbenchPermissionMode PermissionMode);
    private const string InstanceId = CursorRelayRunner.InstanceId;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(45);
    private readonly RelayCliSessionStore Sessions = new(Path.Combine(RelayLimits.Root, InstanceId, "sessions"));
    private readonly Dictionary<EndpointKey, Task<CursorWorkbenchEndpoint>> EndpointDict = new();
    private readonly ConcurrentDictionary<string, WorkbenchExternalSession> SessionDict = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> EmptySessionDict = new(StringComparer.Ordinal);

    private readonly CancellationTokenSource Lifetime = new();
    private readonly CliWorkbenchTurns Turns = new();
    private readonly object Gate = new();
    private bool disposed;

    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Cursor;

    public async Task<string?> ResolveFormationModelAsync(ManagerSettings Settings, string InstanceId, string Model,
        string Effort, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(InstanceId, CursorWorkbenchProvider.InstanceId);
        var Endpoint = await GetEndpointAsync(Settings, Cancellation).ConfigureAwait(false);
        var Models = Endpoint.Models is { HasCliDirectory: true } Cached ? Cached
            : await ReadModelsAsync(Endpoint, Settings.Cursor.Model, Cancellation).ConfigureAwait(false);
        return Models.ResolveFormation(Model, Effort);
    }

    #region Sessions
    public async Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        CliWorkbenchJson.RequireInstance(Seat.InstanceId, InstanceId);
        string id = WorkbenchSessionFiles.Id(Seat);
        List<Task<CursorWorkbenchEndpoint>> EndpointList;
        lock (Gate)
        {
            var KeyList = EndpointDict.Keys.Where(Key => Key.SessionId == id).ToList();
            EndpointList = KeyList.Select(Key => EndpointDict[Key]).ToList();
            foreach (var Key in KeyList) EndpointDict.Remove(Key);
        }
        foreach (var Endpoint in EndpointList) (await Endpoint).Dispose();
        WorkbenchSessionFiles.ApplyCli(InstanceId, id, Action);
        SessionDict.TryRemove(id, out _);
        EmptySessionDict.TryRemove(id, out _);
    }

    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        using var ProbeLifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancellation, Lifetime.Token);
        Cancellation = ProbeLifetime.Token;
        Cancellation.ThrowIfCancellationRequested();
        CursorWorkbenchEndpoint? Endpoint = null;
        try
        {
            var eAvailability = eWorkbenchAvailability.Ready;
            string detail;
            Task<WorkbenchTargetQuota?>? QuotaTask = null;
            try
            {
                string path = CursorCli.ResolvePath(CliWorkbenchJson.Optional(Settings.Cursor.CliPath));
                string cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                Endpoint = await OpenAsync(path, cwd, Cancellation).ConfigureAwait(false);
                QuotaTask = ReadQuotaAsync(Endpoint.CliPath, Cancellation);
                var Auth = await ProbeAuthenticationAsync(Endpoint.CliPath, Cancellation).ConfigureAwait(false);
                eAvailability = Auth.Availability;
                detail = Endpoint.ModeDetail + " · " + Auth.Detail;
            }
            catch (CliRpcException Error) when (Error.CodeValue == -32000)
            {
                eAvailability = eWorkbenchAvailability.NeedsLogin;
                detail = "Cursor 需要 CLI 登录或环境凭据 · " + Error.Message;
            }
            catch (Exception Error) when (Error is IOException or TimeoutException or InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                eAvailability = eWorkbenchAvailability.Unavailable;
                detail = Error.Message + " · 执行需要 CLI 登录或环境凭据";
            }
            bool acp = Endpoint?.Rpc is not null;
            bool history = Endpoint?.CanLoad == true;
            bool supportsPermissionMode = acp && history;
            var Models = Endpoint is null ? new CursorWorkbenchModels([], default, Settings.Cursor.Model, "", null, "")
                : await ReadModelsAsync(Endpoint, Settings.Cursor.Model, Cancellation).ConfigureAwait(false);
            if (!Models.HasDirectory && Endpoint is not null) detail += " · Cursor 模型目录不可用";
            var Capabilities = new WorkbenchProviderCapabilities(eWorkbenchStreamMode.Delta, Endpoint is not null, acp,
                Endpoint is not null, Endpoint is not null && (CanSelectModel(Endpoint) || Models.HasDirectory), Models.ThinkingList.Count > 0,
                history, history ? "acp-session-load" : "workbench-stored-items", true,
                SupportsImages: Endpoint?.CanSendImages == true, SupportsPermissionMode: supportsPermissionMode,
                PermissionModeDescriptions: supportsPermissionMode ? DescribePermissionModes() : null);
            var Quota = QuotaTask is null ? null : await QuotaTask.ConfigureAwait(false);
            return [new(InstanceId, Kind, InstanceId, "Cursor CLI", "CU", "#383D47", eAvailability, detail, Models.DefaultModel,
                Models.ModelList, Models.ThinkingList, Capabilities, "/avatars/grok.png", Models.DefaultThinking, Models.ModelThinkingDict, Models.AliasDict, Quota)];
        }
        finally { Endpoint?.Dispose(); }
    }

    internal static Dictionary<eWorkbenchPermissionMode, string> DescribePermissionModes() => new()
    {
        [eWorkbenchPermissionMode.Ask] = "请求启用 Cursor 沙箱，审批由 ACP 原生规则与工作台处理",
        [eWorkbenchPermissionMode.Auto] = "沿用 Cursor ACP 的原生白名单与审批请求，当前 ACP 无 Auto-review 分类审核",
        [eWorkbenchPermissionMode.Full] = "请求 Cursor Run Everything 并关闭沙箱，自动批准可随该原生会话保留，团队策略继续生效"
    };

    private static async Task<WorkbenchTargetQuota?> ReadQuotaAsync(string CliPath, CancellationToken Cancellation)
    {
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var Result = await RunShortCliAsync(CliPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ["about", "--format", "json"], Deadline.Token).ConfigureAwait(false);
            if (Result.ExitCode != 0) return null;
            using var Document = JsonDocument.Parse(Result.Output);
            string plan = Document.RootElement.Text("subscriptionTier").Trim();
            return plan.Length == 0 ? null : new(plan, null, [], UpdatedAt: DateTimeOffset.UtcNow);
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            Trace.TraceWarning("Workbench Cursor subscription: {0}", Error.GetType().Name);
            return null;
        }
    }

    private static async Task<CursorWorkbenchModels> ReadModelsAsync(CursorWorkbenchEndpoint Endpoint, string ConfiguredModel, CancellationToken Cancellation)
    {
        string HomePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var VariantsTask = ReadVariantsAsync();
        var CatalogTask = Endpoint.Rpc is null ? Task.FromResult(default(JsonElement)) : ReadCatalogAsync(Endpoint.Rpc);
        await Task.WhenAll(VariantsTask, CatalogTask).ConfigureAwait(false);
        var (ModelList, GeneralDefault) = await VariantsTask.ConfigureAwait(false);
        var Catalog = await CatalogTask.ConfigureAwait(false);
        var (Selected, Effort) = ReadLocalModel(HomePath);
        var Models = new CursorWorkbenchModels(ModelList, Catalog, ConfiguredModel, Selected, Effort, GeneralDefault);
        Endpoint.Models = Models;
        return Models;

        async Task<(List<string> ModelList, string Default)> ReadVariantsAsync()
        {
            try
            {
                var Result = await RunShortCliAsync(Endpoint.CliPath, HomePath, ["--list-models"], Deadline.Token).ConfigureAwait(false);
                if (Result.ExitCode != 0) return ([], "");
                var IdList = new List<string>();
                string defaultId = "";
                foreach (string Line in Result.Output.Split('\n'))
                {
                    var Entry = Regex.Match(Line.Trim(), @"^(?<id>[A-Za-z0-9][A-Za-z0-9_.:-]*)\s+-\s+.+$");
                    if (!Entry.Success) continue;
                    string Id = Entry.Groups["id"].Value;
                    if (Line.Contains("(default)", StringComparison.OrdinalIgnoreCase)) defaultId = Id;
                    if (!IdList.Contains(Id, StringComparer.Ordinal)) IdList.Add(Id);
                }
                return (IdList, defaultId);
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                Trace.TraceWarning("Workbench Cursor CLI model list: {0}", Error.Message);
                return ([], "");
            }
        }

        async Task<JsonElement> ReadCatalogAsync(JsonRpcStdioClient Rpc)
        {
            try { return await Rpc.RequestAsync("cursor/list_available_models", new { }, Deadline.Token, StartupTimeout).ConfigureAwait(false); }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                Trace.TraceWarning("Workbench Cursor ACP model list: {0}", Error.Message);
                return default;
            }
        }
    }

    private static (string Model, string? Effort) ReadLocalModel(string HomePath)
    {
        string PathValue = Path.Combine(HomePath, ".cursor", "cli-config.json");
        if (!File.Exists(PathValue)) return ("", null);
        try
        {
            using var Config = JsonDocument.Parse(File.ReadAllText(PathValue));
            var Selection = Config.RootElement.Field("selectedModel");
            var Effort = Selection.Field("parameters").Elements().FirstOrDefault(Parameter => Parameter.Text("id") is "reasoning_effort" or "effort" or "reasoning");
            return (Selection.Text("modelId"), CliWorkbenchJson.Optional(Effort.Text("value")));
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Workbench Cursor model settings: {0}", Error.Message);
            return ("", null);
        }
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(InstanceId, CursorWorkbenchProvider.InstanceId);
        var Endpoint = await GetEndpointAsync(Settings, Cancellation).ConfigureAwait(false);
        var ResultDict = new Dictionary<string, WorkbenchExternalSession>(StringComparer.Ordinal);
        await foreach (var Session in ReadNativeSessionListAsync(Endpoint, CwdFilter, Cancellation).ConfigureAwait(false))
        {
            string id = Session.ExternalSessionId;
            ResultDict[id] = SessionDict.AddOrUpdate(id, Session, (_, Previous) => Session with
            {
                Title = Session.Title != id ? Session.Title : Previous.Title
            });
        }
        foreach (var Session in SessionDict.Values)
            if (!Endpoint.CanList || EmptySessionDict.ContainsKey(Session.ExternalSessionId))
                ResultDict.TryAdd(Session.ExternalSessionId, Session);
        for (int offset = 0; ; offset += RelayLimits.PageSize)
        {
            Cancellation.ThrowIfCancellationRequested();
            var SessionList = Sessions.List(null, offset);
            foreach (var Session in SessionList)
                ResultDict.TryAdd(Session.Id, new(Session.Id, Session.Title, Session.Cwd, false, DateTimeOffset.UnixEpoch));
            if (SessionList.Count < RelayLimits.PageSize) break;
        }
        return ResultDict.Values.Where(Session => CliWorkbenchJson.MatchesCwd(Session.Cwd, CwdFilter))
            .OrderByDescending(Session => Session.UpdatedAt)
            .Select(Session => Session with { Running = Turns.IsRunning(InstanceId, Session.ExternalSessionId) }).ToList();
    }

    internal async Task<RelayCliSession?> ReadNativeRelaySessionAsync(ManagerSettings Settings, RelayCliSession Registered,
        string Thinking, CancellationToken Cancellation)
    {
        if (!Guid.TryParseExact(Registered.Id, "D", out _) || !Path.IsPathFullyQualified(Registered.Cwd)) return null;
        var Endpoint = await GetEndpointAsync(Settings, Cancellation, Registered.Cwd).ConfigureAwait(false);
        bool verifiedFromList = false;
        try
        {
            await foreach (var Native in ReadNativeSessionListAsync(Endpoint, Registered.Cwd, Cancellation).ConfigureAwait(false))
            {
                if (!Native.ExternalSessionId.Equals(Registered.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Path.IsPathFullyQualified(Native.Cwd) || !CliWorkbenchJson.MatchesCwd(Native.Cwd, Registered.Cwd)) return null;
                verifiedFromList = true;
                break;
            }
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested && Error is IOException or TimeoutException or InvalidDataException)
        {
            Trace.TraceWarning("Workbench Cursor session/list: {0}", Error.GetType().Name);
        }
        if (!await CursorWorkbenchNativePermissions.VerifyRelaySessionPermissionAsync(Registered.Id, Registered.Cwd,
            CursorWorkbenchNativePermissions.ConfigRoot(), RequirePrintIdentity: !verifiedFromList, Cancellation).ConfigureAwait(false))
            return null;

        string model = "";
        if (Registered.Model.Length != 0 || Thinking.Length != 0)
        {
            var Models = Endpoint.Models is { HasCliDirectory: true } Cached ? Cached
                : await ReadModelsAsync(Endpoint, Settings.Cursor.Model, Cancellation).ConfigureAwait(false);
            model = Models.ResolveFormation(Registered.Model, Thinking)
                ?? throw new InvalidOperationException("Cursor 工作台会话的模型与思考档位无法映射到原生 CLI");
        }
        return Registered with { Model = model, CliPath = Endpoint.CliPath };
    }

    private static async IAsyncEnumerable<WorkbenchExternalSession> ReadNativeSessionListAsync(CursorWorkbenchEndpoint Endpoint, string? Cwd,
        [EnumeratorCancellation] CancellationToken Cancellation)
    {
        if (!Endpoint.CanList) yield break;
        string? cursor = null;
        var CursorHashList = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var Page = await Endpoint.Rpc!.RequestAsync("session/list", new { cwd = Cwd, cursor }, Cancellation, StartupTimeout).ConfigureAwait(false);
            foreach (var Session in Page.GetProperty("sessions").EnumerateArray())
            {
                string id = Session.RequiredText("sessionId");
                yield return new(id, CliWorkbenchJson.Or(Session.Text("title"), id), Session.RequiredText("cwd"),
                    false, Session.Field("updatedAt").Timestamp(DateTimeOffset.UnixEpoch));
            }
            cursor = CliWorkbenchJson.Optional(Page.Text("nextCursor"));
            if (cursor is not null && !CursorHashList.Add(cursor)) throw new InvalidDataException("Cursor session/list 返回重复的分页游标");
        }
        while (cursor is not null);
    }

    public async Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(InstanceId, CursorWorkbenchProvider.InstanceId);
        var Endpoint = await GetEndpointAsync(Settings, Cancellation).ConfigureAwait(false);
        string sessionId;
        if (Endpoint.Rpc is not null)
        {
            using var Creating = CancellationTokenSource.CreateLinkedTokenSource(Cancellation, Lifetime.Token);
            var SessionEndpoint = await CursorWorkbenchEndpoint.StartAcpAsync(Endpoint.CliPath, Cwd, Creating.Token).ConfigureAwait(false);
            try
            {
                var Response = await SessionEndpoint.Rpc!.RequestAsync("session/new", new { cwd = Cwd, mcpServers = Array.Empty<object>() },
                    Creating.Token, SessionTimeout).ConfigureAwait(false);
                sessionId = Response.RequiredText("sessionId");
                SessionEndpoint.SessionConfigDict[sessionId] = Response;
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    EndpointDict.Add(MakeKey(Endpoint.CliPath, Cwd, sessionId), Task.FromResult(SessionEndpoint));
                }
                EmptySessionDict.TryAdd(sessionId, 0);
            }
            catch
            {
                SessionEndpoint.Dispose();
                throw;
            }
        }
        else
        {
            var Created = await RunShortCliAsync(Endpoint.CliPath, Cwd, ["--workspace", Cwd, "create-chat"], Cancellation).ConfigureAwait(false);
            if (Created.ExitCode != 0 || !Guid.TryParseExact(Created.Output.Trim(), "D", out var Parsed))
                throw new IOException("Cursor create-chat 未返回会话 ID " + Created.Error.Trim());
            sessionId = Parsed.ToString("D");
        }
        var Session = new WorkbenchExternalSession(sessionId, Title, Cwd, false, DateTimeOffset.UtcNow);
        SessionDict[sessionId] = Session;
        return Session;
    }

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(Seat.InstanceId, InstanceId);
        string sessionId = CliWorkbenchJson.RequireSession(Seat);
        var Endpoint = await GetEndpointAsync(Settings, Cancellation).ConfigureAwait(false);
        if (!Endpoint.CanLoad || EmptySessionDict.ContainsKey(sessionId)) return [];
        if (!SessionDict.TryGetValue(sessionId, out var Known))
            Known = (await ListExternalSessionsAsync(Settings, InstanceId, null, Cancellation).ConfigureAwait(false))
                .FirstOrDefault(Session => Session.ExternalSessionId == sessionId);
        if (Known is null || !Path.IsPathFullyQualified(Known.Cwd)) throw new InvalidOperationException("找不到 Cursor 会话工作目录 " + sessionId);

        using var Replay = await CursorWorkbenchEndpoint.StartAcpAsync(Endpoint.CliPath, Known.Cwd, Cancellation).ConfigureAwait(false);
        var Rpc = Replay.Rpc!;
        using var Subscription = Rpc.Subscribe(Message => Message.Method == "session/update" && Message.Params.Text("sessionId") == sessionId);
        await Rpc.RequestAsync("session/load", LoadParams(sessionId, Known.Cwd), Cancellation, SessionTimeout).ConfigureAwait(false);
        var Stream = new CursorWorkbenchAcpStream(Seat.Id, sessionId, Known.UpdatedAt);
        while (Subscription.Reader.TryRead(out var Message))
            await Stream.ReadUpdateAsync(Message.Params.Field("update")).ConfigureAwait(false);
        await Stream.FinishChunkAsync().ConfigureAwait(false);
        return Stream.HistoryList;
    }
    #endregion

    #region Turns
    public Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request,
        Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(Seat.InstanceId, InstanceId);
        return Turns.RunAsync(Seat, Request, OnEvent, async Turn =>
        {
            var Mode = await GetEndpointAsync(Settings, Turn.Token).ConfigureAwait(false);
            string model = CliWorkbenchJson.Or(Turn.Request.Model, Seat.Model);
            if (model.Length != 0 || Turn.Request.Thinking.Length != 0)
            {
                var Models = Mode.Models ?? await ReadModelsAsync(Mode, Settings.Cursor.Model, Turn.Token).ConfigureAwait(false);
                model = Models.Resolve(CliWorkbenchJson.Or(model, Models.DefaultModel), Turn.Request.Thinking);
            }
            if (Turn.Request.PermissionMode is not null && (Mode.Rpc is null || !Mode.CanLoad))
                throw new NotSupportedException("此 Cursor CLI 版本不支持为现有会话选择权限模式");
            if (Mode.Rpc is null) return await RunPrintAsync(Mode, Turn, model).ConfigureAwait(false);
            var Endpoint = await GetEndpointAsync(Settings, Turn.Token, Request.Cwd, Turn.SessionId,
                Turn.Request.PermissionMode ?? eWorkbenchPermissionMode.Auto).ConfigureAwait(false);
            return await RunAcpAsync(Endpoint, Turn, model).ConfigureAwait(false);
        }, Cancellation);
    }

    private async Task<eWorkbenchCommandState> RunAcpAsync(CursorWorkbenchEndpoint Endpoint, CliWorkbenchTurn Turn, string Model)
    {
        if (Turn.Request.Attachments.Count != 0 && !Endpoint.CanSendImages)
            throw new NotSupportedException("此 Cursor ACP 会话未声明图片能力");
        var ContentList = new List<object>();
        if (Turn.Request.ProviderPrompt.Length != 0) ContentList.Add(new { type = "text", text = Turn.Request.ProviderPrompt });
        foreach (var Attachment in Turn.Request.Attachments)
        {
            string data = await Attachment.ReadBase64Async(Turn.Token).ConfigureAwait(false);
            ContentList.Add(new { type = "image", data, mimeType = Attachment.MimeType });
        }
        var Rpc = Endpoint.Rpc!;
        string sessionId = Turn.SessionId;
        if (!Endpoint.SessionConfigDict.TryGetValue(sessionId, out var Config))
        {
            if (!Endpoint.CanLoad) throw new NotSupportedException("当前 Cursor ACP 版本未声明 session/load");
            Config = await Rpc.RequestAsync("session/load", LoadParams(sessionId, Turn.Request.Cwd), Turn.Token, SessionTimeout).ConfigureAwait(false);
            Endpoint.SessionConfigDict[sessionId] = Config;
        }
        await Endpoint.SelectModelAsync(sessionId, Model, Config, Turn.Token).ConfigureAwait(false);
        using var Subscription = Rpc.Subscribe(Message => Message.Params.Text("sessionId") == sessionId);
        var Stream = new CursorWorkbenchAcpStream(Turn, Turns, Rpc);
        await Turn.StartedAsync().ConfigureAwait(false);
        Turn.Token.ThrowIfCancellationRequested();
        using var PumpLifetime = CancellationTokenSource.CreateLinkedTokenSource(Turn.Token);
        using var PromptLifetime = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        var Prompt = Rpc.RequestAsync("session/prompt", new { sessionId, prompt = ContentList },
            PromptLifetime.Token);
        EmptySessionDict.TryRemove(sessionId, out _);
        var Pump = ReadTurnAsync();
        try
        {
            if (await Task.WhenAny(Prompt, Pump).ConfigureAwait(false) == Pump) await Pump.ConfigureAwait(false);
            var Result = await Prompt.ConfigureAwait(false);
            Subscription.Dispose();
            await Pump.ConfigureAwait(false);
            await Stream.ReportPromptUsageAsync(Result).ConfigureAwait(false);
            if (Result.Text("stopReason") == "end_turn") await Stream.FinishChunkAsync().ConfigureAwait(false);
            return Result.RequiredText("stopReason") switch
            {
                "cancelled" => eWorkbenchCommandState.Cancelled,
                "end_turn" => eWorkbenchCommandState.Completed,
                var Reason => throw new IOException("Cursor ACP 轮次结束 " + Reason)
            };
        }
        catch (OperationCanceledException) when (Turn.Token.IsCancellationRequested)
        {
            if (Rpc.IsHealthy && !Prompt.IsCompleted)
            {
                using var Deadline = new CancellationTokenSource(StartupTimeout);
                try
                {
                    await Rpc.NotifyAsync("session/cancel", new { sessionId }, Deadline.Token).ConfigureAwait(false);
                    await Pump.WaitAsync(Deadline.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    while (Subscription.Reader.TryRead(out var Pending))
                        if (Pending.Method == "session/request_permission" && Pending.Id.ValueKind != JsonValueKind.Undefined)
                            await Rpc.RespondAsync(Pending.Id, CursorWorkbenchAcpStream.CancelledPermission, Deadline.Token).ConfigureAwait(false);
                    await Prompt.WaitAsync(Deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (Deadline.IsCancellationRequested) { Endpoint.Dispose(); }
            }
            throw;
        }
        finally
        {
            PumpLifetime.Cancel();
            PromptLifetime.Cancel();
            Subscription.Dispose();
            await Pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)Prompt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task ReadTurnAsync()
        {
            await foreach (var Message in Subscription.Reader.ReadAllAsync(PumpLifetime.Token).ConfigureAwait(false))
                await Stream.ReadAsync(Message, PumpLifetime.Token).ConfigureAwait(false);
        }
    }

    private static async Task<eWorkbenchCommandState> RunPrintAsync(CursorWorkbenchEndpoint Endpoint, CliWorkbenchTurn Turn, string Model)
    {
        if (Turn.Request.Attachments.Count != 0) throw new NotSupportedException("Cursor CLI 打印模式不支持图片");
        var ArgumentList = new List<string> { "--print", "--output-format", "stream-json", "--stream-partial-output",
            "--workspace", Turn.Request.Cwd, "--resume", Turn.SessionId };
        if (Model.Length > 0) ArgumentList.AddRange(["--model", Model]);
        ArgumentList.AddRange(["--", Turn.Request.ProviderPrompt]);
        var Info = CursorCli.StartInfo(Endpoint.CliPath, Turn.Request.Cwd, ArgumentList);
        var Stream = new CursorWorkbenchPrintStream(Turn);
        await Turn.StartedAsync().ConfigureAwait(false);
        var Execution = await CliWorkbenchProcess.RunAsync(Info, "Cursor CLI", null, Stream.ReadAsync, Turn.Token).ConfigureAwait(false);
        Turn.Token.ThrowIfCancellationRequested();
        CliWorkbenchProcess.CheckResult("Cursor CLI", Execution.ExitCode, Execution.Error, Stream.Result);
        await Stream.CompleteAsync().ConfigureAwait(false);
        return eWorkbenchCommandState.Completed;
    }

    public Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
        => Turns.CancelAsync(Seat, ClientRequestId, Cancellation);

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId, eWorkbenchApprovalDecision Decision, CancellationToken Cancellation)
        => Turns.RespondAsync(Seat, ApprovalId, Decision, Cancellation);

    public Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(InstanceId, CursorWorkbenchProvider.InstanceId);
        Cancellation.ThrowIfCancellationRequested();
        DesktopAppLauncher.Open("Cursor", "Cursor", _ => true);
        return Task.CompletedTask;
    }
    #endregion

    #region Connection
    private async Task<CursorWorkbenchEndpoint> GetEndpointAsync(ManagerSettings Settings, CancellationToken Cancellation, string? Cwd = null,
        string? SessionId = null, eWorkbenchPermissionMode PermissionMode = eWorkbenchPermissionMode.Auto)
    {
        Cancellation.ThrowIfCancellationRequested();
        string path = CursorCli.ResolvePath(CliWorkbenchJson.Optional(Settings.Cursor.CliPath));
        string cwd = ManagerPaths.Normalize(Cwd ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var Key = MakeKey(path, cwd, SessionId, PermissionMode);
        Task<CursorWorkbenchEndpoint> Opening;
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!EndpointDict.TryGetValue(Key, out var Previous) || Previous.IsFaulted || Previous.IsCanceled ||
                Previous.IsCompletedSuccessfully && !Previous.Result.IsHealthy)
            {
                if (Previous?.IsCompletedSuccessfully == true) Previous.Result.Dispose();
                if (SessionId is not null)
                {
                    foreach (var Other in EndpointDict.Keys.Where(Other => Other.Path == Key.Path && Other.Cwd == Key.Cwd &&
                                 Other.SessionId == SessionId && Other.PermissionMode != PermissionMode).ToArray())
                    {
                        EndpointDict.Remove(Other, out var Retired);
                        if (Retired!.IsCompletedSuccessfully) Retired.Result.Dispose();
                        else _ = CloseWhenReadyAsync(Retired);
                    }
                }
                Opening = Task.Run(() => SessionId is null ? OpenAsync(path, cwd, Lifetime.Token) :
                    CursorWorkbenchEndpoint.StartAcpAsync(path, cwd, Lifetime.Token, PermissionMode), Lifetime.Token);
                EndpointDict[Key] = Opening;
            }
            else Opening = Previous;
        }
        return await Opening.WaitAsync(Cancellation).ConfigureAwait(false);
    }

    private static EndpointKey MakeKey(string PathValue, string Cwd, string? SessionId,
        eWorkbenchPermissionMode PermissionMode = eWorkbenchPermissionMode.Auto)
        => new(PathValue.ToUpperInvariant(), ManagerPaths.Normalize(Cwd).ToUpperInvariant(), SessionId, PermissionMode);

    private bool CanSelectModel(CursorWorkbenchEndpoint Endpoint)
    {
        lock (Gate)
            return Endpoint.CanSelectModel || EndpointDict.Values.Any(Opening => Opening.IsCompletedSuccessfully &&
                Opening.Result.CliPath.Equals(Endpoint.CliPath, StringComparison.OrdinalIgnoreCase) &&
                Opening.Result.Rpc is not null && Opening.Result.CanSelectModel);
    }

    private static async Task<CursorWorkbenchEndpoint> OpenAsync(string PathValue, string Cwd, CancellationToken Cancellation)
    {
        try { return await CursorWorkbenchEndpoint.StartAcpAsync(PathValue, Cwd, Cancellation).ConfigureAwait(false); }
        catch (Exception Error) when (Error is CursorAcpVersionException or EndOfStreamException ||
                                      Error is CliRpcException { CodeValue: -32601 } or IOException { InnerException: JsonException })
        {
            if (Error is not (CursorAcpVersionException or CliRpcException { CodeValue: -32601 }))
            {
                var AcpHelp = await RunShortCliAsync(PathValue, Cwd, ["acp", "--help"], Cancellation).ConfigureAwait(false);
                if (AcpHelp.ExitCode == 0 || !Regex.IsMatch(AcpHelp.Error + "\n" + AcpHelp.Output,
                    @"\b(?:unknown|unrecognized|invalid|unsupported)\s+(?:sub)?command\s+['""`]?acp\b", RegexOptions.IgnoreCase))
                    throw;
            }
            var Help = await RunShortCliAsync(PathValue, Cwd, ["--help"], Cancellation).ConfigureAwait(false);
            if (Help.ExitCode != 0 || !Help.Output.Contains("--stream-partial-output", StringComparison.Ordinal) ||
                !Help.Output.Contains("stream-json", StringComparison.Ordinal)) throw;
            return new(PathValue, "stream-json · 当前 Cursor CLI 握手不支持 ACP · 交互审批不可用", null, default);
        }
    }

    private static async Task<(eWorkbenchAvailability Availability, string Detail)> ProbeAuthenticationAsync(string PathValue, CancellationToken Cancellation)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_API_KEY")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_AUTH_TOKEN")))
            return (eWorkbenchAvailability.Ready, "已配置环境凭据，凭据有效性由 Cursor 校验");
        try
        {
            var Status = await RunShortCliAsync(PathValue, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ["status"], Cancellation).ConfigureAwait(false);
            string output = Status.Output + "\n" + Status.Error;
            if (output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("Not authenticated", StringComparison.OrdinalIgnoreCase))
                return (eWorkbenchAvailability.NeedsLogin, "Cursor CLI 尚未登录，请执行 cursor-agent login 或配置环境凭据");
            if (Status.ExitCode == 0 && Status.Output.Contains("Logged in", StringComparison.OrdinalIgnoreCase))
                return (eWorkbenchAvailability.Ready, "Cursor CLI 已登录");
        }
        catch (Exception Error) when (Error is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (eWorkbenchAvailability.Ready, "Cursor CLI 认证状态探测失败，执行需要 CLI 登录或环境凭据");
        }
        return (eWorkbenchAvailability.Ready, "Cursor CLI 认证状态未确认，执行需要 CLI 登录或环境凭据");
    }

    private static async Task<CursorCliResult> RunShortCliAsync(string PathValue, string Cwd, IReadOnlyList<string> Args, CancellationToken Cancellation)
    {
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(StartupTimeout);
        try { return await new CursorCli().RunAsync(PathValue, Cwd, Args, null, Deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!Cancellation.IsCancellationRequested) { throw new TimeoutException("Cursor CLI 未按时响应 " + Args[^1]); }
    }

    private static object LoadParams(string SessionId, string Cwd) => new { sessionId = SessionId, cwd = Cwd, mcpServers = Array.Empty<object>() };

    public void Dispose()
    {
        Task<CursorWorkbenchEndpoint>[] EndpointList;
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            EndpointList = EndpointDict.Values.ToArray();
            EndpointDict.Clear();
        }
        Turns.Dispose();
        Lifetime.Cancel();
        foreach (var Opening in EndpointList)
        {
            if (Opening.IsCompletedSuccessfully) Opening.Result.Dispose();
            else _ = CloseWhenReadyAsync(Opening);
        }
    }

    private static async Task CloseWhenReadyAsync(Task<CursorWorkbenchEndpoint> Opening)
    {
        try { (await Opening.ConfigureAwait(false)).Dispose(); }
        catch (Exception Error) when (Error is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception) { }
    }
    #endregion
}
