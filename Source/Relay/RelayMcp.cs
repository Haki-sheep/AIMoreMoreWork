using System.Text;
using System.Text.Json;

namespace CodexInstanceManager;

public static class RelayMcp
{
    private static readonly JsonElement Catalog = JsonSerializer.SerializeToElement(ToolList());
    private static readonly JsonElement EmptyArguments = JsonSerializer.SerializeToElement(new { });

    #region Protocol
    public static async Task RunAsync(string InstanceId, Stream Input, Stream Output, CancellationToken Cancellation, string? PipeName = null, string? OutboxRoot = null, string? BoundThreadId = null)
    {
        using var Reader = new BufferedStream(Input);
        using var Writer = new StreamWriter(Output, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        while (await RelayWire.ReadLineAsync(Reader, Cancellation) is string Line)
        {
            if (Line.Length == 0) continue;
            JsonDocument Document;
            try { Document = JsonDocument.Parse(Line); }
            catch (JsonException)
            {
                await Writer.WriteLineAsync(JsonSerializer.Serialize(ProtocolError(null, -32700, "无法解析 MCP 请求 JSON")));
                continue;
            }
            using (Document)
            {
                var Response = await HandleMessageAsync(InstanceId, BoundThreadId, Document.RootElement, Cancellation, PipeName, OutboxRoot);
                if (Response is not null) await Writer.WriteLineAsync(JsonSerializer.Serialize(Response));
            }
        }
    }

    private static async Task<object?> HandleMessageAsync(string InstanceId, string? BoundThreadId, JsonElement Message,
        CancellationToken Cancellation, string? PipeName, string? OutboxRoot)
    {
        if (Message.ValueKind != JsonValueKind.Object || !TryText(Message, "jsonrpc", out string version) || version != "2.0" ||
            !TryText(Message, "method", out string method))
            return ProtocolError(null, -32600, "无效的 JSON-RPC 请求");
        if (!Message.TryGetProperty("id", out var Id)) return null;
        if (Id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            return ProtocolError(null, -32600, "无效的 JSON-RPC 请求 ID");

        var Parameters = Message.TryGetProperty("params", out var Value) ? Value : default;
        object Result;
        switch (method)
        {
            case "initialize":
                if (!TryText(Parameters, "protocolVersion", out string protocolVersion))
                    return ProtocolError(Id, -32602, "initialize 需要 protocolVersion");
                Result = new { protocolVersion, capabilities = new { tools = new { } }, serverInfo = new { name = RelayLimits.McpName, version = "1.2.0" }, instructions = "调用方取自 MCP 启动绑定 宿主元数据或当前会话环境 Claude Code 与 Cursor 从 agent_inbox 拉取结果。用户说交给/让/用 OpenCode 执行时必须调用 agent_start 且 instance=opencode；说交给/让/用 Devin 执行时必须调用 agent_start 且 instance=devin。严禁用宿主原生 subagent 的名称冒充 OpenCode 或 Devin。保存 agent_start 返回的真实 task_id 并用 agent_task 跟踪进度与结果。" };
                break;
            case "ping":
                Result = new { };
                break;
            case "tools/list":
                Result = new { tools = Catalog };
                break;
            case "tools/call":
                if (!TryText(Parameters, "name", out string name))
                    return ProtocolError(Id, -32602, "tools/call 需要工具名称");
                if (!Catalog.EnumerateArray().Any(Tool => Tool.GetProperty("name").GetString() == name))
                    return ProtocolError(Id, -32602, "未知 MCP 工具 " + name);
                var Arguments = Parameters.TryGetProperty("arguments", out var ArgumentValue) ? ArgumentValue : EmptyArguments;
                if (Arguments.ValueKind != JsonValueKind.Object)
                    return ProtocolError(Id, -32602, "工具 arguments 必须为 JSON 对象");
                Result = await CallAsync(InstanceId, BoundThreadId, name, Arguments, Parameters, Cancellation, PipeName, OutboxRoot);
                break;
            default:
                return ProtocolError(Id, -32601, "不支持的 MCP 方法 " + method);
        }
        return new { jsonrpc = "2.0", id = Id, result = Result };
    }

    private static async Task<object> CallAsync(string InstanceId, string? BoundThreadId, string Name, JsonElement Arguments,
        JsonElement Parameters, CancellationToken Cancellation, string? PipeName, string? OutboxRoot)
    {
        string threadId;
        try
        {
            string? MetadataThreadId = Parameters.TryGetProperty("_meta", out var Metadata) ? FindThreadId(Metadata) : null;
            threadId = ResolveThreadId(InstanceId, BoundThreadId, MetadataThreadId, Environment.GetEnvironmentVariable);
        }
        catch (Exception Error) when (Error is InvalidOperationException or JsonException or ArgumentException)
        {
            return ToolError(new { error = Error.Message, error_kind = "invalid_caller", operation_completed = false });
        }
        try
        {
            var Request = new RelayRequest(InstanceId, threadId, Name, Arguments);
            var Response = Name == "relay_report" ? await RelayOutbox.DeliverAsync(Request, Cancellation, PipeName, OutboxRoot)
                : await RelayHost.RequestAsync(Request, Cancellation, PipeName);
            return new { content = new[] { new { type = "text", text = Response.GetRawText() } }, isError = false };
        }
        catch (RelayRequestException Error)
        {
            string kind = Error.Kind == RelayRequestException.DeliveryUncertain && RelayRequestException.IsQuery(Name)
                ? RelayRequestException.QueryFailed : Error.Kind;
            string? nextAction = kind switch
            {
                RelayRequestException.ManagerUnavailable => "确认管理器正在运行后重新调用",
                RelayRequestException.DeliveryUncertain when RelayRequestException.UsesRequestId(Name)
                    => "先查询原操作是否已执行，如需重试请保留原 request_id",
                RelayRequestException.DeliveryUncertain => "先核对目标状态，再决定是否重试",
                _ => null
            };
            return ToolError(nextAction is null ? new RelayRequestException(kind, Error.Message).ErrorPayload()
                : new { error = Error.Message, error_kind = kind, operation_completed = kind == RelayRequestException.ManagerUnavailable ? false : (bool?)null, next_action = nextAction });
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            return ToolError(new { error = Error.Message, error_kind = "tool_error" });
        }
    }

    private static bool TryText(JsonElement Object, string Name, out string Text)
    {
        Text = Object.ValueKind == JsonValueKind.Object && Object.TryGetProperty(Name, out var Value) && Value.ValueKind == JsonValueKind.String
            ? Value.GetString()! : "";
        return !string.IsNullOrWhiteSpace(Text);
    }

    private static object ProtocolError(JsonElement? Id, int Code, string Message) =>
        new { jsonrpc = "2.0", id = Id, error = new { code = Code, message = Message } };

    private static object ToolError(object Payload) =>
        new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(Payload) } }, isError = true };

    internal static string ResolveThreadId(string InstanceId, string? BoundThreadId, string? MetadataThreadId, Func<string, string?> ReadEnvironment)
    {
        if (BoundThreadId is not null && MetadataThreadId is not null && BoundThreadId != MetadataThreadId)
            throw new InvalidOperationException("宿主会话与 MCP 启动时绑定的会话不一致");
        string? threadId = BoundThreadId ?? MetadataThreadId ?? AgentCli.ReadEnvironmentThread(InstanceId, ReadEnvironment);
        if (threadId is null && InstanceId == DshRelayRunner.InstanceId)
        {
            try { threadId = DshCallerContext.ReadCurrentThread(SettingsStore.Load(), ReadEnvironment); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return threadId ?? throw new InvalidOperationException("执行器未提供会话元数据或会话环境 请在 MCP 启动时绑定实际会话");
    }

    public static string ReadThreadId(JsonElement Metadata) => FindThreadId(Metadata)
        ?? throw new InvalidOperationException("执行器未提供会话元数据 无法核对任务归属");

    private static string? FindThreadId(JsonElement Metadata)
    {
        if (Metadata.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("会话元数据必须为 JSON 对象");
        foreach (string Key in new[] { "openai/threadId", "openai/thread_id", "codexThreadId", "codex_thread_id", "threadId", "thread_id" })
            if (Metadata.TryGetProperty(Key, out var Value) && Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(Value.GetString())) return Value.GetString()!;
        if (Metadata.TryGetProperty("x-codex-turn-metadata", out var Turn))
        {
            using var Document = JsonDocument.Parse(Turn.ValueKind == JsonValueKind.String ? Turn.GetString()! : Turn.GetRawText());
            if (Document.RootElement.TryGetProperty("thread_id", out var Value)) return Value.GetString()!;
        }
        if (Metadata.TryGetProperty("thread", out var Thread) && Thread.TryGetProperty("id", out var Id)) return Id.GetString()!;
        return null;
    }
    #endregion

    #region Tools
    private static object[] ToolList() => LegacyTools().Concat(AgentToolCatalog.Tools()).ToArray();

    private static object[] LegacyTools() => new object[]
    {
        Tool("relay_channel", "读取 AIMoreMoreWork 已保存的旧式联调通道 新派发使用 agent_start 指定实例与会话", new { }, Array.Empty<string>()),
        Tool("relay_dispatch", "主会话向用户已绑定的执行会话派发明确任务 用户启用通道即授权本任务交接及其结果回传 request_id 为本次业务请求的唯一标识 重试必须保持不变 " + RelayLimits.DispatchWaitInstruction, new { request_id = Text(128), title = Text(120), instructions = Text(RelayLimits.MaxTextLength), acceptance = Text(RelayLimits.MaxTextLength) }, new[] { "request_id", "title", "instructions", "acceptance" }),
        Tool("relay_report", "执行方回报结果 给原主会话验收 审核任务可填 review 相同回报可重试", new
        {
            task_id = Text(128), outcome = new { type = "string", @enum = new[] { "completed", "needs_decision", "failed" } },
            summary = Text(RelayLimits.MaxTextLength), artifacts = new { type = "array", items = Text(1024), maxItems = 20 },
            review = new { type = "object", properties = new { passed = new { type = "boolean" }, feedback = new { type = "string", maxLength = RelayLimits.MaxTextLength } }, required = new[] { "passed", "feedback" }, additionalProperties = false }
        }, new[] { "task_id", "outcome", "summary", "artifacts" }),
        Tool("relay_accept", "仅主会话在根据原需求验证完成后调用 确认联调任务验收通过 不得因为执行会话自报完成就直接确认", new { task_id = Text(128) }, new[] { "task_id" })
    };

    private static object Text(int MaxLength) => new { type = "string", minLength = 1, maxLength = MaxLength };
    private static object Tool(string Name, string Description, object Properties, string[] RequiredList) => new { name = Name, description = Description, inputSchema = new { type = "object", properties = Properties, required = RequiredList, additionalProperties = false } };
    #endregion
}
