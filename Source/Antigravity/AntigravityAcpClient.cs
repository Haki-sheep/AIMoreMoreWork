using System.Diagnostics;
using System.Text.Json;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

internal sealed class AntigravityAcpClient : IDisposable
{
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(20);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> NewDirectoryDict = new();
    private readonly JsonRpcStdioClient Rpc;
    private AntigravityAcpClient(JsonRpcStdioClient Rpc) => this.Rpc = Rpc;
    public void Dispose() => Rpc.Dispose();

    internal static async Task<List<AntigravitySession>> ListAvailableAsync(CancellationToken Cancellation)
    {
        using var Desktop = AntigravityDesktopClient.TryConnect();
        if (Desktop is not null) return await Desktop.SessionsAsync(Cancellation);
        using var Cli = await OpenAsync(Cancellation);
        return await Cli.SessionsAsync(Cancellation);
    }

    internal static async Task<AntigravityAcpClient> OpenAsync(CancellationToken Cancellation)
    {
        string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("未安装 Google Antigravity CLI 请安装 agy 并完成登录", executable);
        var Info = new ProcessStartInfo(executable);
        Info.ArgumentList.Add("acp");
        Info.ArgumentList.Add("--app-data-dir");
        Info.ArgumentList.Add("antigravity");
        var Rpc = new JsonRpcStdioClient(Info, "Antigravity CLI", true);
        try
        {
            var Result = await Rpc.RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, Cancellation, SetupTimeout);
            if (!Result.Field("agentCapabilities").Flag("loadSession")) throw new NotSupportedException("agy ACP 未提供按 ID 续接会话");
            return new(Rpc);
        }
        catch { Rpc.Dispose(); throw; }
    }

    internal async Task<List<AntigravitySession>> SessionsAsync(CancellationToken Cancellation)
    {
        var SessionList = new List<AntigravitySession>();
        var CursorHashList = new HashSet<string>();
        string cursor = "";
        do
        {
            var Page = await Rpc.RequestAsync("session/list", cursor.Length == 0 ? new { } : (object)new { cursor }, Cancellation, SetupTimeout);
            foreach (var Item in Page.GetProperty("sessions").EnumerateArray())
            {
                string id = Item.RequiredText("sessionId");
                if (AntigravitySessionLifecycle.Archived(AntigravityDesktopClient.HomePath, id)) continue;
                string cwd = Item.Text("cwd");
                if (cwd.Length >= 4 && cwd[0] == '/' && char.IsAsciiLetter(cwd[1]) && cwd[2] == ':') cwd = cwd[1..];
                if (Path.IsPathFullyQualified(cwd)) cwd = ManagerPaths.Normalize(cwd);
                SessionList.Add(new(id, Item.Text("title"), cwd, false, -1,
                    DateTimeOffset.TryParse(Item.Text("updatedAt"), out var Updated) ? Updated : DateTimeOffset.MinValue));
            }
            cursor = Page.Text("nextCursor");
            if (cursor.Length != 0 && !CursorHashList.Add(cursor)) throw new InvalidDataException("agy 会话列表重复返回同一页");
        } while (cursor.Length != 0);
        return SessionList;
    }

    internal async Task<string> CreateAsync(string cwd, CancellationToken Cancellation)
    {
        var Result = await Rpc.RequestAsync("session/new", new { cwd, mcpServers = Array.Empty<object>() }, Cancellation, SetupTimeout);
        string id = Result.RequiredText("sessionId");
        await Rpc.CloseInputAndWaitAsync(SetupTimeout);
        NewDirectoryDict[id] = cwd;
        return id;
    }

    private async Task<JsonElement> LoadAsync(string sessionId, string cwd, CancellationToken Cancellation)
    {
        var Result = await Rpc.RequestAsync("session/load", new { sessionId, cwd, mcpServers = Array.Empty<object>() }, Cancellation, SetupTimeout);
        if (Result.Text("sessionId") is { Length: > 0 } actual && actual != sessionId) throw new InvalidDataException("agy 返回了其他会话 ID");
        return Result;
    }

    internal async Task<List<WorkbenchTranscriptItem>> HistoryAsync(string seatId, string sessionId, string cwd, CancellationToken Cancellation)
    {
        var Stream = new CursorWorkbenchAcpStream(seatId, sessionId, DateTimeOffset.UtcNow);
        using var Events = Rpc.Subscribe(Message => Message.Method == "session/update" && Message.Params.Text("sessionId") == sessionId);
        await LoadAsync(sessionId, cwd, Cancellation);
        while (Events.Reader.TryRead(out var Message)) await Stream.ReadUpdateAsync(Message.Params.Field("update"));
        await Stream.FinishChunkAsync();
        return Stream.HistoryList;
    }

    internal async Task<eWorkbenchCommandState> PromptAsync(string sessionId, string cwd, IReadOnlyList<object> ContentList,
        string model, string thinking, Func<Task> Started, Func<JsonRpcStdioClient.Message, Task> ReadMessage,
        CancellationToken Cancellation, Func<JsonElement, Task>? ReadUsage = null)
    {
        var Session = (await SessionsAsync(Cancellation)).SingleOrDefault(Item => Item.Id == sessionId);
        string nativeCwd = Session?.Cwd ?? NewDirectoryDict.GetValueOrDefault(sessionId)
            ?? throw new InvalidOperationException("agy 找不到指定会话 ID " + sessionId);
        if (cwd.Length == 0 || nativeCwd.Length == 0 || !ManagerPaths.Same(cwd, nativeCwd)) throw new InvalidOperationException("agy 会话目录与目标工作区不符 " + sessionId);
        var Config = await LoadAsync(sessionId, cwd, Cancellation);
        if (model.Length != 0 && model != Config.Field("models").Text("currentModelId"))
            await Rpc.RequestAsync("session/set_model", new { sessionId, modelId = model }, Cancellation, SetupTimeout);
        if (thinking.Length != 0)
        {
            var Option = Config.Field("configOptions").Elements().FirstOrDefault(Item => Item.Text("category") == "thought_level" || Item.Text("id") == "effort");
            if (!Option.Has("id")) throw new InvalidOperationException("当前 agy 模型没有提供思考档位 请使用默认档位");
            if (Option.Text("currentValue") != thinking)
                await Rpc.RequestAsync("session/set_config_option", new { sessionId, configId = Option.RequiredText("id"), value = thinking }, Cancellation, SetupTimeout);
        }
        using var Events = Rpc.Subscribe(Message => Message.Params.Text("sessionId") == sessionId);
        await Started();
        Cancellation.ThrowIfCancellationRequested();
        using var Lifetime = new CancellationTokenSource();
        var Prompt = Rpc.RequestAsync("session/prompt", new { sessionId, prompt = ContentList }, Lifetime.Token);
        async Task PumpAsync()
        {
            await foreach (var Message in Events.Reader.ReadAllAsync(Cancellation)) await ReadMessage(Message);
        }
        var Pump = PumpAsync();
        try
        {
            if (await Task.WhenAny(Prompt, Pump).WaitAsync(Cancellation) == Pump) await Pump;
            var Result = await Prompt.WaitAsync(Cancellation);
            NewDirectoryDict.TryRemove(sessionId, out _);
            Events.Dispose();
            await Pump;
            if (ReadUsage is not null) await ReadUsage(Result).ConfigureAwait(false);
            return Result.RequiredText("stopReason") switch
            {
                "end_turn" => eWorkbenchCommandState.Completed,
                "cancelled" => eWorkbenchCommandState.Cancelled,
                var reason => throw new InvalidDataException("agy 轮次结束 " + reason)
            };
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
            using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await Rpc.NotifyAsync("session/cancel", new { sessionId }, Deadline.Token);
                if ((await Prompt.WaitAsync(Deadline.Token)).Text("stopReason") == "cancelled") return eWorkbenchCommandState.Cancelled;
            }
            catch (Exception Error) { throw new CliTurnDeliveryException("agy 取消后未取得原轮次终态", Error); }
            throw new CliTurnDeliveryException("agy 取消与轮次完成同时发生 请核对原会话", new OperationCanceledException());
        }
        catch (Exception Error) { throw new CliTurnDeliveryException("agy 已发送请求 结果待核对 " + sessionId, Error); }
        finally { Events.Dispose(); Lifetime.Cancel(); }
    }

    internal CursorWorkbenchAcpStream Stream(CliWorkbenchTurn Turn, CliWorkbenchTurns Turns) => new(Turn, Turns, Rpc);

    internal async Task<string> RunTextAsync(string id, string cwd, string text, CancellationToken Cancellation)
    {
        var Output = new System.Text.StringBuilder();
        var eState = await PromptAsync(id, cwd, [new { type = "text", text }], "", "", () => Task.CompletedTask, async Message =>
        {
            if (Message.Method == "session/request_permission")
                await Rpc.RespondAsync(Message.Id, CursorWorkbenchAcpStream.CancelledPermission, Cancellation);
            else if (Message.Id.ValueKind != JsonValueKind.Undefined)
                await Rpc.RejectAsync(Message.Id, -32601, "Unsupported ACP client request", Cancellation);
            else if (Message.Params.Field("update") is var Update && Update.Text("sessionUpdate") == "agent_message_chunk")
                Output.Append(Update.Field("content").Text("text"));
        }, Cancellation);
        if (eState != eWorkbenchCommandState.Completed) throw new IOException("agy 执行未完成 " + eState);
        return Output.ToString();
    }
}
