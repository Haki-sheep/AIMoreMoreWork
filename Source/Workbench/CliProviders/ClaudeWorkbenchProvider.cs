using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed class ClaudeWorkbenchProvider : IWorkbenchProvider
{
    private sealed record Transcript(string Path, string SessionId, string Title, string Cwd, DateTimeOffset UpdatedAt);
    private readonly CliWorkbenchTurns Turns = new();
    private readonly RelayCliSessionStore Sessions = new(Path.Combine(RelayLimits.Root, ClaudeRelayRunner.InstanceId, "sessions"), "Claude Code");
    private const string InstanceId = ClaudeRelayRunner.InstanceId;
    private static readonly string[] EffortList = ["low", "medium", "high", "xhigh", "max"];
    private static readonly HttpClient SharedModelHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };
    private readonly HttpClient ModelHttp;
    private readonly Func<ProcessStartInfo> PrepareModelProbe;

    public ClaudeWorkbenchProvider() : this(SharedModelHttp, static () =>
        ClaudeCodeCli.StartInfo(ClaudeCodeCli.ResolvePath(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "")) { }

    public ClaudeWorkbenchProvider(HttpClient ModelHttp, Func<ProcessStartInfo> PrepareModelProbe)
    {
        this.ModelHttp = ModelHttp;
        this.PrepareModelProbe = PrepareModelProbe;
    }

    public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Claude;

    #region Sessions
    public Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        CliWorkbenchJson.RequireInstance(Seat.InstanceId, InstanceId);
        string id = WorkbenchSessionFiles.Id(Seat);
        WorkbenchSessionFiles.ApplyCli(InstanceId, id, Action);
        return Task.CompletedTask;
    }

    public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        var eAvailability = eWorkbenchAvailability.Ready;
        string detail;
        var Preferences = ReadPreferences();
        string defaultModel = Preferences.Model;
        var ModelList = Preferences.Models;
        Dictionary<string, List<string>>? ModelThinkingDict = null;
        try
        {
            var Info = PrepareModelProbe();
            detail = "stream-json · Claude Desktop 网关已配置";
            using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                ModelThinkingDict = await ReadModelCatalogAsync(Info, Deadline.Token).ConfigureAwait(false);
                ModelList = ModelThinkingDict.Keys.ToList();
                ModelThinkingDict.TryAdd(defaultModel, []);
            }
            catch (HttpRequestException Error) when (Error.StatusCode == HttpStatusCode.Unauthorized && !Cancellation.IsCancellationRequested)
            {
                eAvailability = eWorkbenchAvailability.NeedsLogin;
                detail = "Claude Desktop 网关认证失败（HTTP 401），请在 CC Switch 更新当前网关的凭据后刷新本机 Agent";
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                detail += " · 模型目录查询失败，显示本机配置 · " + Error.Message;
            }
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            eAvailability = Error is FileNotFoundException Missing && Missing.FileName is null
                ? eWorkbenchAvailability.Unavailable : eWorkbenchAvailability.NeedsLogin;
            detail = Error.Message;
        }
        if (!ModelList.Contains(defaultModel, StringComparer.Ordinal)) ModelList.Insert(0, defaultModel);
        bool ready = eAvailability == eWorkbenchAvailability.Ready;
        var ThinkingList = ModelThinkingDict?.Values.SelectMany(Efforts => Efforts).Distinct(StringComparer.Ordinal).ToList() ?? [];
        string? defaultThinking = ModelThinkingDict?.GetValueOrDefault(defaultModel)?.Contains(Preferences.Thinking ?? "", StringComparer.Ordinal) == true
            ? Preferences.Thinking : null;
        var Capabilities = new WorkbenchProviderCapabilities(eWorkbenchStreamMode.Delta, true, ready, true, ready, ThinkingList.Count > 0,
            true, "local-transcript", true, SupportsImages: ready, SupportsPermissionMode: ready,
            PermissionModeDescriptions: ready ? DescribePermissionModes() : null);
        return [new(InstanceId, Kind, InstanceId, "Claude Code", "CL", "#C97758", eAvailability, detail, defaultModel,
            ModelList, ThinkingList, Capabilities, "/avatars/claude.png", defaultThinking, ModelThinkingDict)];
    }

    private static (string Model, string? Thinking, List<string> Models) ReadPreferences()
    {
        string PathValue = Path.Combine(ClaudeCodeCli.Home, "settings.json");
        if (File.Exists(PathValue))
        {
            try
            {
                using var Document = JsonDocument.Parse(File.ReadAllText(PathValue));
                var Root = Document.RootElement;
                string Model = CliWorkbenchJson.Or(Root.Text("model"), ClaudeRelayRunner.DefaultModel);
                string? Thinking = CliWorkbenchJson.Optional(Root.Text("effortLevel"));
                var ModelList = Root.Field("availableModels").Elements().Where(Value => Value.ValueKind == JsonValueKind.String)
                    .Select(Value => Value.GetString()!).Where(ModelId => ModelId.Length != 0).Distinct(StringComparer.Ordinal).ToList();
                return (Model, Thinking is not null && EffortList.Contains(Thinking) ? Thinking : null, ModelList);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
            {
                Trace.TraceWarning("Workbench Claude model settings: {0}", Error.Message);
            }
        }
        return (ClaudeRelayRunner.DefaultModel, null, []);
    }

    private async Task<Dictionary<string, List<string>>> ReadModelCatalogAsync(ProcessStartInfo Info, CancellationToken Cancellation)
    {
        string Gateway = Info.Environment["ANTHROPIC_BASE_URL"]!;
        string Endpoint = Gateway.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? Gateway + "/models" : Gateway + "/v1/models";
        var ModelDict = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var CursorHashList = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            using var Request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "?limit=100" + (cursor is null ? "" : "&after_id=" + Uri.EscapeDataString(cursor)));
            Request.Headers.Add("anthropic-version", "2023-06-01");
            if (Info.Environment.TryGetValue("ANTHROPIC_AUTH_TOKEN", out string? Bearer)) Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Bearer);
            else Request.Headers.Add("x-api-key", Info.Environment["ANTHROPIC_API_KEY"]);
            using var Response = await ModelHttp.SendAsync(Request, HttpCompletionOption.ResponseHeadersRead, Cancellation).ConfigureAwait(false);
            if (!Response.IsSuccessStatusCode) throw new HttpRequestException("HTTP " + (int)Response.StatusCode, null, Response.StatusCode);
            using var Document = await JsonDocument.ParseAsync(await Response.Content.ReadAsStreamAsync(Cancellation).ConfigureAwait(false), cancellationToken: Cancellation).ConfigureAwait(false);
            var Page = Document.RootElement;
            foreach (var Entry in Page.GetProperty("data").EnumerateArray())
            {
                string Id = Entry.Text("id");
                if (Id.Length == 0) continue;
                var Effort = Entry.Field("capabilities").Field("effort");
                ModelDict.TryAdd(Id, EffortList.Where(Level => Effort.Field(Level).Flag("supported")).ToList());
            }
            cursor = Page.Flag("has_more") ? Page.RequiredText("last_id") : null;
            if (cursor is not null && !CursorHashList.Add(cursor)) throw new InvalidDataException("Claude 返回重复的模型分页游标");
        } while (cursor is not null);
        return ModelDict;
    }

    public async Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(InstanceId, ClaudeWorkbenchProvider.InstanceId);
        var ResultDict = new Dictionary<string, WorkbenchExternalSession>(StringComparer.OrdinalIgnoreCase);
        foreach (string PathValue in TranscriptPaths("*.jsonl", CwdFilter))
        {
            Cancellation.ThrowIfCancellationRequested();
            string sessionId = Path.GetFileNameWithoutExtension(PathValue);
            if (!Guid.TryParseExact(sessionId, "D", out _)) continue;
            try
            {
                var Info = await ReadTranscriptAsync(PathValue, sessionId, CwdFilter, Cancellation).ConfigureAwait(false);
                if (Info is not null && (!ResultDict.TryGetValue(sessionId, out var Previous) || Previous.UpdatedAt < Info.UpdatedAt))
                    ResultDict[sessionId] = new(sessionId, Info.Title, Info.Cwd, Turns.IsRunning(InstanceId, sessionId), Info.UpdatedAt);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                Program.LogError(new IOException("无法读取 Claude Code 会话转录 " + PathValue, Error));
            }
        }
        for (int offset = 0; ; offset += RelayLimits.PageSize)
        {
            Cancellation.ThrowIfCancellationRequested();
            var SessionList = Sessions.List(null, offset);
            foreach (var Session in SessionList)
            {
                if (!CliWorkbenchJson.MatchesCwd(Session.Cwd, CwdFilter)) continue;
                if (ResultDict.TryGetValue(Session.Id, out var Existing))
                    ResultDict[Session.Id] = Existing with { Title = CliWorkbenchJson.Or(Session.Title, Existing.Title), Cwd = CliWorkbenchJson.Or(Existing.Cwd, Session.Cwd) };
                else
                    ResultDict.Add(Session.Id, new(Session.Id, Session.Title, Session.Cwd, Turns.IsRunning(InstanceId, Session.Id), DateTimeOffset.UnixEpoch));
            }
            if (SessionList.Count < RelayLimits.PageSize) break;
        }
        return ResultDict.Values.Where(Item => CliWorkbenchJson.MatchesCwd(Item.Cwd, CwdFilter)).OrderByDescending(Item => Item.UpdatedAt).ToList();
    }

    public Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        CliWorkbenchJson.RequireInstance(InstanceId, ClaudeWorkbenchProvider.InstanceId);
        ClaudeCodeCli.StartInfo(ClaudeCodeCli.ResolvePath(), Cwd, Model);
        return Task.FromResult(new WorkbenchExternalSession(Guid.NewGuid().ToString("D"), Title, Cwd, false, DateTimeOffset.UtcNow));
    }

    internal static async Task<RelayCliSession?> ReadNativeRelaySessionAsync(RelayCliSession Registered, CancellationToken Cancellation)
    {
        if (!Guid.TryParseExact(Registered.Id, "D", out _) || !Path.IsPathFullyQualified(Registered.Cwd)) return null;
        string? path = FindTranscript(Registered.Id);
        if (path is null ||
            await ReadTranscriptAsync(path, Registered.Id, Registered.Cwd, Cancellation).ConfigureAwait(false) is not { Cwd.Length: > 0 })
            return null;
        return Registered with
        {
            Model = CliWorkbenchJson.Or(Registered.Model, CliWorkbenchJson.Or(ReadPreferences().Model, ClaudeRelayRunner.DefaultModel)),
            CliPath = ClaudeCodeCli.ResolvePath()
        };
    }

    public async Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        CliWorkbenchJson.RequireInstance(Seat.InstanceId, InstanceId);
        string sessionId = CliWorkbenchJson.RequireSession(Seat);
        string? path = FindTranscript(sessionId);
        if (path is null)
        {
            if (Seat.Owner == eWorkbenchSeatOwner.Workbench) return [];
            throw new FileNotFoundException("找不到 Claude Code 会话转录 " + sessionId);
        }

        var ItemList = new List<WorkbenchTranscriptItem>();
        var ItemIndexDict = new Dictionary<string, int>(StringComparer.Ordinal);
        string turnId = sessionId;
        var UpdatedAt = File.GetLastWriteTimeUtc(path);
        await foreach (var Data in ReadTranscriptRecordsAsync(path, Cancellation).ConfigureAwait(false))
        {
            if (Data.Flag("isSidechain") || Data.Flag("isMeta")) continue;
            string type = Data.Text("type");
            if (type is not ("assistant" or "user")) continue;
            var Message = Data.Field("message");
            var Content = Message.Field("content");
            string messageId = Data.Text("uuid") is { Length: > 0 } RecordId ? RecordId : Message.RequiredText("id");
            var Timestamp = Data.Field("timestamp").Timestamp(UpdatedAt);
            if (type == "user" && (Content.ValueKind == JsonValueKind.String || Content.Elements().Any(Block => Block.Text("type") == "text")))
                turnId = messageId;
            if (Content.ValueKind == JsonValueKind.String)
                Store(messageId, type == "user" ? eWorkbenchItemKind.UserMessage : eWorkbenchItemKind.AssistantMessage, Content.AsText(), null);
            int index = 0;
            foreach (var Block in Content.Elements())
            {
                string itemId = messageId + ":" + index++;
                switch (Block.Text("type"))
                {
                    case "text":
                        Store(itemId, type == "user" ? eWorkbenchItemKind.UserMessage : eWorkbenchItemKind.AssistantMessage, Block.Text("text"), null);
                        break;
                    case "thinking":
                        Store(itemId, eWorkbenchItemKind.Reasoning, Block.Text("thinking"), null);
                        break;
                    case "tool_use":
                        var Call = ReadCall(Block);
                        Store(Call.CallId, eWorkbenchItemKind.ToolCall, Call.Name, Call);
                        break;
                    case "tool_result":
                        string callId = Block.RequiredText("tool_use_id");
                        var Tool = ItemIndexDict.TryGetValue(callId, out int itemIndex) ? ItemList[itemIndex].Tool! : new WorkbenchToolDetail(callId, callId, "", "", false);
                        Store(callId, eWorkbenchItemKind.ToolCall, Tool.Name, ReadResult(Tool, Block));
                        break;
                }
            }

            void Store(string ItemId, eWorkbenchItemKind Kind, string Text, WorkbenchToolDetail? Tool)
            {
                var eStatus = Tool?.IsError == true ? eWorkbenchItemStatus.Failed : eWorkbenchItemStatus.Completed;
                if (ItemIndexDict.TryGetValue(ItemId, out int itemIndex))
                    ItemList[itemIndex] = ItemList[itemIndex] with { Status = eStatus, Text = Text, Tool = Tool, UpdatedAt = Timestamp };
                else
                {
                    ItemIndexDict.Add(ItemId, ItemList.Count);
                    ItemList.Add(new(ItemId, Seat.Id, turnId, Kind, eStatus, Text, Tool, null, ItemList.Count + 1, Timestamp));
                }
            }
        }
        return ItemList;
    }
    #endregion

    #region Turns
    public Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request,
        Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(Seat.InstanceId, InstanceId);
        return Turns.RunAsync(Seat, Request, OnEvent, Turn => RunAsync(Seat, Turn), Cancellation);
    }

    private async Task<eWorkbenchCommandState> RunAsync(WorkbenchSeatSession Seat, CliWorkbenchTurn Turn)
    {
        string? path = FindTranscript(Turn.SessionId);
        if (path is null && Seat.Owner != eWorkbenchSeatOwner.Workbench)
            throw new FileNotFoundException("找不到可续接的 Claude Code 会话 " + Turn.SessionId);
        var Preferences = ReadPreferences();
        string model = CliWorkbenchJson.Or(Turn.Request.Model, CliWorkbenchJson.Or(Seat.Model, Preferences.Model));
        string thinking = CliWorkbenchJson.Or(Turn.Request.Thinking, Seat.Thinking);
        var Info = ClaudeCodeCli.StartInfo(ClaudeCodeCli.ResolvePath(), Turn.Request.Cwd, model);
        foreach (string Argument in new[] { "--print", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            path is null ? "--session-id" : "--resume", Turn.SessionId })
            Info.ArgumentList.Add(Argument);
        if (thinking.Length != 0)
        {
            if (!EffortList.Contains(thinking, StringComparer.Ordinal)) throw new ArgumentException("Claude Code 不支持思考档位 " + thinking);
            Info.ArgumentList.Add("--effort");
            Info.ArgumentList.Add(thinking);
        }
        bool interactive = Turn.Request.PermissionMode is not null;
        if (Turn.Request.PermissionMode is { } ePermissionMode)
        {
            Info.ArgumentList.Add("--permission-mode");
            Info.ArgumentList.Add(PermissionArgument(ePermissionMode));
            Info.ArgumentList.Add("--permission-prompts");
            Info.ArgumentList.Add("host");
            Info.ArgumentList.Add("--permission-prompt-tool");
            Info.ArgumentList.Add("stdio");
        }
        var Stream = new ClaudeWorkbenchStream(Turn);
        string input = Turn.Request.ProviderPrompt;
        if (interactive || Turn.Request.Attachments.Count != 0)
        {
            Info.ArgumentList.Add("--input-format");
            Info.ArgumentList.Add("stream-json");
            var ContentList = new List<object>();
            if (input.Length != 0) ContentList.Add(new { type = "text", text = input });
            foreach (var Attachment in Turn.Request.Attachments)
            {
                string data = await Attachment.ReadBase64Async(Turn.Token).ConfigureAwait(false);
                ContentList.Add(new { type = "image", source = new { type = "base64", media_type = Attachment.MimeType, data } });
            }
            input = JsonSerializer.Serialize(new
            {
                type = "user",
                message = new { role = "user", content = ContentList },
                parent_tool_use_id = (string?)null,
                session_id = Turn.SessionId
            }) + "\n";
        }
        (int ExitCode, string Error) Execution;
        if (interactive)
            Execution = await RunWithApprovalsAsync(Info, Turn, Stream, input).ConfigureAwait(false);
        else
        {
            await Turn.StartedAsync().ConfigureAwait(false);
            Execution = await CliWorkbenchProcess.RunAsync(Info, "Claude Code", input, Stream.ReadAsync, Turn.Token).ConfigureAwait(false);
        }
        Turn.Token.ThrowIfCancellationRequested();
        CliWorkbenchProcess.CheckResult("Claude Code", Execution.ExitCode, Execution.Error, Stream.Result);
        return eWorkbenchCommandState.Completed;
    }

    internal static string PermissionArgument(eWorkbenchPermissionMode Mode) => Mode switch
    {
        eWorkbenchPermissionMode.Ask => "manual",
        eWorkbenchPermissionMode.Auto => "auto",
        eWorkbenchPermissionMode.Full => "bypassPermissions",
        _ => throw new ArgumentOutOfRangeException(nameof(Mode))
    };

    internal static Dictionary<eWorkbenchPermissionMode, string> DescribePermissionModes() => new()
    {
        [eWorkbenchPermissionMode.Ask] = "采用 Claude Code 的手动模式，需要权限的操作由您批准",
        [eWorkbenchPermissionMode.Auto] = "请求 Claude Code 原生 Auto 分类审核，实际可用性取决于模型、网关和组织策略",
        [eWorkbenchPermissionMode.Full] = "采用 Claude Code 的 bypassPermissions，原生管理策略继续生效"
    };

    private async Task<(int ExitCode, string Error)> RunWithApprovalsAsync(
        ProcessStartInfo Info, CliWorkbenchTurn Turn, ClaudeWorkbenchStream Stream, string Prompt)
    {
        const string InitializeId = "workbench-initialize";
        string initialization = JsonSerializer.Serialize(new
        {
            type = "control_request", request_id = InitializeId, request = new { subtype = "initialize" }
        }) + "\n";
        bool initialized = false;
        bool completed = false;
        using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Turn.Token);
        Lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return await CliWorkbenchProcess.RunInteractiveAsync(Info, "Claude Code", initialization, ReadLineAsync, Lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!Turn.Token.IsCancellationRequested && Lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("Claude Code 权限审批通道初始化超时");
        }

        async Task<bool> ReadLineAsync(string Line, StreamWriter Writer, CancellationToken Cancellation)
        {
            using var Document = JsonDocument.Parse(Line);
            var Frame = Document.RootElement;
            var Response = Frame.Field("response");
            switch (Frame.Text("type"))
            {
                case "control_response" when Response.Text("request_id") == InitializeId && !initialized:
                    if (Response.Text("subtype") != "success")
                        throw new IOException("Claude Code 未能初始化权限审批通道");
                    initialized = true;
                    Lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                    await CliWorkbenchProcess.WriteInputAsync(Writer, Prompt, Cancellation).ConfigureAwait(false);
                    await Turn.StartedAsync().ConfigureAwait(false);
                    return false;
                case "control_request" when !completed:
                    await RespondControlAsync(Turn, Frame, Writer, Cancellation).ConfigureAwait(false);
                    return false;
                default:
                    await Stream.ReadAsync(Line).ConfigureAwait(false);
                    if (Frame.Text("type") == "result") completed = true;
                    return completed;
            }
        }
    }

    private async Task RespondControlAsync(CliWorkbenchTurn Turn, JsonElement Frame, StreamWriter Writer, CancellationToken Cancellation)
    {
        string requestId = Frame.RequiredText("request_id");
        var Request = Frame.Field("request");
        var Input = Request.Field("input");
        string name = Request.Text("tool_name");
        if (Request.Text("subtype") != "can_use_tool" || name.Length == 0 || Input.ValueKind != JsonValueKind.Object || name == "AskUserQuestion")
        {
            string message = name == "AskUserQuestion" && Turn.Request.AgentInstructions is not null
                ? "请使用当前请求中的 MieDeck 交互约定向用户提问" : "工作台无法回答此类 Claude Code 控制请求";
            string error = JsonSerializer.Serialize(new
            {
                type = "control_response", response = new { subtype = "error", request_id = requestId, error = message }
            });
            await CliWorkbenchProcess.WriteInputAsync(Writer, error + "\n", Cancellation).ConfigureAwait(false);
            return;
        }

        var Approval = new WorkbenchApprovalDetail(Turn.Id + ":approval:" + requestId, "can_use_tool",
            CliWorkbenchJson.Or(Request.Text("title"), name),
            RelayLimits.Excerpt(CliWorkbenchJson.Or(Request.Text("description"),
                CliWorkbenchJson.Or(Request.Text("decision_reason"), Input.GetRawText())), 4000),
            Input.Text("command"), CliWorkbenchJson.Or(Request.Text("blocked_path"),
                CliWorkbenchJson.Or(Input.Text("file_path"), Input.Text("url"))), false, null);
        await Turns.HandleApprovalAsync(Turn, Approval, eDecision => CliWorkbenchProcess.WriteInputAsync(Writer,
            ToolPermissionResponse(requestId, Input, eDecision) + "\n", Cancellation), Cancellation).ConfigureAwait(false);
    }

    internal static string ToolPermissionResponse(string RequestId, JsonElement Input, eWorkbenchApprovalDecision Decision)
    {
        object Result = Decision == eWorkbenchApprovalDecision.Approve
            ? new { behavior = "allow", updatedInput = Input }
            : new { behavior = "deny", message = "用户拒绝工作台审批" };
        return JsonSerializer.Serialize(new
        {
            type = "control_response", response = new { subtype = "success", request_id = RequestId, response = Result }
        });
    }

    public Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
        => Turns.CancelAsync(Seat, ClientRequestId, Cancellation);

    public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId, eWorkbenchApprovalDecision Decision, CancellationToken Cancellation)
        => Turns.RespondAsync(Seat, ApprovalId, Decision, Cancellation);

    public async Task<WorkbenchContextUsage?> ReadContextDetailsAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string Cwd,
        CancellationToken Cancellation)
    {
        string sessionId = CliWorkbenchJson.RequireSession(Seat);
        if (FindTranscript(sessionId) is null) return null;
        var Info = ClaudeCodeCli.StartInfo(ClaudeCodeCli.ResolvePath(), Cwd, Seat.Model);
        foreach (string argument in new[] { "--print", "--resume", sessionId, "--fork-session", "--no-session-persistence",
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose" }) Info.ArgumentList.Add(argument);
        const string initialize = """{"type":"control_request","request_id":"init","request":{"subtype":"initialize"}}""";
        const string query = """{"type":"control_request","request_id":"usage","request":{"subtype":"get_context_usage","detail":"summary"}}""";
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(25));
        WorkbenchContextUsage? Usage = null;
        var Execution = await CliWorkbenchProcess.RunInteractiveAsync(Info, "Claude Code", initialize + "\n", async (line, Writer, Token) =>
        {
            using var Document = JsonDocument.Parse(line);
            var Frame = Document.RootElement;
            if (Frame.Text("type") != "control_response") return false;
            var Response = Frame.Field("response");
            if (Response.Text("subtype") != "success") throw new IOException("Claude Code 无法读取上下文明细 " + Response.Text("error"));
            if (Response.Text("request_id") == "init") await CliWorkbenchProcess.WriteInputAsync(Writer, query + "\n", Token);
            if (Response.Text("request_id") != "usage") return false;
            Usage = WorkbenchUsageSamples.ClaudeReport(Response.Field("response"));
            return true;
        }, Deadline.Token).ConfigureAwait(false);
        if (Execution.ExitCode != 0 && Usage is null) throw new IOException("Claude Code 读取上下文失败，退出码 " + Execution.ExitCode);
        return Usage;
    }

    public Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
    {
        CliWorkbenchJson.RequireInstance(InstanceId, ClaudeWorkbenchProvider.InstanceId);
        Cancellation.ThrowIfCancellationRequested();
        ClaudeDesktopDialog.OpenDesktop();
        return Task.CompletedTask;
    }

    public void Dispose() => Turns.Dispose();
    #endregion

    #region Transcript files
    private static IEnumerable<string> TranscriptPaths(string Pattern, string? CwdFilter = null)
    {
        string root = Path.Combine(ClaudeCodeCli.Home, "projects");
        if (!Directory.Exists(root)) return [];
        var FolderList = Directory.EnumerateDirectories(root);
        if (!string.IsNullOrWhiteSpace(CwdFilter))
        {
            string cwd = AgentCatalog.NormalizePath(CwdFilter);
            string key = string.Concat(cwd.Select(Character => char.IsAsciiLetterOrDigit(Character) ? Character : '-'));
            string? longKeyPrefix = key.Length > 200 ? key[..200] + "-" : null;
            FolderList = FolderList.Where(Folder =>
            {
                string name = Path.GetFileName(Folder);
                return name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                    longKeyPrefix is not null && name.StartsWith(longKeyPrefix, StringComparison.OrdinalIgnoreCase);
            });
        }
        return FolderList.SelectMany(Folder => Directory.EnumerateFiles(Folder, Pattern));
    }

    private static string? FindTranscript(string SessionId)
    {
        if (!Guid.TryParseExact(SessionId, "D", out var Parsed)) throw new InvalidDataException("Claude Code 会话 ID 必须为 UUID " + SessionId);
        return TranscriptPaths(Parsed.ToString("D") + ".jsonl").Where(PathValue => new FileInfo(PathValue).Length > 0)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    private static StreamReader OpenTranscript(string PathValue)
        => new(new FileStream(PathValue, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan));

    private static async Task<Transcript?> ReadTranscriptAsync(string PathValue, string SessionId, string? CwdFilter, CancellationToken Cancellation)
    {
        string cwd = "", title = "", customTitle = "";
        await foreach (var Data in ReadTranscriptRecordsAsync(PathValue, Cancellation).ConfigureAwait(false))
        {
            if (cwd.Length == 0 && Data.Text("cwd") is { Length: > 0 } RecordCwd)
            {
                if (!CliWorkbenchJson.MatchesCwd(RecordCwd, CwdFilter)) return null;
                cwd = RecordCwd;
            }
            customTitle = CliWorkbenchJson.Or(Data.Text("customTitle"), customTitle);
            if (title.Length != 0 || Data.Text("type") != "user" || Data.Flag("isMeta") || Data.Flag("isSidechain")) continue;
            var Content = Data.Field("message").Field("content");
            title = CliWorkbenchJson.Or(Content.AsText(), string.Join(" ", Content.Elements().Where(Block => Block.Text("type") == "text").Select(Block => Block.Text("text")))).Trim();
            int newline = title.IndexOfAny(['\r', '\n']);
            if (newline >= 0) title = title[..newline];
        }
        if (cwd.Length == 0 && title.Length == 0 && customTitle.Length == 0) return null;
        return new(PathValue, SessionId, CliWorkbenchJson.Or(customTitle, CliWorkbenchJson.Or(title, SessionId)), cwd, File.GetLastWriteTimeUtc(PathValue));
    }

    private static async IAsyncEnumerable<JsonElement> ReadTranscriptRecordsAsync(string PathValue, [EnumeratorCancellation] CancellationToken Cancellation)
    {
        using var Reader = OpenTranscript(PathValue);
        var BufferList = new char[4096];
        var Pending = new StringBuilder();
        int lineNumber = 1;
        int count;
        while ((count = await Reader.ReadAsync(BufferList.AsMemory(), Cancellation).ConfigureAwait(false)) > 0)
        {
            int start = 0;
            while (start < count)
            {
                Cancellation.ThrowIfCancellationRequested();
                int end = Array.IndexOf(BufferList, '\n', start, count - start);
                if (end < 0)
                {
                    Pending.Append(BufferList, start, count - start);
                    break;
                }
                Pending.Append(BufferList, start, end - start);
                using var Record = ParseRecord(Pending.ToString(), PathValue, lineNumber++, true);
                Pending.Clear();
                if (Record is not null) yield return Record.RootElement;
                start = end + 1;
            }
        }
        if (Pending.Length > 0)
        {
            using var Record = ParseRecord(Pending.ToString(), PathValue, lineNumber, false);
            if (Record is not null) yield return Record.RootElement;
        }
    }

    private static JsonDocument? ParseRecord(string Line, string PathValue, int LineNumber, bool HasTerminator)
    {
        if (string.IsNullOrWhiteSpace(Line)) return null;
        try
        {
            var Record = JsonDocument.Parse(Line);
            if (Record.RootElement.ValueKind == JsonValueKind.Object) return Record;
            Record.Dispose();
            Program.LogError(new InvalidDataException($"Claude Code 转录应为 JSON 对象 {PathValue}:{LineNumber}"));
        }
        catch (JsonException Error)
        {
            if (!HasTerminator && IsIncompleteRecord(Line)) return null;
            Program.LogError(new InvalidDataException($"Claude Code 转录 JSON 损坏 {PathValue}:{LineNumber}", Error));
        }
        return null;
    }

    private static bool IsIncompleteRecord(string Line)
    {
        try
        {
            var Reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(Line), isFinalBlock: false, state: default);
            while (Reader.Read()) { }
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static WorkbenchToolDetail ReadCall(JsonElement Block)
        => new(Block.RequiredText("id"), Block.RequiredText("name"), Block.Field("input").Raw(), "", false);

    internal static WorkbenchToolDetail ReadResult(WorkbenchToolDetail Tool, JsonElement Block)
    {
        var Content = Block.Field("content");
        string output = Content.ValueKind == JsonValueKind.Array
            ? string.Join("\n", Content.Elements().Select(Item => CliWorkbenchJson.Or(Item.Text("text"), Item.Display())))
            : Content.Display();
        return Tool with { OutputText = output, IsError = Block.Flag("is_error") };
    }
    #endregion
}
