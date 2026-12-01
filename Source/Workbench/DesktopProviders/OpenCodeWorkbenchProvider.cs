using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed class OpenCodeWorkbenchProvider : IWorkbenchProvider
{
    public const string Instance = "opencode";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static readonly WorkbenchProviderCapabilities Capabilities = new(
        eWorkbenchStreamMode.Snapshot, false, false, false, false, false, true, "共享服务上的原生会话", false);
    private static readonly SemaphoreSlim PairGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.Ordinal);
    private readonly OpenCodeConnectionOptions ConnectionOptions;

    public OpenCodeWorkbenchProvider(OpenCodeConnectionOptions? Options = null)
    {
        ConnectionOptions = Options ?? OpenCodeConnectionOptions.Default;
    }

    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Opencode;
    public void Dispose() { }

    internal static void CaptureManagerToken() => OpenCodeConnectionResolver.CaptureManagerToken();

    internal async Task<string> ServerIdentityAsync(CancellationToken Cancellation) =>
        (await ResolveConnectionAsync(Cancellation).ConfigureAwait(false)).Server.AbsoluteUri;

    private Task<OpenCodeConnectionSnapshot> ResolveConnectionAsync(CancellationToken Cancellation, bool IncludeCli = false) =>
        OpenCodeConnectionResolver.ResolveAsync(ConnectionOptions, Cancellation, IncludeCli);

    public async Task<WorkbenchOpenCodeConnectionStatus> ReadConnectionStatusAsync(CancellationToken Cancellation)
    {
        OpenCodeConnectionSnapshot connection;
        try
        {
            connection = await ResolveConnectionAsync(Cancellation, IncludeCli: true).ConfigureAwait(false);
        }
        catch (Exception error) when (!Cancellation.IsCancellationRequested)
        {
            return new("", "invalid", "unknown", eWorkbenchAvailability.Unavailable, error.Message, "", false, "none", false,
                error.Message, PairGate.CurrentCount == 0, null, false, null);
        }

        var probe = await ProbeConnectionAsync(connection, Cancellation).ConfigureAwait(false);
        var capability = AutoPairCapability(connection);
        string detail = probe.Detail;
        if (connection.CredentialError is { Length: > 0 } credentialError)
            detail += " · 已保存凭据不可用：" + credentialError;
        bool cliManagesServer = connection.CliServer is not null && OpenCodeConnectionResolver.SameServer(connection.CliServer, connection.Server);
        return new(connection.Server.AbsoluteUri, connection.ServerSource, StateFor(connection, probe.Availability), probe.Availability,
            detail, probe.Version, connection.HasCredential, connection.CredentialSource, capability.Can, capability.Detail,
            PairGate.CurrentCount == 0, connection.CliPath, cliManagesServer, connection.PairedAt);
    }

    private static string StateFor(OpenCodeConnectionSnapshot Connection, eWorkbenchAvailability Availability) => Availability switch
    {
        eWorkbenchAvailability.Ready => "ready",
        eWorkbenchAvailability.Offline => "offline",
        eWorkbenchAvailability.Unavailable => "incompatible",
        eWorkbenchAvailability.NeedsLogin => Connection.HasCredential ? "expired" : "notPaired",
        _ => "unknown"
    };

    public async Task<WorkbenchOpenCodeConnectionStatus> ConnectAsync(string? Server, string? PairingLink, CancellationToken Cancellation)
    {
        if (!PairGate.Wait(0)) throw new OpenCodeException(409, "pairing_in_progress", "OpenCode 配对正在进行，请等待当前操作完成");
        try
        {
            OpenCodeConnectionSnapshot connection;
            try
            {
                connection = await ResolveConnectionAsync(Cancellation, IncludeCli: true).ConfigureAwait(false);
            }
            catch (InvalidOperationException error)
            {
                throw new OpenCodeException(400, "invalid_server", error.Message);
            }

            Uri target = connection.Server;
            if (!string.IsNullOrWhiteSpace(Server))
            {
                try { target = OpenCodeConnectionResolver.NormalizeServer(Server, "server"); }
                catch (InvalidOperationException error) { throw new OpenCodeException(400, "invalid_server", error.Message); }
                if (connection.HasExplicitServer && !OpenCodeConnectionResolver.SameServer(target, connection.Server))
                    throw new OpenCodeException(400, "invalid_server", "server 与 MIEDECK_OPENCODE_URL 指定的服务不一致");
            }

            bool environmentCredentialApplies = connection.CredentialSource == "environment" &&
                OpenCodeConnectionResolver.SameServer(target, connection.Server);
            if (environmentCredentialApplies)
                throw new OpenCodeException(409, "env_override", "当前连接由 MIEDECK_OPENCODE_TOKEN 提供；移除该变量后可在界面连接");
            if (!OpenCodeConnectionResolver.SameServer(target, connection.Server))
                connection = connection with { Server = target, ServerSource = "manual", Token = null, CredentialSource = "none" };

            string code;
            if (string.IsNullOrWhiteSpace(PairingLink))
            {
                var capability = AutoPairCapability(connection);
                if (!capability.Can) throw new OpenCodeException(409, capability.Code, capability.Detail);
                await EnsurePairingServiceReachableAsync(connection, Cancellation).ConfigureAwait(false);
                try
                {
                    code = await connection.Cli!.CreatePairingCodeAsync(Cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (!Cancellation.IsCancellationRequested &&
                    error is InvalidOperationException or InvalidDataException or JsonException or IOException)
                {
                    throw new OpenCodeException(502, "pairing_failed", "OpenCode CLI 创建配对码失败，请确认 OpenCode Desktop 已登录并重试");
                }
            }
            else
            {
                code = PairingCodeFromLink(PairingLink, connection.Server);
            }

            string token = await RedeemPairingCodeAsync(connection.Server, code, Cancellation).ConfigureAwait(false);
            await VerifyPairedTokenAsync(connection, token, Cancellation).ConfigureAwait(false);
            OpenCodeCredentialStore.Save(ConnectionOptions.CredentialPath, connection.Server, token);
        }
        finally { PairGate.Release(); }
        return await ReadConnectionStatusAsync(Cancellation).ConfigureAwait(false);
    }

    private static async Task EnsurePairingServiceReachableAsync(OpenCodeConnectionSnapshot Connection, CancellationToken Cancellation)
    {
        try
        {
            var anonymous = Connection with { Token = null, CredentialSource = "none" };
            await CallAsync(anonymous, HttpMethod.Get, "api/info", null, Cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
        }
        catch (HttpRequestException error) when (!Cancellation.IsCancellationRequested &&
            error.StatusCode is null or >= HttpStatusCode.InternalServerError)
        {
            throw new OpenCodeException(502, "service_offline", "未发现可连接的本机 OpenCode 服务，请先打开 OpenCode Desktop 后重试");
        }
        catch (Exception error) when (!Cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
        {
            throw new OpenCodeException(409, "incompatible", "目标服务未提供可识别的 OpenCode V2 API");
        }
    }

    private static async Task VerifyPairedTokenAsync(OpenCodeConnectionSnapshot Connection, string Token, CancellationToken Cancellation)
    {
        try
        {
            var candidate = Connection with { Token = Token, CredentialSource = "pairing" };
            var info = await CallAsync(candidate, HttpMethod.Get, "api/info", null, Cancellation).ConfigureAwait(false);
            RequireV2(info);
        }
        catch (HttpRequestException error) when (!Cancellation.IsCancellationRequested &&
            error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new OpenCodeException(502, "pairing_rejected", "OpenCode 服务拒绝了新令牌，请重试或检查服务密码");
        }
        catch (NotSupportedException error)
        {
            throw new OpenCodeException(409, "incompatible", error.Message);
        }
        catch (Exception error) when (!Cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
        {
            throw new OpenCodeException(502, "service_offline", "无法连接 OpenCode 服务验证新令牌，请确认服务仍在运行");
        }
    }

    private static (bool Can, string Detail, string Code) AutoPairCapability(OpenCodeConnectionSnapshot Connection)
    {
        if (Connection.Cli is null)
            return (false, Connection.CliDetail ?? "未找到 OpenCode CLI，无法自动配对", "cli_missing");
        if (Connection.CliServer is null)
            return (false, Connection.CliDetail ?? "无法读取 OpenCode CLI 管理的服务地址", "cli_missing");
        if (!OpenCodeConnectionResolver.SameServer(Connection.CliServer, Connection.Server))
        {
            return (false, "OpenCode CLI 管理的服务地址 " + Connection.CliServer.AbsoluteUri + " 与当前服务 " + Connection.Server.AbsoluteUri +
                " 不一致，请使用 OpenCode 官方生成的一次性配对链接", "cli_address_mismatch");
        }
        return (true, "将使用已安装的 OpenCode CLI 创建一次性配对", "");
    }

    private static string PairingCodeFromLink(string PairingLink, Uri Server)
    {
        string input = PairingLink.Trim();
        if (!Uri.TryCreate(input, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https") ||
            link.UserInfo.Length != 0 || link.Query.Length != 0 || link.Fragment.Length != 0)
            throw new OpenCodeException(400, "invalid_pairing_link", "配对链接必须是 OpenCode 官方生成的完整本机链接");
        if (!OpenCodeConnectionResolver.SameServer(link, Server))
            throw new OpenCodeException(409, "pairing_link_mismatch", "配对链接地址与当前 OpenCode 服务不一致");
        string[] parts = link.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not ["auth", "connect", var encoded] || encoded.Length == 0)
            throw new OpenCodeException(400, "invalid_pairing_link", "配对链接路径必须是 /auth/connect/{code}");
        string code = Uri.UnescapeDataString(encoded);
        if (code.Length > 512 || code.Any(char.IsControl) || code.Any(char.IsWhiteSpace) || code.Contains('/') || code.Contains('\\'))
            throw new OpenCodeException(400, "invalid_pairing_link", "配对链接中的配对码格式无效");
        return code;
    }

    private static async Task<string> RedeemPairingCodeAsync(Uri Server, string Code, CancellationToken Cancellation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Server, "auth/connect/" + Uri.EscapeDataString(Code)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await Http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new OpenCodeException(409, "pairing_code_invalid", "OpenCode 配对兑换发生重定向，已拒绝");
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                    throw new OpenCodeException(409, "pairing_code_invalid", "OpenCode 配对链接无效、已使用或已过期");
                throw new OpenCodeException(502, "service_offline", "OpenCode 配对兑换失败，HTTP " + (int)response.StatusCode);
            }
            var row = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: deadline.Token).ConfigureAwait(false);
            string token = row.DesktopText("token");
            if (token.Length == 0) throw new InvalidDataException("OpenCode 未返回会话令牌");
            return token;
        }
        catch (OpenCodeException) { throw; }
        catch (Exception error) when (!Cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
        {
            throw new OpenCodeException(502, error is HttpRequestException { StatusCode: null } or IOException or OperationCanceledException
                ? "service_offline" : "pairing_failed", "OpenCode 配对兑换失败：" + error.Message);
        }
    }

    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        var status = eWorkbenchAvailability.Ready;
        string detail;
        try
        {
            var connection = await ResolveConnectionAsync(Cancellation).ConfigureAwait(false);
            var probe = await ProbeConnectionAsync(connection, Cancellation).ConfigureAwait(false);
            status = probe.Availability;
            detail = probe.Detail;
            ReadDefaultModel();
        }
        catch (Exception error) when (!Cancellation.IsCancellationRequested)
        {
            status = error is InvalidOperationException or NotSupportedException ? eWorkbenchAvailability.Unavailable : eWorkbenchAvailability.Offline;
            detail = error.Message;
        }
        return [new(Instance, Kind, Instance, "OpenCode Desktop", "OC", "#66728a", status, detail, "", [], [], Capabilities)];
    }

    private static async Task<(eWorkbenchAvailability Availability, string Detail, string Version)> ProbeConnectionAsync(
        OpenCodeConnectionSnapshot Connection, CancellationToken Cancellation)
    {
        try
        {
            var info = await CallAsync(Connection, HttpMethod.Get, "api/info", null, Cancellation).ConfigureAwait(false);
            string version = RequireV2(info);
            return (eWorkbenchAvailability.Ready, "OpenCode 共享服务 " + version + " · 审批和取消在桌面处理", version);
        }
        catch (Exception error) when (!Cancellation.IsCancellationRequested)
        {
            if (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                return (eWorkbenchAvailability.NeedsLogin, Connection.HasCredential
                    ? "OpenCode 认证已失效，请重新连接"
                    : "OpenCode 需要连接，请在设置中完成配对", "");
            }
            if (error is NotSupportedException) return (eWorkbenchAvailability.Unavailable, error.Message, "");
            string detail = error is OperationCanceledException or HttpRequestException { StatusCode: null }
                ? "无法连接 OpenCode 服务 " + Connection.Server.AbsoluteUri + "，请启动 OpenCode Desktop 后重试"
                : error.Message;
            return (eWorkbenchAvailability.Offline, detail, "");
        }
    }

    private static string RequireV2(JsonElement Info)
    {
        string version = Info.DesktopText("version");
        if (!version.TrimStart('v').StartsWith("2.", StringComparison.Ordinal))
            throw new NotSupportedException("需要 OpenCode v2 API，当前版本 " + version);
        return version;
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId,
        string? CwdFilter, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        var connection = await ResolveConnectionAsync(Cancellation).ConfigureAwait(false);
        string path = "api/session?archived=false&parentID=null";
        if (!string.IsNullOrWhiteSpace(CwdFilter)) path += "&directory=" + Uri.EscapeDataString(CwdFilter);
        return (await ReadPagesAsync(connection, path, Cancellation).ConfigureAwait(false)).Select(ToSession).ToList();
    }

    public async Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title,
        string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        RequireInstance(InstanceId);
        var connection = await ResolveConnectionAsync(Cancellation).ConfigureAwait(false);
        var model = ReadDefaultModel();
        var row = await CallAsync(connection, HttpMethod.Post, "api/session", new
        {
            title = Title, location = new { directory = RequireDirectory(Cwd) }, model
        }, Cancellation).ConfigureAwait(false);
        return ToSession(row.DesktopField("data"));
    }

    private static object? ReadDefaultModel()
    {
        string? value = Environment.GetEnvironmentVariable("MIEDECK_OPENCODE_MODEL");
        if (string.IsNullOrWhiteSpace(value)) return null;
        string[] parts = value.Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("MIEDECK_OPENCODE_MODEL 格式须为 provider/model");
        return new { providerID = parts[0], id = parts[1] };
    }

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat,
        CancellationToken Cancellation)
    {
        RequireInstance(Seat.InstanceId);
        var connection = await ResolveConnectionAsync(Cancellation).ConfigureAwait(false);
        var rows = await MessagesAsync(connection, SessionId(Seat), Cancellation).ConfigureAwait(false);
        var items = new List<WorkbenchTranscriptItem>();
        string turn = "";
        foreach (var row in rows.AsEnumerable().Reverse())
        {
            if (row.DesktopText("type") == "user")
            {
                turn = row.DesktopText("id");
                items.Add(new(turn, Seat.Id, turn, eWorkbenchItemKind.UserMessage, eWorkbenchItemStatus.Completed,
                    row.DesktopText("text"), null, null, 0, Timestamp(row, "created")));
            }
            else if (row.DesktopText("type") == "assistant")
                items.AddRange(AssistantItems(row, Seat.Id, turn));
        }
        return items;
    }

    public async Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat,
        WorkbenchSendRequest Request, Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        RequireInstance(Seat.InstanceId);
        var connection = await ResolveConnectionAsync(Cancellation).ConfigureAwait(false);
        string session = SessionId(Seat);
        string marker = RequestKey(Seat.Id, Request.ClientRequestId);
        var turn = new DesktopWorkbenchTurn(Request, OnEvent);
        if (!Active.TryAdd(session, 0)) throw new InvalidOperationException("OpenCode 会话已有 MieDeck 轮次");
        bool submitted = false;
        try
        {
            await RequireSessionAsync(connection, session, Request.Cwd, Cancellation).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(30));
            var rows = await MessagesAsync(connection, session, deadline.Token).ConfigureAwait(false);
            submitted = rows.Any(row => IsRequest(row, marker));
            if (!submitted)
            {
                Cancellation.ThrowIfCancellationRequested();
                submitted = true;
                try
                {
                    var ack = await CallAsync(connection, HttpMethod.Post, SessionPath(session) + "/prompt",
                        new { text = Request.ProviderPrompt, delivery = "queue", metadata = new { miedeckRequestId = marker } }, deadline.Token).ConfigureAwait(false);
                    if (ack.DesktopField("data").DesktopText("sessionID") != session)
                        throw new InvalidDataException("OpenCode 回执的会话 ID 不匹配");
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                {
                    submitted = false;
                    throw;
                }
                catch (Exception error) when (!deadline.IsCancellationRequested && IsConnectionFailure(error))
                {
                }
            }

            await turn.StartedAsync();
            var completion = await ObserveAsync(connection, session, marker, async row =>
            {
                foreach (var item in AssistantItems(row, Seat.Id, turn.Id))
                    await turn.PublishAsync(item);
            }, deadline.Token).ConfigureAwait(false);
            return await turn.FinishAsync(completion.State, completion.Error);
        }
        catch (Exception error)
        {
            return await turn.FinishObservationErrorAsync("OpenCode", error, submitted, false, Cancellation);
        }
        finally { Active.TryRemove(session, out _); }
    }

    internal async Task<string> RecoverReplyAsync(string Session, string Cwd, string RequestId, CancellationToken Cancellation)
    {
        var connection = await ResolveConnectionAsync(Cancellation).ConfigureAwait(false);
        await RequireSessionAsync(connection, Session, Cwd, Cancellation).ConfigureAwait(false);
        var result = await ObserveAsync(connection, Session, RequestKey(RequestId, RequestId), _ => Task.CompletedTask, Cancellation).ConfigureAwait(false);
        if (result.State != eWorkbenchCommandState.Completed) throw new InvalidDataException(result.Error);
        return result.Text;
    }

    private static async Task<(eWorkbenchCommandState State, string Text, string Error)> ObserveAsync(
        OpenCodeConnectionSnapshot Connection, string Session, string Marker, Func<JsonElement, Task> Publish, CancellationToken Cancellation)
    {
        while (true)
        {
            try
            {
                var rows = await ReadPagesAsync(Connection, SessionPath(Session) + "/message", Cancellation, row => IsRequest(row, Marker)).ConfigureAwait(false);
                int index = rows.FindIndex(row => IsRequest(row, Marker));
                if (index >= 0)
                {
                    var text = new List<string>();
                    for (int i = index - 1; i >= 0; i--)
                    {
                        var row = rows[i];
                        switch (row.DesktopText("type"))
                        {
                            case "user":
                                throw new InvalidDataException("OpenCode 在原轮次终态前记录了另一条用户消息，无法确认结果归属");
                            case "assistant":
                                await Publish(row).ConfigureAwait(false);
                                text.AddRange(row.DesktopField("content").ArrayItems()
                                    .Where(part => part.DesktopText("type") == "text").Select(part => part.DesktopText("text")));
                                break;
                            case "idle":
                                return row.DesktopText("outcome") switch
                                {
                                    "succeeded" => (eWorkbenchCommandState.Completed, string.Join("\n", text), ""),
                                    "interrupted" => (eWorkbenchCommandState.Cancelled, "", "OpenCode 原轮次已中断"),
                                    "failed" => (eWorkbenchCommandState.Failed, "", "OpenCode 原轮次失败 · " + row.DesktopField("error").DesktopText("type")),
                                    _ => throw new InvalidDataException("OpenCode 返回未知轮次终态")
                                };
                        }
                    }
                }
            }
            catch (Exception error) when (!Cancellation.IsCancellationRequested && IsConnectionFailure(error))
            {
            }
            await Task.Delay(900, Cancellation).ConfigureAwait(false);
        }
    }

    private static bool IsConnectionFailure(Exception Error) => Error is OperationCanceledException ||
        Error is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError };

    private static bool IsRequest(JsonElement Row, string Marker) =>
        Row.DesktopText("type") == "user" && Row.DesktopField("metadata").DesktopText("miedeckRequestId") == Marker;

    private static string RequestKey(string SeatId, string RequestId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(SeatId + "\0" + RequestId)));

    private static IEnumerable<WorkbenchTranscriptItem> AssistantItems(JsonElement Row, string SeatId, string TurnId)
    {
        string id = Row.DesktopText("id");
        int index = 0;
        foreach (var part in Row.DesktopField("content").ArrayItems())
        {
            int partIndex = index++;
            var type = part.DesktopText("type");
            if (type == "text")
            {
                yield return new(id + ":" + partIndex, SeatId, TurnId, eWorkbenchItemKind.AssistantMessage,
                    eWorkbenchItemStatus.Completed, part.DesktopText("text"), null, null, 0, Timestamp(Row, "created"));
                continue;
            }
            if (type != "tool") continue;
            var state = part.DesktopField("state");
            string status = state.DesktopText("status");
            var itemStatus = status switch
            {
                "completed" => eWorkbenchItemStatus.Completed,
                "error" or "failed" => eWorkbenchItemStatus.Failed,
                "interrupted" or "cancelled" => eWorkbenchItemStatus.Cancelled,
                _ => eWorkbenchItemStatus.Running
            };
            string name = part.DesktopText("name");
            if (name.Length == 0) name = "tool";
            var input = state.DesktopField("input");
            string inputJson = input.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? input.GetRawText() : input.DesktopDisplay();
            string output = state.DesktopText("output");
            if (output.Length == 0)
            {
                var content = state.DesktopField("content");
                output = string.Join("\n", content.ArrayItems().Where(value => value.DesktopText("type") == "text").Select(value => value.DesktopText("text")));
            }
            if (output.Length == 0) output = state.DesktopText("error");
            if (output.Length > 2000) output = output[..2000] + "…";
            string title = state.DesktopText("title");
            var detail = new WorkbenchToolDetail(id + ":" + partIndex, name, inputJson, output, itemStatus == eWorkbenchItemStatus.Failed);
            yield return new(id + ":" + partIndex, SeatId, TurnId, eWorkbenchItemKind.ToolCall, itemStatus,
                title.Length == 0 ? name : title, detail, null, 0, Timestamp(Row, "created"));
        }
    }

    private static async Task RequireSessionAsync(OpenCodeConnectionSnapshot Connection, string Id, string Cwd, CancellationToken Cancellation)
    {
        var row = await CallAsync(Connection, HttpMethod.Get, SessionPath(Id), null, Cancellation).ConfigureAwait(false);
        var session = ToSession(row.DesktopField("data"));
        if (session.ExternalSessionId != Id || !ManagerPaths.Same(session.Cwd, RequireDirectory(Cwd)))
            throw new InvalidOperationException("OpenCode 原生会话或工作目录与目标不一致");
    }

    private static WorkbenchExternalSession ToSession(JsonElement Row)
    {
        string id = Row.DesktopText("id");
        string cwd = Row.DesktopField("location").DesktopText("directory");
        if (id.Length == 0 || cwd.Length == 0) throw new InvalidDataException("OpenCode 未返回原生会话 ID 或工作目录");
        return new(id, Row.DesktopText("title"), cwd, false, Timestamp(Row, "updated"));
    }

    private static DateTimeOffset Timestamp(JsonElement Row, string Key) =>
        DesktopWorkbenchJson.ReadTimestamp(Row.DesktopField("time").DesktopField(Key), DateTimeOffset.MinValue);

    private static Task<List<JsonElement>> MessagesAsync(OpenCodeConnectionSnapshot Connection, string Id, CancellationToken Cancellation) =>
        ReadPagesAsync(Connection, SessionPath(Id) + "/message", Cancellation);

    private static async Task<List<JsonElement>> ReadPagesAsync(OpenCodeConnectionSnapshot Connection, string Path, CancellationToken Cancellation,
        Func<JsonElement, bool>? StopAt = null)
    {
        var rows = new List<JsonElement>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string nextPath = Path;
        while (true)
        {
            var page = await CallAsync(Connection, HttpMethod.Get, nextPath, null, Cancellation).ConfigureAwait(false);
            var data = page.DesktopField("data");
            if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("OpenCode 分页响应缺少 data 数组");
            var pageRows = data.EnumerateArray().ToList();
            if (pageRows.Count == 0) return rows;
            rows.AddRange(pageRows);
            if (StopAt is not null && pageRows.Any(StopAt)) return rows;
            string cursor = page.DesktopField("cursor").DesktopText("next");
            if (cursor.Length == 0) return rows;
            if (!cursors.Add(cursor)) throw new InvalidDataException("OpenCode 返回重复分页游标");
            nextPath = Path + (Path.Contains('?') ? "&" : "?") + "cursor=" + Uri.EscapeDataString(cursor);
        }
    }

    private static async Task<JsonElement> CallAsync(OpenCodeConnectionSnapshot Connection, HttpMethod Method, string Path,
        object? Body, CancellationToken Cancellation)
    {
        using var request = new HttpRequestMessage(Method, new Uri(Connection.Server, Path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (Connection.Token is { Length: > 0 } token)
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + token)));
        if (Body is not null) request.Content = JsonContent.Create(Body, options: RequestJson);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await Http.SendAsync(request, deadline.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "OpenCode 认证失败，请重新连接"
                : "OpenCode API HTTP " + (int)response.StatusCode, null, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: deadline.Token).ConfigureAwait(false);
    }

    internal static string RequireDirectory(string Cwd) =>
        Path.IsPathFullyQualified(Cwd) && Directory.Exists(Cwd) ? ManagerPaths.Normalize(Cwd)
            : throw new DirectoryNotFoundException("cwd 必须是存在的绝对目录");

    private static void RequireInstance(string Id)
    {
        if (Id != Instance) throw new InvalidOperationException("无效的 OpenCode 实例");
    }

    private static string SessionId(WorkbenchSeatSession Seat) => Seat.ExternalSessionId ??
        throw new InvalidOperationException("缺少 OpenCode 原生会话 ID");

    private static string SessionPath(string Id) => "api/session/" + Uri.EscapeDataString(Id);

    public Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation) =>
        throw new NotSupportedException("请在 OpenCode 桌面取消原会话轮次");

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId,
        eWorkbenchApprovalDecision Decision, CancellationToken Cancellation) => throw new NotSupportedException("请在 OpenCode 桌面审批");

    public Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation) =>
        throw new NotSupportedException("请打开连接到同一服务的 OpenCode Desktop");
}
