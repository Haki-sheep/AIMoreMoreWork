using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer : IWorkbenchGateway
{
    private const int MaxRequestBytes = 1024 * 1024;
    private const int TerminalReplayCharacters = 64 * 1024;
    private const int MaxReplayEvents = 200;
    private const int MaxToolOutputBytes = 256 * 1024;
    private const string ToolOutputTruncatedMarker = "\n[输出已截断]";
    private static readonly int ToolOutputContentBytes = MaxToolOutputBytes - Encoding.UTF8.GetByteCount(ToolOutputTruncatedMarker);
    private static readonly TimeSpan ExchangeCodeLifetime = TimeSpan.FromSeconds(60);
    private readonly object LifecycleGate = new();
    private readonly object SeatGate = new();
    private readonly object TerminalGate = new();
    private readonly int RequestedPort;
    private readonly IWorkbenchSessionStore Store;
    private readonly IWorkbenchLeaseRegistry Leases;
    private readonly IWorkbenchGitService Git;
    private readonly IWorkbenchTerminalService Terminals;
    private readonly Func<ManagerSettings> LoadSettings;
    private readonly RelayStore? Relay;
    private readonly FormationStore? Formations;
    private readonly Func<CancellationToken, Task<string?>>? PickFolder;
    private readonly Func<Func<CancellationToken, Task<string?>>?>? GetFolderPicker;
    private readonly Dictionary<eWorkbenchProviderKind, IWorkbenchProvider> ProviderDict;
    private readonly HashSet<string> OriginHashList;
    private readonly Func<string, (byte[] Content, string ContentType)?>? StaticAssetResolver;
    private readonly string? StaticWebRoot;
    private readonly CancellationTokenSource Lifetime = new();
    private readonly HashSet<Task> RequestHashList = new();
    private readonly HashSet<Peer> PeerHashList = new();
    private readonly HashSet<Peer> TerminalPeerHashList = new();
    private readonly Dictionary<string, ActiveTurn> TurnDict = new(StringComparer.Ordinal);
    private readonly HashSet<string> RenamingSeatHashList = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TerminalReplay> TerminalReplayDict = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> ExchangeCodeDict = new(StringComparer.Ordinal);
    private readonly byte[] TokenList;
    private CancellationTokenRegistration StartupCancellation;
    private HttpListener? Listener;
    private Task? AcceptTask;
    private bool disposed;

    public Uri BaseUri { get; private set; }
    public string SessionToken { get; }

    public WorkbenchGatewayServer(IWorkbenchSessionStore Store, IWorkbenchLeaseRegistry Leases, IWorkbenchGitService Git,
        IWorkbenchTerminalService Terminals, IEnumerable<IWorkbenchProvider> Providers, Func<ManagerSettings>? LoadSettings = null,
        int Port = 0, IEnumerable<string>? AllowedOrigins = null,
        Func<string, (byte[] Content, string ContentType)?>? StaticAssetResolver = null, string? StaticWebRoot = null,
        RelayStore? Relay = null, FormationStore? Formations = null, Func<CancellationToken, Task<string?>>? PickFolder = null,
        FormationService? Formation = null, Func<Func<CancellationToken, Task<string?>>?>? GetFolderPicker = null)
    {
        if (Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
        this.Store = Store;
        this.Leases = Leases;
        this.Git = Git;
        this.Terminals = Terminals;
        this.LoadSettings = LoadSettings ?? SettingsStore.Load;
        this.Relay = Relay;
        this.Formations = Formations;
        this.PickFolder = PickFolder;
        this.GetFolderPicker = GetFolderPicker;
        this.Formation = Formation;
        ProviderDict = Providers.ToDictionary(Provider => Provider.Kind);
        OriginHashList = new HashSet<string>((AllowedOrigins ?? []).Select(Origin => NormalizeOrigin(Origin)
            ?? throw new ArgumentException("开发源必须是明确的 HTTP 或 HTTPS Origin", nameof(AllowedOrigins))), StringComparer.OrdinalIgnoreCase);
        this.StaticAssetResolver = StaticAssetResolver;
        this.StaticWebRoot = StaticWebRoot is null ? null : Path.GetFullPath(StaticWebRoot);
        RequestedPort = Port;
        BaseUri = MakeBaseUri(Port == 0 ? PickPort() : Port);
        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        TokenList = Encoding.ASCII.GetBytes(SessionToken);
    }

    #region Listener and HTTP authorization

    public string IssueOneTimeExchangeCode()
    {
        lock (LifecycleGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            long now = Stopwatch.GetTimestamp();
            foreach (var Entry in ExchangeCodeDict.Where(Entry => Stopwatch.GetElapsedTime(Entry.Value, now) >= ExchangeCodeLifetime).ToArray())
                ExchangeCodeDict.Remove(Entry.Key);
            string Code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            ExchangeCodeDict.Add(Code, now);
            return Code;
        }
    }

    public Task StartAsync(CancellationToken Cancellation)
    {
        lock (LifecycleGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Listener is not null) throw new InvalidOperationException("工作台网关已启动");
            Cancellation.ThrowIfCancellationRequested();
            for (int i = 0; ; i++)
            {
                var Server = new HttpListener();
                Server.Prefixes.Add(BaseUri.AbsoluteUri);
                try { Server.Start(); }
                catch (HttpListenerException Error) when (RequestedPort == 0 && i < 15 && Error.ErrorCode is 5 or 32 or 183 or 98 or 10048)
                {
                    Server.Close();
                    BaseUri = MakeBaseUri(PickPort());
                    continue;
                }
                catch { Server.Close(); throw; }

                try { RecoverInterruptedTurns(); }
                catch { Server.Close(); throw; }
                Listener = Server;
                if (Relay is not null) Relay.WorkbenchSessionCreated += OnRelaySessionCreated;
                ImportRelaySessions();
                Terminals.OutputReceived += OnTerminalOutput;
                Terminals.Exited += OnTerminalExit;
                StartupCancellation = Cancellation.Register(() => { Lifetime.Cancel(); Server.Close(); });
                AcceptTask = AcceptAsync(Server, Lifetime.Token);
                return Task.CompletedTask;
            }
        }
    }

    public void Dispose()
    {
        lock (LifecycleGate)
        {
            if (disposed) return;
            disposed = true;
            ExchangeCodeDict.Clear();
        }
        StartupCancellation.Dispose();
        if (Relay is not null) Relay.WorkbenchSessionCreated -= OnRelaySessionCreated;
        Lifetime.Cancel();
        List<Peer> ActivePeerList;
        lock (SeatGate) ActivePeerList = PeerHashList.ToList();
        foreach (var ActivePeer in ActivePeerList)
        {
            ActivePeer.Stop();
            try { ActivePeer.Socket.Abort(); } catch { }
        }
        Listener?.Close();
        if (AcceptTask is not null) WaitForShutdown(AcceptTask);
        Task[] RequestList;
        lock (LifecycleGate) RequestList = RequestHashList.ToArray();
        WaitForShutdown(Task.WhenAll(RequestList));
        var TargetProbe = ReadInFlightTargetProbe();
        if (TargetProbe is not null) WaitForShutdown(TargetProbe);
        Task[] TurnList;
        lock (SeatGate) TurnList = TurnDict.Values.Select(Turn => Turn.Completion).ToArray();
        WaitForShutdown(Task.WhenAll(TurnList));
        Terminals.OutputReceived -= OnTerminalOutput;
        Terminals.Exited -= OnTerminalExit;
        try
        {
            Terminals.Dispose();
            foreach (var Provider in ProviderDict.Values) Provider.Dispose();
        }
        finally
        {
            Store.Dispose();
            Lifetime.Dispose();
        }
    }

    private async Task AcceptAsync(HttpListener Server, CancellationToken Cancellation)
    {
        while (!Cancellation.IsCancellationRequested)
        {
            HttpListenerContext Context;
            try { Context = await Server.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) when (Cancellation.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (Cancellation.IsCancellationRequested) { break; }
            catch (HttpListenerException Error) when (Error.NativeErrorCode is 64 or 1229) { continue; }
            lock (LifecycleGate)
            {
                if (disposed || Cancellation.IsCancellationRequested) { Context.Response.Abort(); break; }
                var Request = Task.Run(() => HandleAsync(Context, Cancellation));
                RequestHashList.Add(Request);
                _ = Request.ContinueWith(Completed =>
                {
                    lock (LifecycleGate) RequestHashList.Remove(Completed);
                    if (Completed.IsFaulted) Trace.TraceError("Workbench HTTP: {0}", Completed.Exception);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext Context, CancellationToken Cancellation)
    {
        var Request = Context.Request;
        var Response = Context.Response;
        bool upgraded = false;
        try
        {
            string PathValue = Request.Url?.AbsolutePath ?? "";
            if (Request.RemoteEndPoint is not { } Remote || !IPAddress.IsLoopback(Remote.Address) || !ValidHost(Request.Headers["Host"]))
                throw new ApiError(403, "invalid_host", "网关仅接受指定的回环 Host");

            string? Origin = Request.Headers["Origin"];
            if (Origin is not null)
            {
                string? Normalized = NormalizeOrigin(Origin);
                if (Normalized is null || (!Normalized.Equals(BaseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) && !OriginHashList.Contains(Normalized)))
                    throw new ApiError(403, "invalid_origin", "Origin 未获工作台授权");
                Response.Headers["Access-Control-Allow-Origin"] = Normalized;
                Response.Headers["Vary"] = "Origin";
            }

            if (PathValue == "/ws/v1")
            {
                if (!TokenMatches(Request.QueryString["token"])) throw Unauthorized();
                if (!Request.IsWebSocketRequest) throw new ApiError(400, "websocket_required", "此路径需要 WebSocket 握手");
                var Connection = await Context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                upgraded = true;
                await ServePeerAsync(Connection.WebSocket, Cancellation).ConfigureAwait(false);
            }
            else if (PathValue == "/api/v1" || PathValue.StartsWith("/api/v1/", StringComparison.Ordinal))
            {
                Response.Headers["Cache-Control"] = "no-store";
                if (Request.HttpMethod == "OPTIONS" && Origin is not null && Request.Headers["Access-Control-Request-Method"] is not null)
                    WritePreflight(Context);
                else if (Request.HttpMethod == "POST" && PathValue == "/api/v1/auth/exchange")
                    await ExchangeCodeAsync(Context, Cancellation).ConfigureAwait(false);
                else
                {
                    if (!TokenMatches(Request.Headers[WorkbenchProtocol.TokenHeader])) throw Unauthorized();
                    await ServeApiAsync(Context, PathValue, Cancellation).ConfigureAwait(false);
                }
            }
            else if (PathValue is "/api" or "/ws" || PathValue.StartsWith("/api/", StringComparison.Ordinal) || PathValue.StartsWith("/ws/", StringComparison.Ordinal))
                throw NotFound("工作台路由不存在");
            else if (PathValue.StartsWith("/avatars/", StringComparison.Ordinal))
                await ServeAvatarAsync(Context, PathValue, Cancellation).ConfigureAwait(false);
            else if (PathValue.StartsWith("/attachments/", StringComparison.Ordinal))
                await ServeAttachmentAsync(Context, PathValue["/attachments/".Length..], Cancellation).ConfigureAwait(false);
            else if (PathValue.StartsWith("/outputs/", StringComparison.Ordinal))
                await ServeOutputAsync(Context, PathValue["/outputs/".Length..], Cancellation).ConfigureAwait(false);
            else await ServeStaticAsync(Context, PathValue, Cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { Response.Abort(); }
        catch (Exception Error) when (!upgraded)
        {
            var Failure = MapError(Error);
            try { await WriteJsonAsync(Response, Failure.Status, new { code = Failure.Code, message = Failure.Message }, Cancellation).ConfigureAwait(false); }
            catch (Exception WriteError) when (WriteError is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException) { Response.Abort(); }
        }
        finally { if (!upgraded) Response.Close(); }
    }

    private bool ValidHost(string? Host) => string.Equals(Host, "127.0.0.1:" + BaseUri.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        || (BaseUri.Port == 80 && Host == "127.0.0.1");

    private bool TokenMatches(string? Candidate)
    {
        if (Candidate is null || Candidate.Length != TokenList.Length) return false;
        Span<byte> CandidateList = stackalloc byte[TokenList.Length];
        Encoding.ASCII.GetBytes(Candidate.AsSpan(), CandidateList);
        return CryptographicOperations.FixedTimeEquals(TokenList, CandidateList);
    }

    private async Task ExchangeCodeAsync(HttpListenerContext Context, CancellationToken Cancellation)
    {
        var Body = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
        string Code = RequiredText(Body, "code");
        lock (LifecycleGate)
        {
            if (!ExchangeCodeDict.Remove(Code, out long issuedAt) || Stopwatch.GetElapsedTime(issuedAt) >= ExchangeCodeLifetime)
                throw new ApiError(401, "invalid_exchange_code", "工作台兑换码无效或已过期");
        }
        await WriteJsonAsync(Context.Response, 200, new { token = SessionToken }, Cancellation).ConfigureAwait(false);
    }

    private static string? NormalizeOrigin(string Origin)
    {
        if (Origin.Any(char.IsWhiteSpace) || !Uri.TryCreate(Origin, UriKind.Absolute, out var Address) ||
            Address.Scheme is not ("http" or "https") || Address.UserInfo.Length != 0 || Address.Host.Length == 0) return null;
        string Authority = Address.GetLeftPart(UriPartial.Authority);
        return Origin.Equals(Authority, StringComparison.OrdinalIgnoreCase) || Origin.Equals(Authority + "/", StringComparison.OrdinalIgnoreCase)
            ? Authority : null;
    }

    private static int PickPort()
    {
        var Socket = new TcpListener(IPAddress.Loopback, 0);
        Socket.Start();
        try { return ((IPEndPoint)Socket.LocalEndpoint).Port; }
        finally { Socket.Stop(); }
    }

    private static Uri MakeBaseUri(int Port) => new($"http://127.0.0.1:{Port.ToString(CultureInfo.InvariantCulture)}/");

    private static void WritePreflight(HttpListenerContext Context)
    {
        string? Method = Context.Request.Headers["Access-Control-Request-Method"];
        if (Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE")) throw new ApiError(405, "method_not_allowed", "跨源方法无效");
        string[] HeaderList = (Context.Request.Headers["Access-Control-Request-Headers"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (HeaderList.Any(Header => !Header.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
            !Header.Equals(WorkbenchProtocol.TokenHeader, StringComparison.OrdinalIgnoreCase))) throw new ApiError(403, "invalid_header", "跨源请求头无效");
        Context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE";
        Context.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, " + WorkbenchProtocol.TokenHeader;
        Context.Response.StatusCode = 204;
    }

    #endregion

    #region REST API

    private async Task ServeApiAsync(HttpListenerContext Context, string PathValue, CancellationToken Cancellation)
    {
        string[] PartList = PathValue.Split('/').Skip(3).Select(Uri.UnescapeDataString).ToArray();
        if (PartList.Length > 0 && PartList[0] == "settings")
        {
            await ServeEcosystemAsync(Context, PartList, Cancellation).ConfigureAwait(false);
            return;
        }
        string Method = Context.Request.HttpMethod;
        var Query = Context.Request.QueryString;
        object? Result;
        int status = 200;
        switch (PartList)
        {
            case ["bootstrap"] when Method == "GET":
                var TargetList = await GetTargetsAsync(string.Equals(Query["refreshTargets"], "true", StringComparison.OrdinalIgnoreCase), Cancellation).ConfigureAwait(false);
                ImportRelaySessions();
                var Preferences = ReadPreferences();
                lock (SeatGate) Result = new WorkbenchBootstrapResponse(WorkbenchProtocol.Version, Store.ListWorkspaces(), Store.ListGroups(),
                    Store.ListSeats().Select(WithActiveTurn).ToList(), TargetList, Preferences.Theme, Preferences);
                break;
            case ["preferences"] when Method == "GET":
                Result = ReadPreferences();
                break;
            case ["preferences"] when Method == "PUT":
                Result = UpdatePreferences(await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false));
                break;
            case ["preferences", "theme"] when Method == "PUT":
                var ThemeBody = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                string Theme = RequiredText(ThemeBody, "theme");
                SaveTheme(Theme);
                Result = new { theme = Theme };
                break;
            case ["targets"] when Method == "GET":
                Result = await GetTargetsAsync(true, Cancellation).ConfigureAwait(false);
                break;
            case ["activity"] when Method == "GET":
                Result = BuildActivitySnapshot();
                break;
            case ["formations"] when Method == "GET":
                Result = await ListFormationsAsync(Cancellation).ConfigureAwait(false);
                break;
            case ["formations"] when Method == "POST":
                Result = await CreateFormationAsync(await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                status = 201;
                break;
            case ["formations", var RunId, "attach"] when Method == "POST":
                var Attach = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                Result = await AttachFormationAsync(RunId, RequiredText(Attach, "workspaceId"), Cancellation).ConfigureAwait(false);
                break;
            case ["formations", var RunId, "action"] when Method == "POST":
                var Action = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                Result = await ApplyFormationActionAsync(RunId, RequiredText(Action, "action"), Cancellation).ConfigureAwait(false);
                break;
            case ["targets", "launch"] when Method == "POST":
                var Launch = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                var Provider = RequireProvider(EnumValue<eWorkbenchProviderKind>(RequiredText(Launch, "provider"), "provider"));
                await Provider.EnsureDesktopLaunchedAsync(LoadSettings(), RequiredText(Launch, "instanceId"), Cancellation).ConfigureAwait(false);
                await RefreshTargetsAfterLaunchAsync(Cancellation).ConfigureAwait(false);
                Result = null;
                break;
            case ["targets", var TargetKey, "sessions"] when Method == "GET":
                var Target = (await GetTargetsAsync(false, Cancellation).ConfigureAwait(false)).FirstOrDefault(Candidate => Candidate.Key == TargetKey)
                    ?? throw NotFound("Agent 目标不存在");
                Result = await RequireProvider(Target.Provider).ListExternalSessionsAsync(LoadSettings(), Target.InstanceId, Query["cwd"], Cancellation).ConfigureAwait(false);
                break;
            case ["workspaces"] when Method == "GET":
                Result = Store.ListWorkspaces();
                break;
            case ["workspaces"] when Method == "POST":
                Result = await CreateWorkspaceAsync(await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                status = 201;
                break;
            case ["workspaces", "pick-folder"] when Method == "POST":
                Result = await PickFolderAsync(Cancellation).ConfigureAwait(false);
                break;
            case ["workspaces", "import"] when Method == "POST":
                Result = await ImportWorkspacePathsAsync(await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                break;
            case ["workspaces", var WorkspaceId] when Method == "PATCH":
                var WorkspacePatch = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
                try { Result = await UpdateWorkspaceAsync(WorkspaceId, WorkspacePatch, Cancellation).ConfigureAwait(false); }
                finally { FormationGate.Release(); }
                break;
            case ["workspaces", var WorkspaceId] when Method == "DELETE":
                await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
                try { DeleteWorkspace(WorkspaceId); }
                finally { FormationGate.Release(); }
                Result = null;
                break;
            case ["groups"] when Method == "POST":
                var GroupBody = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
                try { Result = await CreateGroupAsync(GroupBody, Cancellation).ConfigureAwait(false); }
                finally { FormationGate.Release(); }
                status = 201;
                break;
            case ["groups", var GroupId] when Method == "PATCH":
                Result = await UpdateGroupAsync(GroupId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                break;
            case ["groups", var GroupId] when Method == "DELETE":
                await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
                try { await DeleteGroupWithSessionsAsync(GroupId, Cancellation); }
                finally { FormationGate.Release(); }
                Result = null;
                break;
            case ["external-sessions"] when Method == "GET":
                Result = await RequireProvider(EnumValue<eWorkbenchProviderKind>(Required(Query["provider"], "provider"), "provider"))
                    .ListExternalSessionsAsync(LoadSettings(), Required(Query["instanceId"], "instanceId"), Query["cwd"], Cancellation).ConfigureAwait(false);
                break;
            case ["seats", var SeatId, "history"] when Method == "GET":
                Result = await ReadSeatHistoryAsync(SeatId, Cancellation).ConfigureAwait(false);
                break;
            case ["seats", var SeatId, "context-usage"] when Method == "GET":
                var ContextSeat = RequireSeat(SeatId);
                var ContextUsage = ContextSeat.ExternalSessionId is not { Length: > 0 } ? null :
                    await RequireProvider(ContextSeat.Provider).ReadContextDetailsAsync(LoadSettings(), ContextSeat,
                        SeatWorkingDirectory(ContextSeat), Cancellation).ConfigureAwait(false);
                if (!SameNativeBinding(RequireSeat(SeatId), ContextSeat)) throw Conflict("会话绑定已改变 请刷新上下文");
                Result = new { usage = ContextUsage };
                break;
            case ["seats", var SeatId, "subagents"] when Method == "GET":
                Result = BuildSeatSubagents(SeatId);
                break;
            case ["seats", var SeatId, "subagents", var SubagentId] when Method == "GET":
                Result = await ReadSubagentContextAsync(SeatId, SubagentId, Cancellation).ConfigureAwait(false);
                break;
            case ["seats", var SeatId] when Method == "PATCH":
                var SeatPatch = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                if (Field(SeatPatch, "archived").ValueKind != JsonValueKind.Undefined)
                {
                    if (Field(SeatPatch, "title").ValueKind != JsonValueKind.Undefined) throw BadRequest("请分别提交归档和重命名");
                    Result = await ArchiveSeatAsync(SeatId, Flag(SeatPatch, "archived", false), Cancellation).ConfigureAwait(false);
                }
                else Result = await RenameSeatAsync(SeatId, Required(RequiredText(SeatPatch, "title").Trim(), "title"), Cancellation).ConfigureAwait(false);
                break;
            case ["seats", var SeatId] when Method == "DELETE":
                await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
                try
                {
                    var Seat = RequireSeat(SeatId);
                    if (RequireGroup(Seat.GroupId).FormationRunId is not null) throw Conflict("此席位关联原生编队，请从编队入口操作");
                    await ApplySeatLifecycleAsync([Seat], eWorkbenchSessionAction.Delete, () => DeleteSeat(SeatId), Cancellation);
                }
                finally { FormationGate.Release(); }
                Result = null;
                break;
            case ["seats", var SeatId, "messages"] when Method == "POST":
                var Message = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                Result = await QueueMessageAsync(SeatId, Message, Cancellation).ConfigureAwait(false);
                status = 202;
                break;
            case ["seats", var SeatId, "steer"] when Method == "POST":
                Result = await SteerTurnAsync(SeatId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                break;
            case ["seats", var SeatId, "attachments"] when Method == "POST":
                Result = await UploadAttachmentAsync(Context.Request, SeatId, Cancellation).ConfigureAwait(false);
                status = 201;
                break;
            case ["seats", var SeatId, "outputs", "preview"] when Method == "POST":
                Result = PrepareOutputPreview(SeatId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false));
                break;
            case ["seats", var SeatId, "outputs", "reveal"] when Method == "POST":
                RevealOutput(ResolveOutput(SeatId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false)));
                Result = null;
                break;
            case ["seats", var SeatId, "cancel"] when Method == "POST":
                await CancelTurnAsync(SeatId, await ReadBodyAsync(Context.Request, Cancellation, Optional: true).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                Result = null;
                break;
            case ["seats", var SeatId, "receipts", var ClientRequestId, "resolve"] when Method == "POST":
                Result = ResolveDeliveryUnknown(SeatId, ClientRequestId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false));
                break;
            case ["seats", var SeatId, "approvals", var ApprovalId] when Method == "POST":
                await RespondApprovalAsync(SeatId, ApprovalId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                Result = null;
                break;
            case ["seats", var SeatId, "user-inputs", var ItemId] when Method == "POST":
                await AnswerUserInputAsync(SeatId, ItemId, await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false), Cancellation).ConfigureAwait(false);
                Result = null;
                break;
            case ["workspaces", var WorkspaceId, "git", "status"] when Method == "GET":
                Result = await Git.GetStatusAsync(RequireWorkspace(WorkspaceId), Cancellation).ConfigureAwait(false);
                break;
            case ["workspaces", var WorkspaceId, "git", "diff"] when Method == "GET":
                bool staged = false;
                if (Query["staged"] is { } Staged && !bool.TryParse(Staged, out staged)) throw BadRequest("staged 必须是布尔值");
                Result = await Git.GetDiffAsync(RequireWorkspace(WorkspaceId), Required(Query["path"], "path"), staged, Cancellation).ConfigureAwait(false);
                break;
            case ["terminals"] when Method == "POST":
                var Create = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                lock (SeatGate)
                {
                    var Workspace = RequireWorkspace(RequiredText(Create, "workspaceId"));
                    Result = Terminals.Create(Workspace.Id, Workspace.RootPath, Integer(Create, "columns", 80), Integer(Create, "rows", 24));
                }
                status = 201;
                break;
            case ["terminals"] when Method == "GET":
                Result = Terminals.List(Query["workspaceId"]);
                break;
            case ["terminals", var TerminalId, "resize"] when Method == "POST":
                var Size = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                Terminals.Resize(TerminalId, Integer(Size, "columns"), Integer(Size, "rows"));
                Result = null;
                break;
            case ["terminals", var TerminalId] when Method == "DELETE":
                lock (SeatGate) CloseTerminal(TerminalId);
                Result = null;
                break;
            default: throw NotFound("工作台路由不存在");
        }

        if (Result is null) Context.Response.StatusCode = 204;
        else await WriteJsonAsync(Context.Response, status, Result, Cancellation).ConfigureAwait(false);
    }

    internal string ReadTheme() => Store is WorkbenchSessionStore Database ? Database.ReadTheme() : "dark";

    private void SaveTheme(string Theme)
    {
        if (Theme is not ("dark" or "light")) throw BadRequest("主题只能为 dark 或 light");
        if (Store is not WorkbenchSessionStore Database) throw new ApiError(503, "preferences_unavailable", "主题存储不可用");
        Database.SaveTheme(Theme);
    }

    private async Task<WorkbenchAgentTarget[]> ProbeTargetsAsync(CancellationToken Cancellation)
    {
        if (ProviderDict.Count == 0) return [];
        var Settings = LoadSettings();
        var TargetList = await Task.WhenAll(ProviderDict.Values.Select(ProbeAsync)).ConfigureAwait(false);
        return TargetList.SelectMany(Targets => Targets).ToArray();

        async Task<List<WorkbenchAgentTarget>> ProbeAsync(IWorkbenchProvider Provider)
        {
            try { return await Provider.ProbeTargetsAsync(Settings, Cancellation).ConfigureAwait(false); }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                Trace.TraceWarning("Workbench target probe {0}: {1}", Provider.Kind, Error.Message);
                return [];
            }
        }
    }

    private async Task<WorkbenchFolderPickResult> PickFolderAsync(CancellationToken Cancellation)
    {
        var Picker = GetFolderPicker is null ? PickFolder : GetFolderPicker();
        if (Picker is null) return new(false, false, null);
        string? Selected = await Picker(Cancellation).ConfigureAwait(false);
        string? Normalized = string.IsNullOrWhiteSpace(Selected) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(Selected));
        return new(true, Normalized is null, Normalized);
    }

    private WorkbenchActivitySnapshot BuildActivitySnapshot()
    {
        var Now = DateTimeOffset.UtcNow;
        var ItemList = new List<WorkbenchSubagentActivityItem>();
        int runningSeats = 0;
        int runningSubagents = 0;
        int attentionCount = 0;
        int activeFormations = 0;
        var RelayIdHashList = new HashSet<string>(StringComparer.Ordinal);
        var FormationRelayHashList = new HashSet<(string RunId, string RequestKey)>();
        Dictionary<(string InstanceId, string SessionId), WorkbenchSeatSession> NativeSeatDict;
        Dictionary<(string RunId, string MemberId), WorkbenchSeatSession> MemberSeatDict;

        lock (SeatGate)
        {
            var SeatList = Store.ListSeats();
            var GroupDict = Store.ListGroups().ToDictionary(Group => Group.Id, StringComparer.Ordinal);
            var OrderedSeatList = SeatList.OrderBy(Seat => GroupDict.GetValueOrDefault(Seat.GroupId)?.Archived == true).ToList();
            NativeSeatDict = OrderedSeatList.Where(Seat => !string.IsNullOrWhiteSpace(Seat.ExternalSessionId))
                .DistinctBy(Seat => (Seat.InstanceId, Seat.ExternalSessionId))
                .ToDictionary(Seat => (Seat.InstanceId, Seat.ExternalSessionId!));
            MemberSeatDict = OrderedSeatList.Where(Seat => Seat.FormationMemberId is not null && GroupDict.GetValueOrDefault(Seat.GroupId)?.FormationRunId is not null)
                .DistinctBy(Seat => (GroupDict[Seat.GroupId].FormationRunId, Seat.FormationMemberId))
                .ToDictionary(Seat => (GroupDict[Seat.GroupId].FormationRunId!, Seat.FormationMemberId!));
            var LockList = Store is WorkbenchSessionStore Database ? Database.ListDeliveryUnknownLocks() : [];
            var LockedHashList = LockList.Select(Lock => (Lock.InstanceId, Lock.ExternalSessionId)).ToHashSet();
            foreach (var Lock in LockList.OrderByDescending(Lock => Lock.UpdatedAt).DistinctBy(Lock => (Lock.InstanceId, Lock.ExternalSessionId)))
            {
                var Linked = NativeSeatDict.GetValueOrDefault((Lock.InstanceId, Lock.ExternalSessionId));
                attentionCount++;
                ItemList.Add(new("seat-unknown:" + (Linked?.Id ?? Lock.SeatId + ":" + Lock.ClientRequestId), eWorkbenchActivitySource.Workbench,
                    eWorkbenchActivityState.Attention, Linked?.Title ?? Lock.ExternalSessionId, ProviderLabel(Lock.Provider, Lock.InstanceId),
                    Lock.Provider, Lock.InstanceId, Linked?.Id, Linked?.WorkspaceId, "待核对", UnknownActivityDetail(Lock.ErrorMessage), Lock.UpdatedAt, Lock.UpdatedAt));
            }
            foreach (var Seat in SeatList)
            {
                bool activeTurn = TurnDict.TryGetValue(Seat.Id, out var Turn);
                if (activeTurn || Seat.Running)
                {
                    runningSeats++;
                    ItemList.Add(new(
                        "seat:" + Seat.Id,
                        eWorkbenchActivitySource.Workbench,
                        eWorkbenchActivityState.Running,
                        Seat.Title,
                        ProviderLabel(Seat.Provider, Seat.InstanceId),
                        Seat.Provider,
                        Seat.InstanceId,
                        Seat.Id,
                        Seat.WorkspaceId,
                        activeTurn && Turn!.UserCancellationRequested ? "正在停止" : "生成中",
                        activeTurn ? RelayLimits.Excerpt(Turn!.Request.Prompt, 72) : "运行中",
                        Seat.UpdatedAt,
                        Seat.UpdatedAt));
                }
                else
                {
                    if (Seat.ExternalSessionId is { } SessionId && LockedHashList.Contains((Seat.InstanceId, SessionId))) continue;
                    var ReceiptList = Store.ListReceipts(Seat.Id);
                    var Unknown = ReceiptList.LastOrDefault(Receipt => Receipt.State == eWorkbenchCommandState.DeliveryUnknown);
                    if (Unknown is not null)
                    {
                        attentionCount++;
                        ItemList.Add(new(
                            "seat-unknown:" + Seat.Id,
                            eWorkbenchActivitySource.Workbench,
                            eWorkbenchActivityState.Attention,
                            Seat.Title,
                            ProviderLabel(Seat.Provider, Seat.InstanceId),
                            Seat.Provider,
                            Seat.InstanceId,
                            Seat.Id,
                            Seat.WorkspaceId,
                            "待核对",
                            UnknownActivityDetail(Unknown.ErrorMessage),
                            Unknown.UpdatedAt,
                            Unknown.UpdatedAt));
                    }
                }
            }
        }

        if (Relay is not null)
        {
            try
            {
                foreach (var TaskItem in Relay.ListActiveTasks())
                {
                    RelayIdHashList.Add(TaskItem.Id);
                    if (!string.IsNullOrWhiteSpace(TaskItem.Channel.FormationRunId))
                        FormationRelayHashList.Add((TaskItem.Channel.FormationRunId, TaskItem.RequestKey));
                    bool blocked = RelayLimits.IsBlocked(TaskItem.State, TaskItem.Outcome, TaskItem.ProgressStage);
                    bool isRunning = !blocked && TaskItem.State is (eRelayState.Sending or eRelayState.Running or eRelayState.Returning or eRelayState.Recovering);
                    var eState = isRunning ? eWorkbenchActivityState.Running : eWorkbenchActivityState.Attention;
                    if (isRunning) runningSubagents++;
                    else attentionCount++;
                    string WorkerId = TaskItem.Channel.WorkerInstance.Id;
                    var Linked = NativeSeatDict.GetValueOrDefault((WorkerId, TaskItem.Channel.WorkerThreadId));
                    string WorkerName = string.IsNullOrWhiteSpace(TaskItem.Channel.WorkerInstance.Name) ? WorkerId : TaskItem.Channel.WorkerInstance.Name;
                    string Stage = string.IsNullOrWhiteSpace(TaskItem.ProgressStage) ? RelayLimits.StateText(TaskItem.State) : TaskItem.ProgressStage;
                    string Detail = string.IsNullOrWhiteSpace(TaskItem.ProgressMessage)
                        ? RelayLimits.Excerpt(TaskItem.Channel.WorkerTitle.Length > 0 ? TaskItem.Channel.WorkerTitle : TaskItem.Title, 72)
                        : RelayLimits.Excerpt(TaskItem.ProgressMessage, 72);
                    ItemList.Add(new(
                        "relay:" + TaskItem.Id,
                        eWorkbenchActivitySource.Relay,
                        eState,
                        string.IsNullOrWhiteSpace(TaskItem.Title) ? "联调子任务" : TaskItem.Title,
                        WorkerName,
                        Linked?.Provider ?? InferProviderKind(WorkerId),
                        WorkerId,
                        Linked?.Id,
                        Linked?.WorkspaceId,
                        Stage,
                        Detail,
                        TaskItem.CreatedAt,
                        TaskItem.ProgressAt ?? TaskItem.UpdatedAt));
                }
            }
            catch (Exception Error)
            {
                Trace.TraceWarning("Workbench activity relay read: {0}", Error.Message);
            }
        }

        if (Formations is not null)
        {
            try
            {
                var RunList = Formations.List().Where(Run => !Run.Archived && !Run.RemovedFromView && !Run.CardDeleted && Run.State != eFormationState.Completed).ToList();
                activeFormations = RunList.Count;
                foreach (var Run in RunList)
                {
                    var MemberDict = Run.MemberList.ToDictionary(Member => Member.Id, StringComparer.Ordinal);
                    foreach (var TaskItem in Run.TaskList)
                    {
                        var ActiveAttemptList = TaskItem.AttemptList
                            .Where(Attempt => Attempt.State is eFormationAttemptState.Dispatching or eFormationAttemptState.Running or eFormationAttemptState.AwaitingStop or eFormationAttemptState.DeliveryUnknown)
                            .ToList();
                        foreach (var Attempt in ActiveAttemptList)
                        {
                            // 若已关联 RelayTask 则由联调条目统计 避免重复计数
                            if (RelayIdHashList.Contains(Attempt.RelayId) || FormationRelayHashList.Contains((Run.Id,
                                Attempt.ControllerInstanceId + "/" + Attempt.ControllerSessionId + "/" + Attempt.RequestId)))
                                continue;
                            bool isRunning = Attempt.State is eFormationAttemptState.Dispatching or eFormationAttemptState.Running or eFormationAttemptState.AwaitingStop;
                            if (isRunning) runningSubagents++;
                            else attentionCount++;
                            MemberDict.TryGetValue(Attempt.MemberId, out var Member);
                            string InstanceId = Attempt.InstanceId.Length != 0 ? Attempt.InstanceId : Member?.InstanceId ?? "";
                            var Linked = MemberSeatDict.GetValueOrDefault((Run.Id, Attempt.MemberId)) ??
                                NativeSeatDict.GetValueOrDefault((InstanceId, Attempt.SessionId));
                            string AgentName = Member is not null && !string.IsNullOrWhiteSpace(Member.DisplayName)
                                ? Member.DisplayName
                                : string.IsNullOrWhiteSpace(Attempt.InstanceId) ? "编队成员" : Attempt.InstanceId;
                            string Stage = Attempt.State switch
                            {
                                eFormationAttemptState.Dispatching => "派发中",
                                eFormationAttemptState.Running => Attempt.Kind == eFormationAttemptKind.Review ? "审核中" : "执行中",
                                eFormationAttemptState.AwaitingStop => "等待停止",
                                eFormationAttemptState.DeliveryUnknown => "送达待核对",
                                _ => "进行中"
                            };
                            ItemList.Add(new(
                                "formation:" + Run.Id + ":" + Attempt.Id,
                                eWorkbenchActivitySource.Formation,
                                isRunning ? eWorkbenchActivityState.Running : eWorkbenchActivityState.Attention,
                                $"{Run.Theme} · {TaskItem.Title}",
                                AgentName,
                                Linked?.Provider ?? InferProviderKind(InstanceId),
                                InstanceId,
                                Linked?.Id,
                                Linked?.WorkspaceId,
                                Stage,
                                string.IsNullOrWhiteSpace(Attempt.Detail) ? TaskItem.ProcessingDetail : RelayLimits.Excerpt(Attempt.Detail, 72),
                                Attempt.NativeClaimedAt ?? Run.CreatedAt,
                                Attempt.NativeClaimedAt ?? Run.CreatedAt));
                        }
                    }
                }
            }
            catch (Exception Error)
            {
                Trace.TraceWarning("Workbench activity formation read: {0}", Error.Message);
            }
        }

        ItemList.Sort((Left, Right) =>
        {
            int stateOrder = Left.State.CompareTo(Right.State);
            return stateOrder != 0 ? stateOrder : Right.UpdatedAt.CompareTo(Left.UpdatedAt);
        });
        return new(runningSeats, runningSubagents, attentionCount, activeFormations, ItemList, Now);
    }

    private static string UnknownActivityDetail(string Message) => string.IsNullOrWhiteSpace(Message) ? "送达状态待确认" : RelayLimits.Excerpt(Message, 72);

    private static string ProviderLabel(eWorkbenchProviderKind Provider, string InstanceId) => Provider switch
    {
        eWorkbenchProviderKind.Codex => InstanceId == "primary" ? "Codex" : $"Codex ({InstanceId})",
        eWorkbenchProviderKind.Claude => "Claude Code",
        eWorkbenchProviderKind.Cursor => "Cursor",
        eWorkbenchProviderKind.Antigravity => "Antigravity",
        eWorkbenchProviderKind.Dsh => "DSH",
        _ => InstanceId
    };

    private static eWorkbenchProviderKind? InferProviderKind(string InstanceId)
    {
        if (string.IsNullOrWhiteSpace(InstanceId)) return null;
        if (InstanceId.Equals(ClaudeRelayRunner.InstanceId, StringComparison.OrdinalIgnoreCase) || InstanceId.StartsWith("claude", StringComparison.OrdinalIgnoreCase))
            return eWorkbenchProviderKind.Claude;
        if (InstanceId.Equals(CursorRelayRunner.InstanceId, StringComparison.OrdinalIgnoreCase) || InstanceId.StartsWith("cursor", StringComparison.OrdinalIgnoreCase))
            return eWorkbenchProviderKind.Cursor;
        if (InstanceId.Equals(AntigravityRelayRunner.InstanceId, StringComparison.OrdinalIgnoreCase) || InstanceId.StartsWith("antigravity", StringComparison.OrdinalIgnoreCase))
            return eWorkbenchProviderKind.Antigravity;
        if (InstanceId.Equals(DshRelayRunner.InstanceId, StringComparison.OrdinalIgnoreCase) || InstanceId.StartsWith("dsh", StringComparison.OrdinalIgnoreCase))
            return eWorkbenchProviderKind.Dsh;
        return eWorkbenchProviderKind.Codex;
    }

    private async Task<WorkbenchWorkspace> CreateWorkspaceAsync(JsonElement Body, CancellationToken Cancellation)
    {
        string InputPath = RequiredText(Body, "rootPath");
        if (!Path.IsPathFullyQualified(InputPath)) throw BadRequest("rootPath 必须是绝对路径");
        string Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(InputPath));
        if (!Directory.Exists(Root)) throw BadRequest("工作区目录不存在");
        string Title = OptionalText(Body, "name")?.Trim() ?? new DirectoryInfo(Root).Name;
        Required(Title, "name");
        var Now = DateTimeOffset.UtcNow;
        var Workspace = await ProbeWorkspaceGitAsync(new(NewId(), Title, Root, false, null, Now, Now), Cancellation).ConfigureAwait(false);
        WorkbenchWorkspace Saved;
        lock (SeatGate) Saved = Store.SaveWorkspace(Workspace);
        ImportRelaySessions();
        return Saved;
    }

    private void DeleteWorkspace(string WorkspaceId)
    {
        lock (SeatGate)
        {
            RequireWorkspace(WorkspaceId);
            var SeatList = Store.ListSeats().Where(Seat => Seat.WorkspaceId == WorkspaceId).ToList();
            if (SeatList.Any(Seat => TurnDict.ContainsKey(Seat.Id)))
                throw Conflict("工作区存在进行中的轮次");
            foreach (var Terminal in Terminals.List(WorkspaceId)) CloseTerminal(Terminal.TerminalId);
            Store.DeleteWorkspace(WorkspaceId);
            foreach (var Seat in SeatList) RemoveSeatSubscriptions(Seat.Id);
        }
    }

    private async Task<object> CreateGroupAsync(JsonElement Body, CancellationToken Cancellation)
    {
        var Workspace = RequireWorkspace(RequiredText(Body, "workspaceId"));
        string Cwd = Workspace.RootPath;
        if (OptionalText(Body, "rootPath") is { } RequestedRoot)
        {
            string Root = WorkspacePath(RequestedRoot);
            Cwd = Workspace.Roots.FirstOrDefault(Item => SameWorkspacePath(Item, Root)) ?? throw BadRequest("所选目录不在项目的源文件夹中");
        }
        if (!Directory.Exists(Cwd)) throw BadRequest("所选源文件夹当前不可用");
        var eKind = EnumValue<eWorkbenchGroupKind>(OptionalText(Body, "kind") ?? "single", "kind");
        if (eKind != eWorkbenchGroupKind.Single) throw BadRequest("此入口仅创建单会话组");
        var eProvider = EnumValue<eWorkbenchProviderKind>(RequiredText(Body, "provider"), "provider");
        var Provider = RequireProvider(eProvider);
        string InstanceId = RequiredText(Body, "instanceId");
        string? ExternalId = OptionalText(Body, "externalSessionId");
        if (ExternalId is not null) Required(ExternalId, "externalSessionId");
        bool deferNativeSession = ExternalId is null && Flag(Body, "deferNativeSession", false);
        string Title = Required(OptionalText(Body, "title")?.Trim() ?? "新会话", "title");
        var Target = deferNativeSession ? FindCachedTarget(eProvider, InstanceId) : Provider.SupportsEagerSessionCreation || CanManagePermissions(eProvider)
            ? await FindTargetAsync(eProvider, InstanceId, Cancellation).ConfigureAwait(false) : null;
        var ePermissionMode = Target?.Capabilities.SupportsPermissionMode == true ? ReadPreferences().DefaultPermissionMode : (eWorkbenchPermissionMode?)null;
        var Now = DateTimeOffset.UtcNow;
        var Group = new WorkbenchThreadGroup(NewId(), Workspace.Id, eKind, Title, null, false, Now, Now);
        var Seat = new WorkbenchSeatSession(NewId(), Group.Id, Workspace.Id, eProvider, InstanceId, ExternalId, Title,
            OptionalText(Body, "model") ?? "", OptionalText(Body, "thinking") ?? "",
            ExternalId is null ? eWorkbenchSeatOwner.Workbench : eWorkbenchSeatOwner.External, null, false, 0, Now, Now, ePermissionMode, WorkingDirectory: Cwd);
        var ItemList = new List<WorkbenchTranscriptItem>();
        if (ExternalId is not null)
        {
            var Settings = LoadSettings();
            var SessionList = await Provider.ListExternalSessionsAsync(Settings, InstanceId, null, Cancellation).ConfigureAwait(false);
            var Session = SessionList.Find(Candidate => Candidate.ExternalSessionId == ExternalId) ?? throw NotFound("找不到待挂载的外部会话 " + ExternalId);
            CheckSessionCwd(Session, Cwd);
            ItemList = await Provider.LoadHistoryAsync(Settings, Seat, Cancellation).ConfigureAwait(false);
        }
        else if (!deferNativeSession && Provider.SupportsEagerSessionCreation && Target?.Availability == eWorkbenchAvailability.Ready)
        {
            Seat = await TryMaterializeSeatAsync(Provider, Seat, Workspace, Cancellation).ConfigureAwait(false);
        }
        lock (SeatGate)
        {
            return Atomic(() =>
            {
                RequireWorkspace(Workspace.Id);
                Store.SaveGroup(Group);
                var Saved = Store.SaveSeat(Seat);
                ReplaceSeatHistory(Seat.Id, ItemList);
                return new { group = Group, seat = Saved };
            });
        }
    }

    private void ReplaceSeatHistory(string SeatId, IEnumerable<WorkbenchTranscriptItem> Items) =>
        Store.ReplaceItems(SeatId, Items.Select((Item, Index) => Item with { SeatId = SeatId, Seq = Index + 1L }).ToList());

    private static void CheckSessionCwd(WorkbenchExternalSession Session, string RootPath, bool RequireKnown = false)
    {
        if (string.IsNullOrWhiteSpace(RootPath)) return;
        if (string.IsNullOrWhiteSpace(Session.Cwd))
        {
            if (RequireKnown)
                throw new ApiError(409, "session_cwd_unknown", $"外部会话未报告有效工作目录，禁止向工作区 {RootPath} 发起写入");
            return;
        }
        if (!ManagerPaths.Same(Session.Cwd, RootPath))
            throw new ApiError(409, "session_cwd_mismatch", $"外部会话目录与工作区不匹配。会话目录：{Session.Cwd}，工作区：{RootPath}");
    }

    private async Task<WorkbenchThreadGroup> UpdateGroupAsync(string GroupId, JsonElement Body, CancellationToken Cancellation)
    {
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            var Group = RequireGroup(GroupId);
            string Title = Required(OptionalText(Body, "title")?.Trim() ?? Group.Title, "title");
            bool archived = Flag(Body, "archived", Group.Archived);
            if (Group.FormationRunId is { } RunId && Field(Body, "archived").ValueKind != JsonValueKind.Undefined)
                archived = (await ApplyFormationActionCoreAsync(RunId, archived ? "archive" : "unarchive", Cancellation).ConfigureAwait(false)).Archived;
            else if (Field(Body, "archived").ValueKind != JsonValueKind.Undefined)
            {
                await ApplySeatLifecycleAsync(Store.ListSeats(Group.Id).Where(Seat => !Seat.Archived).ToList(), archived ? eWorkbenchSessionAction.Archive : eWorkbenchSessionAction.Restore,
                    () => Store.SaveGroup(RequireGroup(Group.Id) with { Title = Title, Archived = archived, UpdatedAt = DateTimeOffset.UtcNow }), Cancellation);
                return RequireGroup(Group.Id);
            }
            lock (SeatGate)
                return Store.SaveGroup(RequireGroup(GroupId) with { Title = Title, Archived = archived, UpdatedAt = DateTimeOffset.UtcNow });
        }
        finally { FormationGate.Release(); }
    }

    private void DeleteGroup(string GroupId)
    {
        lock (SeatGate)
        {
            RequireGroup(GroupId);
            var SeatList = Store.ListSeats(GroupId);
            if (SeatList.Any(Seat => TurnDict.ContainsKey(Seat.Id))) throw Conflict("会话组存在进行中的轮次");
            Store.DeleteGroup(GroupId);
            foreach (var Seat in SeatList) RemoveSeatSubscriptions(Seat.Id);
        }
    }

    private WorkbenchHistoryResponse ReadHistory(string SeatId)
    {
        var Seat = RequireSeat(SeatId);
        var ReceiptList = Store.ListReceipts(SeatId);
        if (Store is WorkbenchSessionStore Database && !string.IsNullOrWhiteSpace(Seat.ExternalSessionId))
        {
            foreach (var Lock in Database.FindDeliveryUnknownLocks(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId))
            {
                if (!ReceiptList.Any(Receipt => Receipt.SeatId == Lock.SeatId && Receipt.ClientRequestId == Lock.ClientRequestId && Receipt.State == eWorkbenchCommandState.DeliveryUnknown))
                    ReceiptList.Add(new(Lock.ClientRequestId, Lock.SeatId, null, eWorkbenchCommandState.DeliveryUnknown, Lock.ErrorMessage, 0, Lock.UpdatedAt));
            }
        }
        var ItemList = Store.ListItems(SeatId);
        if (Seat.Provider == eWorkbenchProviderKind.Antigravity)
            ItemList = ItemList.Select(AntigravityWorkbenchHistory.NormalizeSystemNotice).ToList();
        bool deliveryUnknownPending = ReceiptList.Any(Receipt => Receipt.State == eWorkbenchCommandState.DeliveryUnknown) ||
            FindDeliveryUnknownRequestId(Seat, Seat.ExternalSessionId, ReceiptList) is not null;
        return new(WithActiveTurn(Seat), ItemList, ReceiptList, Store.CurrentWatermark(SeatId), deliveryUnknownPending,
            Store.ReadPlan(SeatId), Store.ReadContextUsage(SeatId));
    }

    private async Task<WorkbenchSeatSession> RenameSeatAsync(string SeatId, string Title, CancellationToken Cancellation)
    {
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            WorkbenchSeatSession Seat;
            string nativeId;
            string holder = "workbench-rename:" + NewId();
            lock (SeatGate)
            {
                Seat = RequireSeat(SeatId);
                if (Seat.Title == Title) return Seat;
                if (Seat.Provider != eWorkbenchProviderKind.Codex) return Commit(Seat);
                if (TurnDict.ContainsKey(SeatId) || Seat.Running) throw Conflict("请等待此席位轮次结束后重命名");
                if (Seat.ExternalSessionId is not { Length: > 0 } Id) return Commit(Seat);
                nativeId = Id;
                RequireNoDeliveryUnknown(Seat, nativeId);
                if (!Leases.TryAcquire(Seat.Provider, Seat.InstanceId, nativeId, holder, out string currentHolder))
                    throw Conflict("原生会话正在被其他操作使用 " + currentHolder);
                RenamingSeatHashList.Add(SeatId);
            }
            try
            {
                await RequireProvider(Seat.Provider).RenameSessionAsync(LoadSettings(), Seat, Title, Cancellation).ConfigureAwait(false);
                lock (SeatGate) return Commit(RequireSeat(SeatId));
            }
            finally
            {
                try { Leases.Release(Seat.Provider, Seat.InstanceId, nativeId, holder); }
                finally { lock (SeatGate) RenamingSeatHashList.Remove(SeatId); }
            }
        }
        finally { FormationGate.Release(); }

        WorkbenchSeatSession Commit(WorkbenchSeatSession Seat)
        {
            var EventList = new List<WorkbenchEventEnvelope>();
            var Updated = RecordSeat(Seat with { Title = Title, FormationTitleCustomized = Seat.FormationMemberId is not null ? true : null }, EventList);
            PublishEvents(EventList);
            return Updated;
        }
    }

    private void DeleteSeat(string SeatId)
    {
        lock (SeatGate)
        {
            var Seat = RequireSeat(SeatId);
            if (TurnDict.ContainsKey(SeatId)) throw Conflict("此席位已有进行中的轮次");
            if (RequireGroup(Seat.GroupId).Kind == eWorkbenchGroupKind.Single && Store.ListSeats(Seat.GroupId).Count == 1)
                Store.DeleteGroup(Seat.GroupId);
            else Store.DeleteSeat(SeatId);
            RemoveSeatSubscriptions(SeatId);
        }
    }

    private void RemoveSeatSubscriptions(string SeatId)
    {
        foreach (var Peer in PeerHashList) Peer.SeatHashList.Remove(SeatId);
    }

    #endregion

    #region Message dispatch and cancellation

    private async Task<MessageResponse> QueueMessageAsync(string SeatId, JsonElement Body, CancellationToken Cancellation, string? AnswerItemId = null)
    {
        string RequestId = RequiredText(Body, "clientRequestId");
        if (RequestId.Length > 256) throw BadRequest("clientRequestId 超过 256 字符");
        string Prompt = OptionalText(Body, "prompt") ?? "";
        string? Model = OptionalText(Body, "model");
        string? Thinking = OptionalText(Body, "thinking");
        var Permission = Field(Body, "permissionMode");
        eWorkbenchPermissionMode? ePermission = Permission.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null : ReadPermissionMode(Permission, "permissionMode");
        WorkbenchSeatSession Seat;
        WorkbenchThreadGroup Group;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            if (Store.FindReceipt(SeatId, RequestId) is { } Previous) return new(Previous, WithActiveTurn(Seat));
            Group = RequireGroup(Seat.GroupId);
            RequireSeatWritable(Seat, Group);
        }
        var AttachmentIdList = ReadAttachmentIds(Body);
        if (AttachmentIdList.Count == 0 && string.IsNullOrWhiteSpace(Prompt)) throw BadRequest("请输入消息或添加图片");

        if (Group.FormationRunId is not { } RunId) return await PrepareMessageAsync(Seat).ConfigureAwait(false);
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            lock (SeatGate)
            {
                Seat = RequireSeat(SeatId);
                if (Store.FindReceipt(SeatId, RequestId) is { } Previous) return new(Previous, WithActiveTurn(Seat));
                RequireSeatWritable(Seat, RequireGroup(Group.Id));
            }
            var Run = ReadFormationRun(RunId);
            RequireWritableFormation(Run);
            if (Seat.FormationMemberId is not { } MemberId) throw Conflict("工作台席位未关联原生编队成员");
            var Linked = await LinkFormationAsync(Run!, Seat.WorkspaceId, Cancellation, MemberId).ConfigureAwait(false);
            return await PrepareMessageAsync(Linked.Seats.Single(Item => Item.Id == SeatId)).ConfigureAwait(false);
        }
        finally { FormationGate.Release(); }

        async Task<MessageResponse> PrepareMessageAsync(WorkbenchSeatSession Prepared)
        {
            string Cwd = SeatWorkingDirectory(Prepared);
            var Request = new WorkbenchSendRequest(SeatId, RequestId, Prompt, Model ?? Prepared.Model,
                Thinking ?? (Model is not null && !Model.Equals(Prepared.Model, StringComparison.OrdinalIgnoreCase) ? "" : Prepared.Thinking), Cwd)
                { Attachments = ResolveAttachments(SeatId, AttachmentIdList), PermissionMode = ePermission };
            Request = await ValidateModelThinkingAsync(Prepared, Request, Cancellation).ConfigureAwait(false);
            await RequireNativeCursorPermissionAsync(Prepared, Request.PermissionMode, Cancellation).ConfigureAwait(false);
            if (Request.Attachments.Count != 0 &&
                await RequireProvider(Prepared.Provider).ValidateAttachmentsAsync(LoadSettings(), Prepared, Request, Cancellation).ConfigureAwait(false) is { } Error)
                throw new ApiError(400, Error.Code, Error.Message);
            return QueuePreparedMessage(Prepared, Request, Cancellation, AnswerItemId);
        }
    }

    private void RequireSeatWritable(WorkbenchSeatSession Seat, WorkbenchThreadGroup Group)
    {
        if (LifecycleSeatHashList.Contains(Seat.Id)) throw Conflict("正在同步原生会话状态");
        if (RenamingSeatHashList.Contains(Seat.Id)) throw Conflict("此席位正在同步原生标题");
        if (TurnDict.ContainsKey(Seat.Id) || Seat.Running) throw Conflict("此席位已有进行中的轮次");
        if (Group.Archived || Seat.Archived) throw Conflict("此会话已归档");
        if (Group.FormationRunId is { } RunId)
        {
            if (FormationLifecycleHashList.Contains(RunId)) throw Conflict("该编队正在处理归档状态");
            var Run = ReadFormationRun(RunId);
            RequireWritableFormation(Run);
            if (Seat.FormationMemberId is not { } MemberId) throw Conflict("工作台席位未关联编队成员");
            try { FormationService.RequireWorkbenchMember(Run!, MemberId, Seat.InstanceId); }
            catch (InvalidOperationException Error) { throw Conflict(Error.Message); }
        }
        if (Seat.Owner == eWorkbenchSeatOwner.Relay || Seat.Owner == eWorkbenchSeatOwner.Formation && Group.FormationRunId is null)
            throw Conflict("此席位由联调或编队写入");
    }

    private async Task<WorkbenchSendRequest> ValidateModelThinkingAsync(WorkbenchSeatSession Seat, WorkbenchSendRequest Request, CancellationToken Cancellation)
    {
        var Target = await FindTargetAsync(Seat.Provider, Seat.InstanceId, Cancellation).ConfigureAwait(false);
        if (Target is null && (CanManagePermissions(Seat.Provider) || Request.PermissionMode is not null))
            throw new ApiError(503, "permission_capability_unavailable", "暂时无法核对目标的访问权限能力，请刷新目标后重试");
        if (Request.Attachments.Count != 0 && Target?.Capabilities.SupportsImages != true)
            throw new ApiError(400, "images_not_supported", "此目标不支持发送图片");
        if (Target?.Capabilities.SupportsPermissionMode == true)
            Request = Request with { PermissionMode = Request.PermissionMode ?? Seat.PermissionMode ?? ReadPreferences().DefaultPermissionMode };
        else if (Request.PermissionMode is not null || Seat.PermissionMode is not null)
            throw new ApiError(400, "permission_mode_not_supported", "此目标由原生客户端管理访问权限");
        if (Target is null) return Request;
        if (Request.Model.Length == 0 && Request.Thinking.Length == 0) return Request;
        string model = Request.Model.Length == 0 ? Target.DefaultModel : Request.Model;
        if (Target.ModelAliasDict is { } AliasDict && AliasDict.TryGetValue(model, out var Alias))
        {
            model = Alias.Model;
            Request = Request with { Thinking = Request.Thinking.Length == 0 ? Alias.Thinking : Request.Thinking };
        }
        var ModelDict = Target.ModelThinkingDict;
        if (ModelDict is { Count: > 0 })
        {
            string? canonicalModel = ModelDict.Keys.FirstOrDefault(Id => Id.Equals(model, StringComparison.OrdinalIgnoreCase));
            if (Request.Thinking.Length != 0 && (canonicalModel is null || !Target.Capabilities.SupportsThinking ||
                !ModelDict[canonicalModel].Contains(Request.Thinking, StringComparer.Ordinal)))
                throw new ApiError(400, "unsupported_model_thinking", canonicalModel is null
                    ? $"无法确认模型 {model} 支持思考档位 {Request.Thinking}"
                    : $"模型 {canonicalModel} 不支持思考档位 {Request.Thinking}");
            return Request with { Model = canonicalModel ?? model };
        }
        if (Request.Thinking.Length != 0 && (!Target.Capabilities.SupportsThinking ||
            (Target.ThinkingList.Count != 0 && !Target.ThinkingList.Contains(Request.Thinking, StringComparer.Ordinal))))
            throw new ApiError(400, "unsupported_model_thinking", $"模型 {model} 不支持思考档位 {Request.Thinking}");
        return Request with { Model = model };
    }

    private MessageResponse QueuePreparedMessage(WorkbenchSeatSession Prepared, WorkbenchSendRequest Request, CancellationToken Cancellation, string? AnswerItemId)
    {
        string SeatId = Request.SeatId;
        string RequestId = Request.ClientRequestId;
        lock (SeatGate)
        {
            var Seat = RequireSeat(SeatId);
            if (Store.FindReceipt(SeatId, RequestId) is { } Previous) return new(Previous, WithActiveTurn(Seat));
            RequireSeatWritable(Seat, RequireGroup(Seat.GroupId));
            var FollowUp = Seat.Provider == eWorkbenchProviderKind.Codex ? null : FindPendingFollowUp(Seat.Id);
            if (AnswerItemId is not null && FollowUp?.ItemId != AnswerItemId) throw UserInputClosed();
            if (FollowUp is not null && AnswerItemId is null)
                throw new ApiError(409, "user_input_pending", "请先回答或跳过 Agent 的提问");
            if (!SameNativeBinding(Seat, Prepared)) throw Conflict("席位的原生会话已变化 请重新发送");
            if (Seat.PermissionMode != Prepared.PermissionMode) throw Conflict("席位的访问权限已变化 请重新发送");
            if (!SameWorkspacePath(Request.Cwd, SeatWorkingDirectory(Seat))) throw Conflict("席位的工作目录已变化 请重新发送");
            RequireCursorPermission(Seat, Seat.ExternalSessionId, Request.PermissionMode, IncludePending: true);
            if (!string.IsNullOrWhiteSpace(Seat.ExternalSessionId))
            {
                bool duplicateOnNative = Store.ListSeats().Any(Other =>
                    Other.Id != SeatId &&
                    Other.Provider == Seat.Provider &&
                    Other.InstanceId == Seat.InstanceId &&
                    Other.ExternalSessionId == Seat.ExternalSessionId &&
                    Store.FindReceipt(Other.Id, RequestId) is not null);
                if (!duplicateOnNative && Store is WorkbenchSessionStore DupDb)
                    duplicateOnNative = DupDb.FindDeliveryUnknownLocks(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId)
                        .Any(Lock => Lock.ClientRequestId == RequestId);
                if (duplicateOnNative)
                    throw new ApiError(409, "duplicate_client_request_id", "同一原生会话已存在相同 clientRequestId 请使用新的请求 ID");
            }
            RequireNoDeliveryUnknown(Seat, Seat.ExternalSessionId);
            var Turn = new ActiveTurn(Request, Cancellation);
            try
            {
                var EventList = new List<WorkbenchEventEnvelope>();
                var Result = Atomic(() =>
                {
                    if (FollowUp is not null)
                        RecordItem(FollowUp with { Status = eWorkbenchItemStatus.Completed }, WorkbenchEventTypes.ItemUpsert, EventList);
                    var Receipt = RecordReceipt(Seat.Id, RequestId, Turn.RequestTurnId, eWorkbenchCommandState.Accepted, "", EventList);
                    var UserItem = new WorkbenchTranscriptItem(Turn.UserItemId, SeatId, Turn.RequestTurnId, eWorkbenchItemKind.UserMessage,
                        eWorkbenchItemStatus.Completed, Request.Prompt, null, null, 0, DateTimeOffset.UtcNow,
                        Request.Attachments.Count == 0 ? null : Request.Attachments.Select(Item => Item.ToWire()).ToList());
                    RecordItem(UserItem, WorkbenchEventTypes.ItemUpsert, EventList);
                    var Running = Seat with { Running = true, Model = Request.Model, Thinking = Request.Thinking, PermissionMode = Request.PermissionMode };
                    return new MessageResponse(Receipt, RecordSeat(Running, EventList));
                });
                TurnDict.Add(SeatId, Turn);
                Turn.Completion = Task.Run(() => RunTurnAsync(Result.Seat, Turn));
                PublishEvents(EventList);
                return Result;
            }
            catch
            {
                Turn.Dispose();
                throw;
            }
        }
    }

    private async Task RunTurnAsync(WorkbenchSeatSession Seat, ActiveTurn Turn)
    {
        (IWorkbenchProvider Provider, ManagerSettings Settings, string ExternalId)? CreatedSession = null;
        FormationService.WorkbenchActivation? Activation = null;
        try
        {
            eWorkbenchCommandState eState;
            string ErrorMessage;
            bool monitoringStopped = false;
            try
            {
                Turn.Token.ThrowIfCancellationRequested();
                var Provider = RequireProvider(Seat.Provider);
                var Settings = LoadSettings();
                string? FormationRunId = RequireGroup(Seat.GroupId).FormationRunId;
                string? MemberId = Seat.FormationMemberId;
                string? TargetExternalId = Seat.ExternalSessionId;
                bool createdHere = false;
                if (TargetExternalId is null)
                {
                    if (FormationRunId is not null)
                    {
                        if (MemberId is null) throw Conflict("工作台席位未关联编队成员");
                        TargetExternalId = await RequireFormationService().EnsureWorkbenchMemberAsync(FormationRunId, MemberId, Seat.InstanceId, async () =>
                        {
                            string Id = await CreateSessionAsync().ConfigureAwait(false);
                            lock (SeatGate)
                            {
                                RequireNoDeliveryUnknown(Seat, Id);
                                AcquireLease(Seat, Id, Turn);
                            }
                            return Id;
                        }, Turn.Token).ConfigureAwait(false);
                    }
                    else TargetExternalId = await CreateSessionAsync().ConfigureAwait(false);
                }
                if (!createdHere && (Seat.Owner == eWorkbenchSeatOwner.External || FormationRunId is not null) && !string.IsNullOrWhiteSpace(Turn.Request.Cwd))
                {
                    var ExternalList = await Provider.ListExternalSessionsAsync(Settings, Seat.InstanceId, null, Turn.Token).ConfigureAwait(false);
                    var Matched = ExternalList.Find(Candidate => Candidate.ExternalSessionId == TargetExternalId)
                        ?? throw NotFound("找不到待写入的外部会话 " + TargetExternalId);
                    CheckSessionCwd(Matched, Turn.Request.Cwd, RequireKnown: true);
                }

                Task<WorkbenchCommandReceipt> SendTask = FormationRunId is null ? StartSend()
                    : await WithFormationRunAsync(FormationRunId, _ => StartSend(), Turn.Token).ConfigureAwait(false);
                var Receipt = await SendTask.ConfigureAwait(false);
                if (Receipt.ClientRequestId != Turn.Request.ClientRequestId || Receipt.SeatId != Seat.Id)
                    throw new InvalidDataException("供应商回执与发起请求不匹配");
                if (Receipt.State == eWorkbenchCommandState.Completed)
                    lock (SeatGate) Turn.TurnId ??= Receipt.TurnId;
                eState = Receipt.State is eWorkbenchCommandState.Queued or eWorkbenchCommandState.Accepted or eWorkbenchCommandState.Active
                    ? eWorkbenchCommandState.DeliveryUnknown : Receipt.State;
                ErrorMessage = eState != Receipt.State ? "供应商结束调用时未确认轮次结果" : Receipt.ErrorMessage;

                async Task<string> CreateSessionAsync()
                {
                    var Session = await Provider.CreateSessionAsync(Settings, Seat.InstanceId, Seat.Title, Turn.Request.Cwd,
                        Turn.Request.Model, Turn.Request.Thinking, Turn.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(Session.ExternalSessionId)) throw new InvalidDataException("供应商创建会话时未返回会话 ID");
                    CreatedSession = (Provider, Settings, Session.ExternalSessionId);
                    CheckSessionCwd(Session, Turn.Request.Cwd, RequireKnown: true);
                    createdHere = true;
                    return Session.ExternalSessionId;
                }

                Task<WorkbenchCommandReceipt> StartSend()
                {
                    lock (SeatGate)
                    {
                        if (RequireGroup(Seat.GroupId).Archived) throw Conflict("此会话组已归档");
                        if (FormationRunId is null) return Dispatch();
                        lock (WorkbenchLeaseRegistry.ReservationGate)
                        {
                            var Run = ReadFormationRun(FormationRunId);
                            RequireWritableFormation(Run);
                            var Member = FormationService.RequireWorkbenchMember(Run!, MemberId!, Seat.InstanceId);
                            if (Member.Role == eFormationRole.Coordinator) CheckFormationWorkspace(Run!, Turn.Request.Cwd);
                            if (Member.SessionId != TargetExternalId) throw Conflict("原生席位会话已变化 请重新发送");
                            return Dispatch(Seat.Provider != eWorkbenchProviderKind.Codex || !Run!.SetupOnly);
                        }
                    }
                }

                Task<WorkbenchCommandReceipt> Dispatch(bool bootstrapFormation = false)
                {
                    Turn.Token.ThrowIfCancellationRequested();
                    RequireNoDeliveryUnknown(Seat, TargetExternalId);
                    if (Turn.LeasedExternalId is null) AcquireLease(Seat, TargetExternalId, Turn);
                    RequireCursorPermission(Seat, TargetExternalId, Turn.Request.PermissionMode);
                    var EventList = new List<WorkbenchEventEnvelope>();
                    Atomic(() =>
                    {
                        if (Seat.Provider == eWorkbenchProviderKind.Cursor && Turn.Request.PermissionMode == eWorkbenchPermissionMode.Full &&
                            Store is WorkbenchSessionStore Database)
                            Database.MarkCursorSessionElevated(Seat.InstanceId, TargetExternalId);
                        if (Seat.ExternalSessionId != TargetExternalId)
                            Seat = RecordSeat(RequireSeat(Seat.Id) with { ExternalSessionId = TargetExternalId }, EventList);
                        RecordReceipt(Seat.Id, Turn.Request.ClientRequestId, Turn.RequestTurnId, eWorkbenchCommandState.Active, "", EventList);
                        return true;
                    });
                    PublishEvents(EventList);
                    if (FormationRunId is not null && Seat.Owner == eWorkbenchSeatOwner.Workbench && bootstrapFormation)
                        Activation = RequireFormationService().BeginWorkbenchActivation(FormationRunId, MemberId!, Seat.InstanceId,
                            TargetExternalId, Turn.Request.ClientRequestId);
                    Turn.DispatchStarted = true;
                    var Request = Seat.Provider == eWorkbenchProviderKind.Codex ? Turn.Request
                        : Turn.Request with { AgentInstructions = FollowUpInstructions(Turn.QuestionToken, Turn.Request.Prompt) };
                    if (Activation is not null)
                        Request = Request with { AgentInstructions = Activation.Prompt + "\n" + Request.AgentInstructions };
                    return Provider.SendMessageAsync(Settings, createdHere ? Seat with { Owner = eWorkbenchSeatOwner.Workbench } : Seat,
                        Request, Event => RecordProviderEvent(Turn, Event), Turn.Token);
                }
            }
            catch (OperationCanceledException Error)
            {
                monitoringStopped = true;
                eState = eWorkbenchCommandState.Failed;
                ErrorMessage = Turn.Token.IsCancellationRequested ? "工作台在发送消息前已停止" : Error.Message;
            }
            catch (Exception Error)
            {
                Trace.TraceError("Workbench provider {0} seat {1}: {2}", Seat.Provider, Seat.Id,
                    Activation is null ? Error.ToString() : Error.ToString().Replace(Activation.Credential, "[redacted]", StringComparison.Ordinal));
                eState = eWorkbenchCommandState.Failed;
                ErrorMessage = Error.Message;
            }
            lock (SeatGate)
            {
                if ((monitoringStopped || Turn.Token.IsCancellationRequested) && eState != eWorkbenchCommandState.Completed)
                {
                    if (Turn.TerminalState is { } eConfirmedState)
                        (eState, ErrorMessage) = (eConfirmedState, Turn.TerminalErrorMessage);
                    else if (Turn.DispatchStarted)
                        (eState, ErrorMessage) = (eWorkbenchCommandState.DeliveryUnknown, "工作台已停止跟踪，无法确认外部轮次结果");
                    else if (Turn.UserCancellationRequested)
                        (eState, ErrorMessage) = (eWorkbenchCommandState.Cancelled, "");
                }
                Turn.Finishing = true;
                if (Activation is not null)
                {
                    ErrorMessage = ErrorMessage.Replace(Activation.Credential, "[redacted]", StringComparison.Ordinal);
                    RequireFormationService().FinishWorkbenchActivation(Activation, eState == eWorkbenchCommandState.Completed, ErrorMessage);
                }
                FinishTurn(Turn, eState, ErrorMessage);
            }
        }
        catch (Exception Error)
        {
            Trace.TraceError("Workbench seat {0} could not record turn completion: {1}", Seat.Id, Error);
            throw;
        }
        finally
        {
            Task? Steering;
            lock (SeatGate)
            {
                Turn.Finishing = true;
                Steering = Turn.Steering?.Task;
            }
            if (Steering is not null) await Steering.ConfigureAwait(false);
            if (CreatedSession is { } Created)
            {
                try { await Created.Provider.ReleaseUnusedSessionAsync(Created.Settings, Seat.InstanceId, Created.ExternalId).ConfigureAwait(false); }
                catch (Exception Error) { Trace.TraceError("Workbench unused native session {0}: {1}", Created.ExternalId, Error); }
            }
            lock (SeatGate)
            {
                if (Turn.LeasedExternalId is { } ExternalId) Leases.Release(Seat.Provider, Seat.InstanceId, ExternalId, Turn.HolderKey);
                TurnDict.Remove(Seat.Id);
            }
            Turn.Dispose();
        }
    }

    private void AcquireLease(WorkbenchSeatSession Seat, string ExternalId, ActiveTurn Turn)
    {
        if (!Leases.TryAcquire(Seat.Provider, Seat.InstanceId, ExternalId, Turn.HolderKey, out string ConflictHolder))
            throw new ApiError(409, "lease_conflict", "外部会话已被占用：" + ConflictHolder);
        Turn.LeasedExternalId = ExternalId;
    }

    private async Task CancelTurnAsync(string SeatId, JsonElement Body, CancellationToken Cancellation)
    {
        string? RequestId = OptionalText(Body, "clientRequestId");
        ActiveTurn Turn;
        WorkbenchSeatSession Seat;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            if (!TurnDict.TryGetValue(SeatId, out var Active) || (RequestId is not null && Active.Request.ClientRequestId != RequestId)) return;
            Turn = Active;
            if (Turn.TerminalState is not null) return;
            bool hasActiveId = ReadSteerableTurnId(Turn) is not null;
            Turn.UserCancellationRequested = true;
            if (hasActiveId)
            {
                var EventList = new List<WorkbenchEventEnvelope>();
                Atomic(() => RecordSeat(Seat, EventList));
                PublishEvents(EventList);
            }
            if (!Turn.DispatchStarted)
            {
                Turn.RequestCancellation();
                return;
            }
        }
        await RequireProvider(Seat.Provider).CancelTurnAsync(LoadSettings(), Seat, Turn.Request.ClientRequestId, Cancellation).ConfigureAwait(false);
    }

    private async Task RespondApprovalAsync(string SeatId, string ApprovalId, JsonElement Body, CancellationToken Cancellation)
    {
        var eDecision = EnumValue<eWorkbenchApprovalDecision>(RequiredText(Body, "decision"), "decision");
        WorkbenchSeatSession Seat;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            if (!TurnDict.TryGetValue(SeatId, out var Turn) || Turn.LeasedExternalId is null) throw Conflict("此席位没有正在执行的工作台轮次");
        }
        await RequireProvider(Seat.Provider).RespondApprovalAsync(LoadSettings(), Seat, ApprovalId, eDecision, Cancellation).ConfigureAwait(false);
    }

    private void RequireNoDeliveryUnknown(WorkbenchSeatSession TargetSeat, string? ExternalId)
    {
        if (FindDeliveryUnknownRequestId(TargetSeat, ExternalId) is { } RequestId)
            throw new ApiError(409, "delivery_unknown_pending", $"外部会话存在未确认终态的请求 {RequestId}，请先核对原生端结果并解锁后再发送新消息");
    }

    private string? FindDeliveryUnknownRequestId(WorkbenchSeatSession TargetSeat, string? ExternalId,
        List<WorkbenchCommandReceipt>? SeatReceiptList = null)
    {
        if (!string.IsNullOrWhiteSpace(ExternalId) && Store is WorkbenchSessionStore Database)
        {
            var Lock = Database.FindDeliveryUnknownLockByInstance(TargetSeat.InstanceId, ExternalId);
            if (Lock is not null) return Lock.ClientRequestId;
        }
        var Own = (SeatReceiptList ?? Store.ListReceipts(TargetSeat.Id)).Find(Receipt => Receipt.State == eWorkbenchCommandState.DeliveryUnknown);
        if (Own is not null || string.IsNullOrWhiteSpace(ExternalId)) return Own?.ClientRequestId;
        var RelatedSeatList = Store.ListSeats().Where(Candidate =>
            Candidate.Id != TargetSeat.Id && Candidate.Provider == TargetSeat.Provider &&
            Candidate.InstanceId == TargetSeat.InstanceId && Candidate.ExternalSessionId == ExternalId);
        foreach (var Related in RelatedSeatList)
        {
            var Unknown = Store.ListReceipts(Related.Id).FirstOrDefault(Receipt => Receipt.State == eWorkbenchCommandState.DeliveryUnknown);
            if (Unknown is not null) return Unknown.ClientRequestId;
        }
        return null;
    }

    private WorkbenchCommandReceipt ResolveDeliveryUnknown(string SeatId, string ClientRequestId, JsonElement Body)
    {
        var eState = EnumValue<eWorkbenchCommandState>(RequiredText(Body, "state"), "state");
        if (eState is not (eWorkbenchCommandState.Completed or eWorkbenchCommandState.Failed or eWorkbenchCommandState.Cancelled))
            throw BadRequest("核对终态仅支持 completed、failed 或 cancelled");
        string errorMessage = OptionalText(Body, "errorMessage") ?? "";
        string? originSeatId = OptionalText(Body, "originSeatId");
        WorkbenchCommandReceipt Updated;
        string? ReleasedInstanceId = null;
        string? ReleasedExternalId = null;
        lock (SeatGate)
        {
            var Seat = RequireSeat(SeatId);
            var Existing = Store.FindReceipt(SeatId, ClientRequestId);
            List<WorkbenchDeliveryUnknownLock> AllMatchingLocks = Store is WorkbenchSessionStore Database && !string.IsNullOrWhiteSpace(Seat.ExternalSessionId)
                ? Database.FindDeliveryUnknownLocks(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId)
                    .Where(Lock => Lock.ClientRequestId == ClientRequestId)
                    .ToList()
                : [];
            WorkbenchDeliveryUnknownLock? TargetLock;
            string targetOriginSeatId;
            if (!string.IsNullOrWhiteSpace(originSeatId))
            {
                TargetLock = AllMatchingLocks.FirstOrDefault(Lock => Lock.SeatId == originSeatId);
                bool matchesSelfReceipt = originSeatId == SeatId && Existing?.State == eWorkbenchCommandState.DeliveryUnknown;
                if (TargetLock is null && !matchesSelfReceipt)
                    throw NotFound($"找不到席位 {originSeatId} 的待核对请求 {ClientRequestId}");
                targetOriginSeatId = originSeatId;
            }
            else if (AllMatchingLocks.Count > 1)
            {
                throw Conflict($"原生会话存在多条同号待核对请求 {ClientRequestId}，请指定 originSeatId 逐条核对");
            }
            else
            {
                TargetLock = AllMatchingLocks.FirstOrDefault();
                if (Existing is null && TargetLock is null)
                    throw NotFound("找不到待核对的请求回执 " + ClientRequestId);
                if (Existing is not null && Existing.State != eWorkbenchCommandState.DeliveryUnknown && TargetLock is null)
                    throw Conflict("仅 deliveryUnknown 状态的回执支持核对解锁");
                targetOriginSeatId = TargetLock?.SeatId ?? SeatId;
            }

            var EventList = new List<WorkbenchEventEnvelope>();
            Updated = Atomic(() =>
            {
                if (Store is WorkbenchSessionStore LockDatabase && TargetLock is { } Lock)
                    LockDatabase.DeleteDeliveryUnknownLock(Lock.Provider, Lock.InstanceId, Lock.ExternalSessionId, Lock.ClientRequestId, Lock.SeatId);
                var Receipt = ResolveReceipt();
                AppendDeliveryLockSnapshots(Seat, EventList);
                return Receipt;
            });
            PublishEvents(EventList);

            WorkbenchCommandReceipt ResolveReceipt()
            {
                if (Store.FindSeat(targetOriginSeatId) is { } Origin && SameNativeBinding(Origin, Seat) &&
                    Store.FindReceipt(targetOriginSeatId, ClientRequestId) is { State: eWorkbenchCommandState.DeliveryUnknown } OriginReceipt)
                {
                    return RecordReceipt(targetOriginSeatId, ClientRequestId, OriginReceipt.TurnId, eState, errorMessage, EventList);
                }
                return new WorkbenchCommandReceipt(ClientRequestId, targetOriginSeatId, null, eState, errorMessage, 0, DateTimeOffset.UtcNow);
            }
            if (!string.IsNullOrWhiteSpace(Seat.ExternalSessionId) &&
                (Store is not WorkbenchSessionStore RemainDatabase ||
                 RemainDatabase.FindDeliveryUnknownLocks(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId).Count == 0))
            {
                ReleasedInstanceId = Seat.InstanceId;
                ReleasedExternalId = Seat.ExternalSessionId;
            }
        }
        if (ReleasedInstanceId is not null && ReleasedExternalId is not null)
            WorkbenchLeaseRegistry.NotifyLeaseReleased(ReleasedInstanceId, ReleasedExternalId);
        return Updated;
    }

    private void RecoverInterruptedTurns()
    {
        lock (SeatGate)
        {
            void RunRecovery()
            {
                foreach (var Seat in Store.ListSeats())
                {
                    var ReceiptList = Store.ListReceipts(Seat.Id);
                    // 将旧版已落盘的 deliveryUnknown 回执迁入独立持久化锁表
                    if (Store is WorkbenchSessionStore LockDatabase && !string.IsNullOrWhiteSpace(Seat.ExternalSessionId))
                    {
                        foreach (var LegacyUnknown in ReceiptList.Where(Receipt => Receipt.State == eWorkbenchCommandState.DeliveryUnknown))
                            LockDatabase.SaveDeliveryUnknownLock(new(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId, LegacyUnknown.ClientRequestId, Seat.Id, LegacyUnknown.ErrorMessage, LegacyUnknown.UpdatedAt));
                    }
                    var OpenReceiptList = ReceiptList
                        .Where(Receipt => Receipt.State is eWorkbenchCommandState.Queued or eWorkbenchCommandState.Accepted or eWorkbenchCommandState.Active)
                        .ToList();
                    // 仅恢复本地正在运行或存在本地未结回执的席位，绝不篡改纯外部只读历史中的原生待决审批
                    if (!Seat.Running && OpenReceiptList.Count == 0) continue;
                    var EventList = new List<WorkbenchEventEnvelope>();
                    var OpenTurnHashList = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var Receipt in OpenReceiptList)
                    {
                        if (!string.IsNullOrEmpty(Receipt.TurnId)) OpenTurnHashList.Add(Receipt.TurnId);
                        RecordReceipt(Seat.Id, Receipt.ClientRequestId, Receipt.TurnId, eWorkbenchCommandState.DeliveryUnknown, "网关重启后无法确认原轮次结果", EventList);
                    }
                    if (OpenTurnHashList.Count > 0)
                    {
                        foreach (string turnId in OpenTurnHashList)
                            CloseOpenItems(Seat.Id, turnId, eWorkbenchItemStatus.Failed, EventList);
                    }
                    else if (Seat.Running)
                    {
                        CloseOpenItems(Seat.Id, null, eWorkbenchItemStatus.Failed, EventList);
                    }
                    if (Seat.Running) RecordSeat(Seat with { Running = false }, EventList);
                }
            }

            if (Store is WorkbenchSessionStore DatabaseStore) DatabaseStore.CompleteRecovery(RunRecovery);
            else RunRecovery();
        }
    }

    #endregion

    #region Provider events and transcript projection

    private Task RecordProviderEvent(ActiveTurn Turn, WorkbenchProviderEvent Event)
    {
        lock (SeatGate)
        {
            string SeatId = Turn.Request.SeatId;
            if (TurnDict.GetValueOrDefault(SeatId) != Turn) throw new InvalidOperationException("供应商向已结束的轮次发送事件");
            var Payload = WorkbenchWireJson.ToElement(Event.Payload);
            var eTerminalState = Event.EventType switch
            {
                WorkbenchEventTypes.TurnCompleted => eWorkbenchCommandState.Completed,
                WorkbenchEventTypes.TurnCancelled => eWorkbenchCommandState.Cancelled,
                WorkbenchEventTypes.TurnFailed => OptionalText(Payload, "state") == "deliveryUnknown" ? eWorkbenchCommandState.DeliveryUnknown : eWorkbenchCommandState.Failed,
                _ => (eWorkbenchCommandState?)null
            };
            if (Turn.DispatchStarted && Turn.Token.IsCancellationRequested && (eTerminalState is eWorkbenchCommandState.Cancelled or eWorkbenchCommandState.Failed))
                return Task.CompletedTask;
            if (Event.TurnId.Length != 0 && (eTerminalState is null || eTerminalState == eWorkbenchCommandState.Completed))
                Turn.TurnId = Event.TurnId;
            bool started = Event.EventType == WorkbenchEventTypes.TurnStarted && Event.TurnId.Length != 0;
            bool activeIdChanged = started && Turn.NativeTurnId != Event.TurnId;
            if (started) Turn.NativeTurnId = Event.TurnId;
            if (eTerminalState is not null)
            {
                Turn.TerminalEventType = Event.EventType;
                Turn.TerminalState = eTerminalState;
                Turn.TerminalErrorMessage = OptionalText(Payload, "errorMessage") ?? OptionalText(Payload, "message") ?? "";
            }
            string TurnId = Turn.TurnId ?? Turn.RequestTurnId;
            var EventList = new List<WorkbenchEventEnvelope>();
            Atomic(() =>
            {
                WorkbenchToolDetail? CompletedTool = null;
                EventList.Add(Append(SeatId, TurnId, Event.ItemId, Event.EventType,
                    (seq, Timestamp) => ProjectProviderEvent(SeatId, TurnId, Event.ItemId, Event.EventType, Payload, seq, Timestamp, out CompletedTool)));
                if (CompletedTool is not null) RecordToolPlan(SeatId, TurnId, CompletedTool, EventList);
                if (Event.EventType == WorkbenchEventTypes.TurnStarted)
                {
                    if (FindItem(SeatId, Turn.UserItemId) is { } UserItem && UserItem.TurnId != TurnId)
                        RecordItem(UserItem with { TurnId = TurnId }, WorkbenchEventTypes.ItemUpsert, EventList);
                    RecordReceipt(SeatId, Turn.Request.ClientRequestId, TurnId, eWorkbenchCommandState.Active, "", EventList);
                }
                if (eTerminalState is { } eState)
                    RecordReceipt(SeatId, Turn.Request.ClientRequestId, TurnId, eState, Turn.TerminalErrorMessage, EventList);
                if (activeIdChanged || eTerminalState is not null && Turn.NativeTurnId is not null)
                    RecordSeat(RequireSeat(SeatId), EventList);
                return true;
            });
            PublishEvents(EventList);
        }
        return Task.CompletedTask;
    }

    private JsonElement ProjectProviderEvent(string SeatId, string TurnId, string ItemId, string EventType, JsonElement Payload, long Seq,
        DateTimeOffset Timestamp, out WorkbenchToolDetail? CompletedTool)
    {
        CompletedTool = null;
        switch (EventType)
        {
            case WorkbenchEventTypes.ContextUpdated:
                var Sample = Payload.Deserialize<WorkbenchContextUsage>(WorkbenchWireJson.Options) ?? throw new InvalidDataException("上下文采样为空");
                if (Sample.UsedTokens is null && Sample.UsedPercentage is null && Sample.Details?.Count > 0 &&
                    Store.ReadContextUsage(SeatId) is { } PreviousUsage)
                    Sample = PreviousUsage with { Details = Sample.Details };
                Store.SaveContextUsage(SeatId, Sample);
                return WorkbenchWireJson.ToElement(Sample);
            case WorkbenchEventTypes.PlanUpdated:
                var Plan = Payload.Deserialize<WorkbenchPlan>(WorkbenchWireJson.Options) ?? throw new InvalidDataException("供应商计划为空");
                return SavePlan(SeatId, Plan with { TurnId = TurnId });
            case WorkbenchEventTypes.TextDelta:
            case WorkbenchEventTypes.ReasoningDelta:
                RequireItemId(ItemId);
                string Delta = OptionalText(Payload, "delta") ?? OptionalText(Payload, "text") ?? throw new InvalidDataException("供应商 delta 缺少文本");
                var Previous = FindItem(SeatId, ItemId);
                var eKind = EventType == WorkbenchEventTypes.ReasoningDelta ? eWorkbenchItemKind.Reasoning : eWorkbenchItemKind.AssistantMessage;
                Store.UpsertItem(new(ItemId, SeatId, TurnId, Previous?.Kind ?? eKind, eWorkbenchItemStatus.Streaming,
                    (Previous?.Text ?? "") + Delta, Previous?.Tool, Previous?.Approval, Seq, Timestamp, Phase: Previous?.Phase));
                return Payload;
            case WorkbenchEventTypes.ItemUpsert:
                RequireItemId(ItemId);
                var ItemData = Field(Payload, "item");
                if (ItemData.ValueKind == JsonValueKind.Undefined) ItemData = Payload;
                if (Field(ItemData, "kind").ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("供应商 item 缺少 kind");
                var Item = ItemData.Deserialize<WorkbenchTranscriptItem>(WorkbenchWireJson.Options) ?? throw new InvalidDataException("供应商 item 为空");
                return WorkbenchWireJson.ToElement(Store.UpsertItem(Item with { ItemId = ItemId, SeatId = SeatId, TurnId = TurnId, Seq = Seq, UpdatedAt = Timestamp }));
            case WorkbenchEventTypes.ToolUpdate:
                return ProjectToolUpdate(SeatId, TurnId, ItemId, Payload, Seq, Timestamp, out CompletedTool);
            case WorkbenchEventTypes.ApprovalRequested:
            case WorkbenchEventTypes.ApprovalResolved:
                RequireItemId(ItemId);
                var ApprovalData = Field(Payload, "approval");
                var Approval = (ApprovalData.ValueKind == JsonValueKind.Undefined ? Payload : ApprovalData).Deserialize<WorkbenchApprovalDetail>(WorkbenchWireJson.Options)
                    ?? throw new InvalidDataException("供应商 approval 为空");
                Approval = Approval with { Resolved = EventType == WorkbenchEventTypes.ApprovalResolved };
                Store.UpsertItem(new(ItemId, SeatId, TurnId, eWorkbenchItemKind.Approval,
                    Approval.Resolved ? eWorkbenchItemStatus.Completed : eWorkbenchItemStatus.Pending,
                    Approval.Description, null, Approval, Seq, Timestamp));
                return Payload;
            case WorkbenchEventTypes.Error:
                string ErrorId = ItemId.Length == 0 ? "error-" + Seq.ToString(CultureInfo.InvariantCulture) : ItemId;
                string Message = OptionalText(Payload, "message") ?? OptionalText(Payload, "errorMessage") ?? "执行失败";
                Store.UpsertItem(new(ErrorId, SeatId, TurnId, eWorkbenchItemKind.SystemNotice, eWorkbenchItemStatus.Failed, Message, null, null, Seq, Timestamp));
                return Payload;
            default:
                return Payload;
        }
    }

    private JsonElement ProjectToolUpdate(string SeatId, string TurnId, string ItemId, JsonElement Payload, long Seq, DateTimeOffset Timestamp,
        out WorkbenchToolDetail? CompletedTool)
    {
        CompletedTool = null;
        RequireItemId(ItemId);
        var Previous = FindItem(SeatId, ItemId);
        var PreviousTool = Previous?.Tool;
        var ItemData = Field(Payload, "item");
        if (ItemData.ValueKind == JsonValueKind.Undefined) ItemData = Payload;
        var ToolData = Field(ItemData, "tool");
        if (ToolData.ValueKind == JsonValueKind.Undefined) ToolData = ItemData;

        string PriorOutput = PreviousTool?.OutputText ?? "";
        string? IncomingDelta = OptionalText(Payload, "outputDelta") ?? OptionalText(ItemData, "outputDelta") ?? OptionalText(ToolData, "outputDelta");
        string? FullOutput = IncomingDelta is null ? OptionalText(ToolData, "outputText") : null;
        string Output = PriorOutput;
        bool truncated = PriorOutput.EndsWith(ToolOutputTruncatedMarker, StringComparison.Ordinal);
        if (IncomingDelta is not null)
            Output = AppendToolOutput(PriorOutput, IncomingDelta.AsSpan());
        else if (FullOutput is { Length: > 0 })
        {
            string PriorPrefix = truncated ? PriorOutput[..^ToolOutputTruncatedMarker.Length] : PriorOutput;
            bool providerTruncated = FullOutput.EndsWith(ToolOutputTruncatedMarker, StringComparison.Ordinal);
            string FullPrefix = providerTruncated ? FullOutput[..^ToolOutputTruncatedMarker.Length] : FullOutput;
            if (FullPrefix.StartsWith(PriorPrefix, StringComparison.Ordinal))
                Output = AppendToolOutput(PriorOutput, FullPrefix.AsSpan(PriorPrefix.Length));
            else if (!providerTruncated || !PriorPrefix.StartsWith(FullPrefix, StringComparison.Ordinal))
                Output = AppendToolOutput("", FullPrefix.AsSpan());
            if (providerTruncated && !Output.EndsWith(ToolOutputTruncatedMarker, StringComparison.Ordinal))
            {
                Output = AppendToolOutput("", Output.AsSpan());
                if (!Output.EndsWith(ToolOutputTruncatedMarker, StringComparison.Ordinal)) Output += ToolOutputTruncatedMarker;
            }
        }

        var Tool = new WorkbenchToolDetail(
            OptionalText(ToolData, "callId") ?? PreviousTool?.CallId ?? ItemId,
            OptionalText(ToolData, "name") ?? PreviousTool?.Name ?? "",
            OptionalText(ToolData, "inputJson") ?? PreviousTool?.InputJson ?? "",
            Output, Flag(ToolData, "isError", PreviousTool?.IsError ?? false));
        string Text = OptionalText(ItemData, "text") ?? Previous?.Text ?? "";
        var eStatus = OptionalText(ItemData, "status") is { } Status ? EnumValue<eWorkbenchItemStatus>(Status, "status")
            : Tool.IsError ? eWorkbenchItemStatus.Failed : Previous?.Status ?? eWorkbenchItemStatus.Running;
        var Updated = new WorkbenchTranscriptItem(ItemId, SeatId, TurnId, eWorkbenchItemKind.ToolCall, eStatus, Text, Tool, null, Seq, Timestamp);
        if (Previous is null || (Updated with { Seq = Previous.Seq, UpdatedAt = Previous.UpdatedAt }) != Previous)
        {
            Store.UpsertItem(Updated);
            if (eStatus == eWorkbenchItemStatus.Completed && !Tool.IsError) CompletedTool = Tool;
        }

        string? Delta = null;
        string? Replacement = null;
        if (Output != PriorOutput)
        {
            if ((IncomingDelta is not null || PriorOutput.Length != 0) && Output.StartsWith(PriorOutput, StringComparison.Ordinal))
                Delta = Output[PriorOutput.Length..];
            else
                Replacement = Output;
        }
        else if (IncomingDelta is not null) Delta = "";

        var ToolPatch = new
        {
            callId = Tool.CallId != PreviousTool?.CallId ? Tool.CallId : null,
            name = Tool.Name != PreviousTool?.Name ? Tool.Name : null,
            inputJson = Tool.InputJson != PreviousTool?.InputJson ? Tool.InputJson : null,
            outputText = Replacement,
            isError = Tool.IsError != PreviousTool?.IsError ? (bool?)Tool.IsError : null
        };
        bool metadataChanged = ToolPatch.callId is not null || ToolPatch.name is not null || ToolPatch.inputJson is not null ||
            ToolPatch.outputText is not null || ToolPatch.isError is not null;
        return WorkbenchWireJson.ToElement(new
        {
            status = eStatus != Previous?.Status ? (eWorkbenchItemStatus?)eStatus : null,
            text = Text != Previous?.Text ? Text : null,
            tool = metadataChanged ? ToolPatch : null,
            outputDelta = Delta,
            outputTruncated = Output.EndsWith(ToolOutputTruncatedMarker, StringComparison.Ordinal) && Output != PriorOutput ? (bool?)true : null
        });
    }

    private JsonElement SavePlan(string SeatId, WorkbenchPlan Plan)
    {
        Store.SavePlan(SeatId, Plan.Steps.Count == 0 ? null : Plan);
        return WorkbenchWireJson.ToElement(Plan);
    }

    private void RecordToolPlan(string SeatId, string TurnId, WorkbenchToolDetail Tool, List<WorkbenchEventEnvelope> EventList)
    {
        if (!WorkbenchPlans.IsTaskTool(Tool.Name)) return;
        var eProvider = RequireSeat(SeatId).Provider;
        var Previous = Store.ReadPlan(SeatId);
        var StepList = WorkbenchPlans.ReadTool(eProvider, Tool, Previous);
        if (StepList is null || Previous is not null && Previous.TurnId == TurnId && Previous.Steps.SequenceEqual(StepList)) return;
        EventList.Add(Append(SeatId, TurnId, "", WorkbenchEventTypes.PlanUpdated,
            (_, _) => SavePlan(SeatId, new(TurnId, StepList))));
    }

    private static string AppendToolOutput(string PriorOutput, ReadOnlySpan<char> Fragment)
    {
        if (PriorOutput.EndsWith(ToolOutputTruncatedMarker, StringComparison.Ordinal) || Fragment.IsEmpty) return PriorOutput;
        int remaining = ToolOutputContentBytes - Encoding.UTF8.GetByteCount(PriorOutput);
        if (remaining < 0) return AppendToolOutput("", PriorOutput.AsSpan());
        int length = 0;
        foreach (var Character in Fragment.EnumerateRunes())
        {
            if (Character.Utf8SequenceLength > remaining)
                return string.Concat(PriorOutput.AsSpan(), Fragment[..length], ToolOutputTruncatedMarker.AsSpan());
            remaining -= Character.Utf8SequenceLength;
            length += Character.Utf16SequenceLength;
        }
        return string.Concat(PriorOutput.AsSpan(), Fragment);
    }

    private void FinishTurn(ActiveTurn Turn, eWorkbenchCommandState State, string ErrorMessage)
    {
        string SeatId = Turn.Request.SeatId;
        string TurnId = Turn.TurnId ?? Turn.RequestTurnId;
        string EventType = State switch
        {
            eWorkbenchCommandState.Completed => WorkbenchEventTypes.TurnCompleted,
            eWorkbenchCommandState.Cancelled => WorkbenchEventTypes.TurnCancelled,
            _ => WorkbenchEventTypes.TurnFailed
        };
        var eItemStatus = State switch
        {
            eWorkbenchCommandState.Completed => eWorkbenchItemStatus.Completed,
            eWorkbenchCommandState.Cancelled => eWorkbenchItemStatus.Cancelled,
            _ => eWorkbenchItemStatus.Failed
        };
        var EventList = new List<WorkbenchEventEnvelope>();
        Atomic(() =>
        {
            if (FindItem(SeatId, Turn.UserItemId) is { } UserItem && UserItem.TurnId != TurnId)
                RecordItem(UserItem with { TurnId = TurnId }, WorkbenchEventTypes.ItemUpsert, EventList);
            CloseOpenItems(SeatId, TurnId, eItemStatus, EventList);
            if (Turn.TerminalEventType != EventType)
                EventList.Add(Append(SeatId, TurnId, "", EventType, (_, _) => WorkbenchWireJson.ToElement(new
                {
                    clientRequestId = Turn.Request.ClientRequestId, state = State, errorMessage = ErrorMessage
                })));
            if (Store.FindReceipt(SeatId, Turn.Request.ClientRequestId) is not { } Receipt ||
                Receipt.State != State || Receipt.TurnId != TurnId || Receipt.ErrorMessage != ErrorMessage)
                RecordReceipt(SeatId, Turn.Request.ClientRequestId, TurnId, State, ErrorMessage, EventList);
            var Seat = RequireSeat(SeatId);
            if (State == eWorkbenchCommandState.Completed && Seat.Provider != eWorkbenchProviderKind.Codex)
                RecordFollowUpQuestion(Turn, TurnId, EventList);
            RecordSeat(Seat with { Running = false }, EventList);
            return true;
        });
        PublishEvents(EventList);
    }

    private void CloseOpenItems(string SeatId, string? TurnId, eWorkbenchItemStatus Status, List<WorkbenchEventEnvelope> EventList)
    {
        foreach (var Item in Store.ListItems(SeatId))
        {
            if (TurnId is not null && Item.TurnId != TurnId) continue;
            if (Item.UserInput is { FollowUp: true }) continue;
            if (Item.Approval is { Resolved: false } Approval)
                RecordItem(Item with { Status = Status == eWorkbenchItemStatus.Completed ? eWorkbenchItemStatus.Failed : Status,
                    Approval = Approval with { Resolved = true } }, WorkbenchEventTypes.ItemUpsert, EventList);
            else if (Item.Status is eWorkbenchItemStatus.Streaming or eWorkbenchItemStatus.Running or eWorkbenchItemStatus.Pending)
                RecordItem(Item with { Status = Item.Kind == eWorkbenchItemKind.UserInput && Status == eWorkbenchItemStatus.Completed
                    ? eWorkbenchItemStatus.Cancelled : Status }, WorkbenchEventTypes.ItemUpsert, EventList);
        }
    }

    private WorkbenchCommandReceipt RecordReceipt(string SeatId, string RequestId, string? TurnId, eWorkbenchCommandState State,
        string ErrorMessage, List<WorkbenchEventEnvelope> EventList)
    {
        bool terminal = State is eWorkbenchCommandState.Completed or eWorkbenchCommandState.Failed or eWorkbenchCommandState.Cancelled;
        bool lockChanged = State == eWorkbenchCommandState.DeliveryUnknown ||
            (terminal && Store is not WorkbenchSessionStore &&
             Store.FindReceipt(SeatId, RequestId)?.State == eWorkbenchCommandState.DeliveryUnknown);
        var Seat = lockChanged || terminal ? Store.FindSeat(SeatId) : null;
        var Event = Append(SeatId, TurnId ?? "", "", WorkbenchEventTypes.ReceiptUpdated, (seq, Timestamp) =>
        {
            var Saved = Store.SaveReceipt(new(RequestId, SeatId, TurnId, State, ErrorMessage, seq, Timestamp));
            if (Store is WorkbenchSessionStore Database && Seat?.ExternalSessionId is { Length: > 0 } ExternalId)
            {
                if (State == eWorkbenchCommandState.DeliveryUnknown)
                    Database.SaveDeliveryUnknownLock(new(Seat.Provider, Seat.InstanceId, ExternalId, RequestId, SeatId, ErrorMessage, Timestamp));
                else if (terminal)
                    lockChanged = Database.DeleteDeliveryUnknownLock(Seat.Provider, Seat.InstanceId, ExternalId, RequestId, SeatId);
            }
            return WorkbenchWireJson.ToElement(Saved);
        });
        EventList.Add(Event);
        if (lockChanged && Seat is not null) AppendDeliveryLockSnapshots(Seat, EventList);
        return Event.Payload.Deserialize<WorkbenchCommandReceipt>(WorkbenchWireJson.Options)!;
    }

    private void AppendDeliveryLockSnapshots(WorkbenchSeatSession Seat, List<WorkbenchEventEnvelope> EventList)
    {
        IEnumerable<WorkbenchSeatSession> RelatedList = Seat.ExternalSessionId is { Length: > 0 }
            ? Store.ListSeats().Where(Item => SameNativeBinding(Item, Seat)) : [Seat];
        foreach (var Related in RelatedList)
        {
            if (EventList.Any(Event => Event.SeatId == Related.Id && IsDeliveryLockSnapshot(Event))) continue;
            EventList.Add(Append(Related.Id, "", "", WorkbenchEventTypes.Snapshot,
                (_, _) => WorkbenchWireJson.ToElement(new { deliveryUnknownChanged = true })));
        }
    }

    private WorkbenchSeatSession RecordSeat(WorkbenchSeatSession Seat, List<WorkbenchEventEnvelope> EventList)
    {
        var Event = Append(Seat.Id, "", "", WorkbenchEventTypes.SeatUpdated, (seq, Timestamp) =>
            WorkbenchWireJson.ToElement(WithActiveTurn(Store.SaveSeat(Seat with
                { LastSeq = Store.CurrentWatermark(Seat.Id), UpdatedAt = Timestamp, ActiveTurnId = null })) with { LastSeq = seq }));
        EventList.Add(Event);
        return Event.Payload.Deserialize<WorkbenchSeatSession>(WorkbenchWireJson.Options)!;
    }

    private void RecordItem(WorkbenchTranscriptItem Item, string EventType, List<WorkbenchEventEnvelope> EventList) =>
        EventList.Add(Append(Item.SeatId, Item.TurnId, Item.ItemId, EventType, (seq, Timestamp) =>
            WorkbenchWireJson.ToElement(Store.UpsertItem(Item with { Seq = seq, UpdatedAt = Timestamp }))));

    private WorkbenchTranscriptItem? FindItem(string SeatId, string ItemId) => Store is WorkbenchSessionStore Database
        ? Database.FindItem(SeatId, ItemId) : Store.ListItems(SeatId).Find(Item => Item.ItemId == ItemId);

    private WorkbenchEventEnvelope Append(string SeatId, string TurnId, string ItemId, string EventType, Func<long, DateTimeOffset, JsonElement> Payload)
        => Store is WorkbenchSessionStore Database ? Database.AppendEvent(SeatId, TurnId, ItemId, EventType, Payload)
            : Store.AppendEvent(SeatId, TurnId, ItemId, EventType, Payload(checked(Store.CurrentWatermark(SeatId) + 1), DateTimeOffset.UtcNow));

    private T Atomic<T>(Func<T> Action) => Store is WorkbenchSessionStore Database ? Database.InTransaction(Action) : Action();

    private static void RequireItemId(string ItemId)
    {
        if (string.IsNullOrEmpty(ItemId)) throw new InvalidDataException("供应商事件缺少 itemId");
    }

    #endregion

    #region WebSocket multiplexing

    private async Task ServePeerAsync(WebSocket Socket, CancellationToken Cancellation)
    {
        using var Peer = new Peer(Socket, Cancellation);
        lock (SeatGate) PeerHashList.Add(Peer);
        var SendTask = SendPeerAsync(Peer);
        bool clientClosed = false;
        byte[] BufferList = new byte[8192];
        try
        {
            while (!Peer.Token.IsCancellationRequested)
            {
                using var Message = new MemoryStream();
                ValueWebSocketReceiveResult Part;
                do
                {
                    Part = await Socket.ReceiveAsync(BufferList.AsMemory(), Peer.Token).ConfigureAwait(false);
                    if (Part.MessageType == WebSocketMessageType.Close) { clientClosed = true; break; }
                    if (Message.Length + Part.Count > MaxRequestBytes)
                    {
                        await SendTaskAfterStopAsync(Peer, SendTask).ConfigureAwait(false);
                        if (Socket.State == WebSocketState.Open)
                            await Socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "message too big", Cancellation).ConfigureAwait(false);
                        return;
                    }
                    Message.Write(BufferList, 0, Part.Count);
                } while (!Part.EndOfMessage);
                if (clientClosed) break;

                try
                {
                    if (Part.MessageType != WebSocketMessageType.Text) throw BadRequest("WebSocket 消息必须是 JSON 文本");
                    var Body = JsonSerializer.Deserialize<JsonElement>(Message.GetBuffer().AsSpan(0, (int)Message.Length), WorkbenchWireJson.Options);
                    HandlePeerMessage(Peer, Body);
                }
                catch (Exception Error)
                {
                    var Failure = MapError(Error);
                    Peer.Enqueue(Encode(new { type = "error", code = Failure.Code, message = Failure.Message }));
                }
            }
        }
        catch (OperationCanceledException) when (Peer.Token.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) when (Peer.Token.IsCancellationRequested) { }
        finally
        {
            lock (SeatGate) PeerHashList.Remove(Peer);
            lock (TerminalGate) TerminalPeerHashList.Remove(Peer);
            await SendTaskAfterStopAsync(Peer, SendTask).ConfigureAwait(false);
            if (clientClosed && Socket.State == WebSocketState.CloseReceived)
            {
                using var CloseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CloseTimeout.Token).ConfigureAwait(false); }
                catch (Exception Error) when (Error is WebSocketException or OperationCanceledException) { }
            }
        }
    }

    private static async Task SendPeerAsync(Peer Peer)
    {
        try
        {
            await foreach (var Outbound in Peer.Outbound.Reader.ReadAllAsync(Peer.Token).ConfigureAwait(false))
            {
                if (Outbound.Payload is { } Payload)
                {
                    await Peer.Socket.SendAsync(Payload.AsMemory(), WebSocketMessageType.Text, true, Peer.Token).ConfigureAwait(false);
                    Peer.OnSent(Payload.Length);
                }
                else if (Outbound.ReplayList is { } ReplayList)
                {
                    foreach (var Event in ReplayList)
                    {
                        byte[] PayloadList = Encode(new { type = "seat.event", @event = Event });
                        await Peer.Socket.SendAsync(PayloadList.AsMemory(), WebSocketMessageType.Text, true, Peer.Token).ConfigureAwait(false);
                    }
                    Peer.OnReplaySent(ReplayList.Count);
                }
            }
        }
        catch (OperationCanceledException) when (Peer.Token.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) when (Peer.Token.IsCancellationRequested) { }
        finally { Peer.Stop(); }
    }

    private static async Task SendTaskAfterStopAsync(Peer Peer, Task SendTask)
    {
        Peer.Stop();
        await SendTask.ConfigureAwait(false);
    }

    private void HandlePeerMessage(Peer Peer, JsonElement Body)
    {
        switch (RequiredText(Body, "type"))
        {
            case "subscribe":
                Subscribe(Peer, RequiredText(Body, "seatId"), LongInteger(Body, "afterSeq"));
                break;
            case "unsubscribe":
                lock (SeatGate) Peer.SeatHashList.Remove(RequiredText(Body, "seatId"));
                break;
            case "terminal.attach":
                AttachTerminal(Peer, RequiredText(Body, "terminalId"));
                break;
            case "terminal.detach":
                lock (TerminalGate) Peer.TerminalHashList.Remove(RequiredText(Body, "terminalId"));
                break;
            case "terminal.input":
                Terminals.WriteInput(RequireAttachedTerminal(Peer, Body), OptionalText(Body, "data") ?? throw BadRequest("data 必须是字符串"));
                break;
            case "terminal.resize":
                Terminals.Resize(RequireAttachedTerminal(Peer, Body), Integer(Body, "columns"), Integer(Body, "rows"));
                break;
            case "ping":
                Peer.Enqueue(Encode(new { type = "pong", ts = LongInteger(Body, "ts") }));
                break;
            default: throw BadRequest("未知的 WebSocket 消息类型");
        }
    }

    private void Subscribe(Peer Peer, string SeatId, long AfterSeq)
    {
        if (AfterSeq < 0) throw BadRequest("afterSeq 不能为负数");
        lock (SeatGate)
        {
            RequireSeat(SeatId);
            long watermark = Store.CurrentWatermark(SeatId);
            var EventList = AfterSeq > 0 && AfterSeq <= watermark ? Store.ListEventsAfter(SeatId, AfterSeq, MaxReplayEvents + 1) : null;
            if (EventList is not null && !EventList.Any(IsDeliveryLockSnapshot) &&
                EventList.Count <= MaxReplayEvents && EventList.Count == watermark - AfterSeq &&
                EventList.Select((Event, Index) => Event.Seq == AfterSeq + Index + 1).All(Contiguous => Contiguous))
            {
                if (!Peer.EnqueueReplay(EventList)) return;
            }
            else
            {
                if (!Peer.Enqueue(EncodeSeatSnapshot(SeatId))) return;
            }
            Peer.SeatHashList.Add(SeatId);
        }
    }

    private void PublishEvents(List<WorkbenchEventEnvelope> EventList)
    {
        if (PeerHashList.Count == 0) return;
        HashSet<string>? SnapshotSeatHashList = null;
        foreach (var Event in EventList)
        {
            if (SnapshotSeatHashList?.Contains(Event.SeatId) == true) continue;
            var Peers = PeerHashList.Where(Peer => Peer.SeatHashList.Contains(Event.SeatId));
            if (IsDeliveryLockSnapshot(Event))
            {
                (SnapshotSeatHashList ??= new(StringComparer.Ordinal)).Add(Event.SeatId);
                var SubscriberList = Peers.ToList();
                if (SubscriberList.Count != 0) PublishToPeers(SubscriberList, EncodeSeatSnapshot(Event.SeatId));
            }
            else PublishToPeers(Peers, Encode(new { type = "seat.event", @event = Event }));
        }
    }

    private static bool IsDeliveryLockSnapshot(WorkbenchEventEnvelope Event) => Event.EventType == WorkbenchEventTypes.Snapshot &&
        Event.Payload.ValueKind == JsonValueKind.Object && Event.Payload.TryGetProperty("deliveryUnknownChanged", out _);

    private byte[] EncodeSeatSnapshot(string SeatId)
    {
        var Snapshot = ReadHistory(SeatId);
        return Encode(new
        {
            type = "seat.snapshot", seat = Snapshot.Seat, items = Snapshot.Items, receipts = Snapshot.Receipts,
            watermarkSeq = Snapshot.WatermarkSeq, deliveryUnknownPending = Snapshot.DeliveryUnknownPending, plan = Snapshot.Plan,
            contextUsage = Snapshot.ContextUsage
        });
    }

    private static void PublishToPeers(IEnumerable<Peer> Peers, byte[] PayloadList)
    {
        foreach (var Peer in Peers) Peer.Enqueue(PayloadList);
    }

    #endregion

    #region Terminal routing

    private void AttachTerminal(Peer Peer, string TerminalId)
    {
        var Info = Terminals.List().FirstOrDefault(Terminal => Terminal.TerminalId == TerminalId) ?? throw NotFound("终端不存在");
        lock (TerminalGate)
        {
            if (!Peer.TerminalHashList.Add(TerminalId)) return;
            TerminalPeerHashList.Add(Peer);
            if (TerminalReplayDict.TryGetValue(TerminalId, out var Replay))
            {
                if (Replay.ChunkList.Count != 0)
                    Peer.Enqueue(Encode(new { type = "terminal.output", terminalId = TerminalId, data = string.Concat(Replay.ChunkList) }));
            }
            if ((Replay?.ExitCode ?? Info.ExitCode) is int exitCode)
                Peer.Enqueue(Encode(new { type = "terminal.exit", terminalId = TerminalId, exitCode }));
        }
    }

    private string RequireAttachedTerminal(Peer Peer, JsonElement Body)
    {
        string TerminalId = RequiredText(Body, "terminalId");
        lock (TerminalGate)
            return Peer.TerminalHashList.Contains(TerminalId) ? TerminalId : throw Conflict("请先挂载终端");
    }

    private void CloseTerminal(string TerminalId)
    {
        Terminals.Close(TerminalId);
        lock (TerminalGate)
        {
            TerminalReplayDict.Remove(TerminalId);
            foreach (var Peer in TerminalPeerHashList) Peer.TerminalHashList.Remove(TerminalId);
        }
    }

    private void OnTerminalOutput(string TerminalId, string Data)
    {
        lock (TerminalGate)
        {
            GetTerminalReplay(TerminalId).Add(Data);
            PublishToPeers(TerminalPeerHashList.Where(Peer => Peer.TerminalHashList.Contains(TerminalId)),
                Encode(new { type = "terminal.output", terminalId = TerminalId, data = Data }));
        }
    }

    private void OnTerminalExit(string TerminalId, int ExitCode)
    {
        lock (TerminalGate)
        {
            GetTerminalReplay(TerminalId).ExitCode = ExitCode;
            PublishToPeers(TerminalPeerHashList.Where(Peer => Peer.TerminalHashList.Contains(TerminalId)),
                Encode(new { type = "terminal.exit", terminalId = TerminalId, exitCode = ExitCode }));
        }
    }

    private TerminalReplay GetTerminalReplay(string TerminalId)
    {
        if (TerminalReplayDict.TryGetValue(TerminalId, out var Replay)) return Replay;
        Replay = new();
        TerminalReplayDict.Add(TerminalId, Replay);
        return Replay;
    }

    #endregion

    #region Static frontend

    private async Task ServeStaticAsync(HttpListenerContext Context, string PathValue, CancellationToken Cancellation)
    {
        if (Context.Request.HttpMethod is not ("GET" or "HEAD")) throw new ApiError(405, "method_not_allowed", "静态资源仅接受 GET 和 HEAD");
        string AssetPath = Uri.UnescapeDataString(PathValue);
        if (!AssetPath.StartsWith('/') || AssetPath.Contains('\\') || AssetPath.Contains('\0') || AssetPath.Contains(':') ||
            AssetPath.Split('/').Any(Part => Part is "." or "..")) throw BadRequest("资源路径无效");
        if (AssetPath == "/") AssetPath = "/index.html";
        var Asset = await ResolveAssetAsync(AssetPath, Cancellation).ConfigureAwait(false);
        if (Asset is null && !Path.HasExtension(AssetPath)) Asset = await ResolveAssetAsync("/index.html", Cancellation).ConfigureAwait(false);
        if (Asset is not { } Resolved) throw NotFound("前端资源不存在");
        Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        Context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (Resolved.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) Context.Response.Headers["Cache-Control"] = "no-store";
        Context.Response.ContentType = Resolved.ContentType;
        Context.Response.ContentLength64 = Resolved.Content.Length;
        if (Context.Request.HttpMethod != "HEAD") await Context.Response.OutputStream.WriteAsync(Resolved.Content.AsMemory(), Cancellation).ConfigureAwait(false);
    }

    private async Task<(byte[] Content, string ContentType)?> ResolveAssetAsync(string AssetPath, CancellationToken Cancellation)
    {
        if (StaticAssetResolver?.Invoke(AssetPath) is { } Asset) return Asset;
        if (StaticWebRoot is null) return null;
        string FullPath = StaticWebRoot;
        foreach (string Part in AssetPath[1..].Split('/'))
        {
            if (Part.Length == 0 || Part.EndsWith(' ') || Part.EndsWith('.')) return null;
            FullPath = Path.Combine(FullPath, Part);
            try
            {
                if ((File.GetAttributes(FullPath) & FileAttributes.ReparsePoint) != 0) return null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        if (!File.Exists(FullPath)) return null;
        string ContentType = Path.GetExtension(FullPath).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
            ".json" or ".map" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".wasm" => "application/wasm",
            _ => "application/octet-stream"
        };
        return (await File.ReadAllBytesAsync(FullPath, Cancellation).ConfigureAwait(false), ContentType);
    }

    #endregion

    #region JSON and shared request validation

    private static async Task<JsonElement> ReadBodyAsync(HttpListenerRequest Request, CancellationToken Cancellation,
        bool Optional = false, int MaxBytes = MaxRequestBytes, ApiError? SizeError = null)
    {
        if (Request.ContentLength64 > MaxBytes) throw TooLarge();
        using var Body = new MemoryStream();
        byte[] BufferList = new byte[8192];
        int count;
        while ((count = await Request.InputStream.ReadAsync(BufferList.AsMemory(), Cancellation).ConfigureAwait(false)) != 0)
        {
            if (Body.Length + count > MaxBytes) throw TooLarge();
            Body.Write(BufferList, 0, count);
        }
        if (Optional && Body.Length == 0) return default;
        var Result = JsonSerializer.Deserialize<JsonElement>(Body.GetBuffer().AsSpan(0, (int)Body.Length), WorkbenchWireJson.Options);
        if (Result.ValueKind != JsonValueKind.Object) throw BadRequest("请求体必须是 JSON 对象");
        return Result;

        ApiError TooLarge() => SizeError ?? (MaxBytes == MaxRequestBytes
            ? new(413, "payload_too_large", "请求体超过 1 MiB")
            : new(400, "attachment_too_large", "图片上传请求超过 16 MiB"));
    }

    private static async Task WriteJsonAsync(HttpListenerResponse Response, int Status, object Result, CancellationToken Cancellation)
    {
        byte[] PayloadList = Encode(Result);
        Response.StatusCode = Status;
        Response.ContentType = "application/json; charset=utf-8";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.ContentLength64 = PayloadList.Length;
        await Response.OutputStream.WriteAsync(PayloadList.AsMemory(), Cancellation).ConfigureAwait(false);
    }

    private static byte[] Encode(object Message) => JsonSerializer.SerializeToUtf8Bytes(Message, WorkbenchWireJson.Options);

    private IWorkbenchProvider RequireProvider(eWorkbenchProviderKind Provider) => ProviderDict.GetValueOrDefault(Provider) ?? throw NotFound("供应商未注册");
    private WorkbenchWorkspace RequireWorkspace(string WorkspaceId) => Store.FindWorkspace(WorkspaceId) ?? throw NotFound("工作区不存在");
    private WorkbenchThreadGroup RequireGroup(string GroupId) => Store.FindGroup(GroupId) ?? throw NotFound("会话组不存在");
    private WorkbenchSeatSession RequireSeat(string SeatId) => Store.FindSeat(SeatId) ?? throw NotFound("席位不存在");
    private static string NewId() => Guid.NewGuid().ToString("N");

    private static JsonElement Field(JsonElement Body, string Name) => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty(Name, out var Value) ? Value : default;

    private static string? OptionalText(JsonElement Body, string Name) => Field(Body, Name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } Value => Value.GetString(),
        _ => throw BadRequest(Name + " 必须是字符串")
    };

    private static string RequiredText(JsonElement Body, string Name) => Required(OptionalText(Body, Name), Name);
    private static string Required(string? Value, string Name) => !string.IsNullOrWhiteSpace(Value) ? Value : throw BadRequest(Name + " 不能为空");

    private static int Integer(JsonElement Body, string Name, int? Default = null)
    {
        var Value = Field(Body, Name);
        if (Value.ValueKind == JsonValueKind.Undefined && Default is int fallback) return fallback;
        return Value.ValueKind == JsonValueKind.Number && Value.TryGetInt32(out int result) ? result : throw BadRequest(Name + " 必须是整数");
    }

    private static long LongInteger(JsonElement Body, string Name)
    {
        var Value = Field(Body, Name);
        return Value.ValueKind == JsonValueKind.Number && Value.TryGetInt64(out long result) ? result : throw BadRequest(Name + " 必须是整数");
    }

    private static bool Flag(JsonElement Body, string Name, bool Default) => Field(Body, Name).ValueKind switch
    {
        JsonValueKind.Undefined => Default,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw BadRequest(Name + " 必须是布尔值")
    };

    private static T EnumValue<T>(string Value, string Name) where T : struct, Enum =>
        Enum.TryParse<T>(Value, true, out var Result) && Enum.GetName(Result) is { } EnumName && EnumName.Equals(Value, StringComparison.OrdinalIgnoreCase)
            ? Result : throw BadRequest(Name + " 值无效");

    private static ApiError BadRequest(string Message) => new(400, "bad_request", Message);
    private static ApiError Unauthorized() => new(401, "unauthorized", "工作台令牌无效");
    private static ApiError NotFound(string Message) => new(404, "not_found", Message);
    private static ApiError Conflict(string Message) => new(409, "conflict", Message);

    private static ApiError MapError(Exception Error)
    {
        switch (Error)
        {
            case ApiError Failure: return Failure;
            case JsonException: return BadRequest("JSON 格式无效");
            case ArgumentException: return BadRequest(Error.Message);
            case KeyNotFoundException: return NotFound("资源不存在");
            case InvalidOperationException: return Conflict(Error.Message);
            default:
                Trace.TraceError("Workbench Gateway: {0}", Error);
                return new(500, "internal_error", "工作台请求失败");
        }
    }

    private static void WaitForShutdown(Task TaskToWait)
    {
        try { TaskToWait.GetAwaiter().GetResult(); }
        catch (Exception Error) { Trace.TraceError("Workbench shutdown: {0}", Error); }
    }

    #endregion

    #region Gateway state

    private sealed record MessageResponse(WorkbenchCommandReceipt Receipt, WorkbenchSeatSession Seat);

    private sealed class ApiError(int Status, string Code, string Message) : Exception(Message)
    {
        public int Status { get; } = Status;
        public string Code { get; } = Code;
    }

    private sealed class ActiveTurn(WorkbenchSendRequest Request, CancellationToken Cancellation) : IDisposable
    {
        private readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        private Task? CancelTask;

        public WorkbenchSendRequest Request { get; } = Request;
        public string UserItemId { get; } = "user:" + Request.ClientRequestId;
        public string RequestTurnId { get; } = "req:" + Request.ClientRequestId;
        public string HolderKey { get; } = "workbench:" + Request.SeatId + ":" + Guid.NewGuid().ToString("N");
        public string QuestionToken { get; } = NewId();
        public CancellationToken Token => Lifetime.Token;
        public string? LeasedExternalId { get; set; }
        public string? TurnId { get; set; }
        public string? NativeTurnId { get; set; }
        public bool DispatchStarted { get; set; }
        public bool Finishing { get; set; }
        public TaskCompletionSource? Steering { get; set; }
        public bool UserCancellationRequested { get; set; }
        public string? TerminalEventType { get; set; }
        public eWorkbenchCommandState? TerminalState { get; set; }
        public string TerminalErrorMessage { get; set; } = "";
        public Task Completion { get; set; } = Task.CompletedTask;

        public void RequestCancellation() => CancelTask ??= Lifetime.CancelAsync();

        public void Dispose()
        {
            if (CancelTask is not null) WaitForShutdown(CancelTask);
            Lifetime.Dispose();
        }
    }

    private sealed record OutboundFrame(byte[]? Payload, List<WorkbenchEventEnvelope>? ReplayList);

    private sealed class Peer(WebSocket Socket, CancellationToken Cancellation) : IDisposable
    {
        private const int MaxPendingBytes = 8 * 1024 * 1024;
        private readonly object StopGate = new();
        private readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        private Task? StopTask;
        private long pendingBytes;
        private int pendingReplayEvents;

        public WebSocket Socket { get; } = Socket;
        public CancellationToken Token => Lifetime.Token;
        public HashSet<string> SeatHashList { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TerminalHashList { get; } = new(StringComparer.Ordinal);
        public Channel<OutboundFrame> Outbound { get; } = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(128) { SingleReader = true });

        public bool Enqueue(byte[] PayloadList)
        {
            long total = Interlocked.Add(ref pendingBytes, PayloadList.Length);
            if ((total <= MaxPendingBytes || total == PayloadList.Length) && Outbound.Writer.TryWrite(new(PayloadList, null))) return true;
            OnSent(PayloadList.Length);
            Stop();
            return false;
        }

        public void OnSent(int Bytes) => Interlocked.Add(ref pendingBytes, -Bytes);

        public bool EnqueueReplay(List<WorkbenchEventEnvelope> EventList)
        {
            if (EventList.Count == 0) return true;
            int count = Interlocked.Add(ref pendingReplayEvents, EventList.Count);
            if (count <= MaxReplayEvents * 2 && Outbound.Writer.TryWrite(new(null, EventList))) return true;
            OnReplaySent(EventList.Count);
            Stop();
            return false;
        }

        public void OnReplaySent(int Count) => Interlocked.Add(ref pendingReplayEvents, -Count);

        public void Stop()
        {
            lock (StopGate)
            {
                if (StopTask is not null) return;
                Outbound.Writer.TryComplete();
                StopTask = Lifetime.CancelAsync();
            }
        }

        public void Dispose()
        {
            Stop();
            WaitForShutdown(StopTask!);
            Lifetime.Dispose();
            Socket.Dispose();
        }
    }

    private sealed class TerminalReplay
    {
        private int characters;
        public Queue<string> ChunkList { get; } = new();
        public int? ExitCode { get; set; }

        public void Add(string Chunk)
        {
            if (Chunk.Length == 0) return;
            if (Chunk.Length > TerminalReplayCharacters) Chunk = Chunk[^TerminalReplayCharacters..];
            ChunkList.Enqueue(Chunk);
            characters += Chunk.Length;
            while (characters > TerminalReplayCharacters) characters -= ChunkList.Dequeue().Length;
        }
    }

    #endregion
}
