using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static class ToolDispatchTests
{
    public static async Task<int> RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "MmToolDispatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int assertions = 0;
        void Check(bool Passed, string Message)
        {
            if (!Passed) throw new InvalidOperationException("TOOL DISPATCH TEST FAILED " + Message);
            assertions++;
        }

        try
        {
            await VerifyMcpProtocolAsync(Check);
            await VerifyMcpFailuresAsync(Check);
            await VerifyDshParametersAsync(root, Check);
            VerifyNativeToolStatus(Check);
            await VerifyChildPathAsync(root, Check);
            Console.WriteLine($"PASS tool-dispatch {assertions} assertions");
            return 0;
        }
        finally
        {
            if (!ManagerPaths.IsUnder(root, Path.GetTempPath())) throw new IOException("测试清理路径越界");
            Directory.Delete(root, true);
            if (Directory.Exists(root)) throw new IOException("测试临时目录未清理 " + root);
        }
    }

    #region MCP
    private static async Task VerifyMcpProtocolAsync(Action<bool, string> Check)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var Pipe = CreatePipe(out string pipeName);
        var ResponseTask = RespondAsync(Pipe, new { result = new { received = true } }, Deadline.Token);
        var ResponseList = await RunMcpAsync("""
            {oops}
            []
            {"jsonrpc":"2.0","id":1,"method":"missing"}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"not_listed"}}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"agent_instances","arguments":null}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"agent_instances"}}
            {"jsonrpc":"2.0","id":5,"method":"ping"}
            """ + "\n", pipeName, Deadline.Token);
        var Routed = await ResponseTask;
        int[] ExpectedCodeList = [-32700, -32600, -32601, -32602, -32602];
        Check(ResponseList.Count == 7, "坏帧后仍处理后续请求并忽略通知");
        for (int index = 0; index < ExpectedCodeList.Length; index++)
            Check(ResponseList[index].GetProperty("error").GetProperty("code").GetInt32() == ExpectedCodeList[index], "JSON-RPC 保留对应错误码");
        Check(ResponseList[0].GetProperty("id").ValueKind == JsonValueKind.Null && ResponseList[3].GetProperty("id").GetInt32() == 2,
            "错误响应保留有效 ID");
        Check(Routed.GetProperty("Command").GetString() == "agent_instances" &&
            !Routed.GetProperty("Arguments").EnumerateObject().Any() && ResponseList[5].GetProperty("result").GetProperty("isError").ValueKind == JsonValueKind.False,
            "未传 arguments 的工具按空对象调度");
        Check(ResponseList[6].GetProperty("id").GetInt32() == 5, "非法消息与合法工具调用后仍能 ping");
    }

    private static async Task VerifyMcpFailuresAsync(Action<bool, string> Check)
    {
        var Offline = await SimulateToolAsync("agent_sessions", new { error = "DSH 服务尚未启动", error_kind = "dependency_unavailable" });
        Check(Kind(Offline) == "dependency_unavailable" && !Offline.TryGetProperty("next_action", out _), "依赖错误保留类型和原文");
        var LegacyQuery = await SimulateToolAsync("agent_sessions", new { error = "查询超时", error_kind = "delivery_uncertain" });
        Check(Kind(LegacyQuery) == "query_failed" && !LegacyQuery.TryGetProperty("next_action", out _), "兼容旧服务的查询错误分类");
        var Rejected = await SimulateToolAsync("agent_start", new { error = "调用方不匹配", error_kind = "rejected" });
        Check(Kind(Rejected) == "rejected" && !Rejected.TryGetProperty("next_action", out _), "已拒绝的派发不带不明投递提示");
        var Uncertain = await SimulateToolAsync("agent_start", new { error = "回执超时", error_kind = "delivery_uncertain" });
        Check(Kind(Uncertain) == "delivery_uncertain" && Uncertain.GetProperty("next_action").GetString()!.Contains("原 request_id"),
            "投递不明才提示沿用派发请求标识");
        var Large = await SimulateToolAsync("agent_start", new { error = "超出容量", error_kind = "response_too_large" });
        Check(Kind(Large) == "response_too_large" && Large.GetProperty("operation_completed").GetBoolean(), "超大响应保留操作完成状态");
        var BrokenRead = await SimulateToolAsync("agent_sessions", null);
        var BrokenWrite = await SimulateToolAsync("agent_start", null);
        Check(Kind(BrokenRead) == "query_failed" && !BrokenRead.TryGetProperty("next_action", out _), "管理器已接收的查询断流归为查询失败");
        Check(Kind(BrokenWrite) == "delivery_uncertain" && BrokenWrite.GetProperty("next_action").GetString()!.Contains("request_id"),
            "派发在管道断流后保留待确认");

        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ResponseList = await RunMcpAsync("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"agent_instances","_meta":{"threadId":"other"}}}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"agent_sessions","arguments":{}}}
            """ + "\n", "MmToolDispatch-Absent-" + Guid.NewGuid().ToString("N"), Deadline.Token);
        var InvalidCaller = ReadError(ResponseList[0]);
        var Unavailable = ReadError(ResponseList[1]);
        Check(Kind(InvalidCaller) == "invalid_caller" && !InvalidCaller.GetProperty("operation_completed").GetBoolean(), "归属不一致在本地拒绝");
        Check(Kind(Unavailable) == "manager_unavailable" && !Unavailable.GetProperty("operation_completed").GetBoolean(), "管理器未连接时工具未提交");
    }

    private static async Task<JsonElement> SimulateToolAsync(string Name, object? Result)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var Pipe = CreatePipe(out string pipeName);
        var ResponseTask = RespondAsync(Pipe, Result, Deadline.Token);
        string input = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = Name, arguments = new { } } });
        var ResponseList = await RunMcpAsync(input + "\n", pipeName, Deadline.Token);
        await ResponseTask;
        return ReadError(ResponseList.Single());
    }

    private static string Kind(JsonElement Error) => Error.GetProperty("error_kind").GetString()!;

    private static JsonElement ReadError(JsonElement Reply)
    {
        var Result = Reply.GetProperty("result");
        if (!Result.GetProperty("isError").GetBoolean()) throw new InvalidDataException("预期工具失败");
        using var Error = JsonDocument.Parse(Result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return Error.RootElement.Clone();
    }

    private static NamedPipeServerStream CreatePipe(out string Name)
    {
        Name = "MmToolDispatch-" + Guid.NewGuid().ToString("N");
        return new(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private static async Task<JsonElement> RespondAsync(NamedPipeServerStream Pipe, object? Response, CancellationToken Cancellation)
    {
        using (Pipe)
        {
            await Pipe.WaitForConnectionAsync(Cancellation);
            var Request = await RelayWire.ReadAsync(Pipe, RelayLimits.MaxFrameBytes, Cancellation);
            if (Response is not null) await RelayWire.WriteAsync(Pipe, Response, RelayLimits.MaxFrameBytes, Cancellation);
            return Request;
        }
    }

    private static async Task<List<JsonElement>> RunMcpAsync(string InputLines, string PipeName, CancellationToken Cancellation)
    {
        using var Input = new MemoryStream(Encoding.UTF8.GetBytes(InputLines));
        using var Output = new MemoryStream();
        await RelayMcp.RunAsync("primary", Input, Output, Cancellation, PipeName, BoundThreadId: "fixture-thread");
        return Encoding.UTF8.GetString(Output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(Line => JsonSerializer.Deserialize<JsonElement>(Line)).ToList();
    }
    #endregion

    #region Target validation and tool state
    private static async Task VerifyDshParametersAsync(string Root, Action<bool, string> Check)
    {
        var Settings = new ManagerSettings { Dsh = new() { HomePath = Root, ServerUrl = "http://example.invalid" } };
        foreach (var Arguments in new[] { JsonSerializer.SerializeToElement(new { offset = -1 }), JsonSerializer.SerializeToElement(new { offset = "x" }) })
        {
            try { await DshCli.QueryAsync("sessions", Settings.Dsh, Arguments, CancellationToken.None); }
            catch (ArgumentOutOfRangeException Error) { Check(Error.ParamName == "offset", "DSH 会话查询先校验 offset"); continue; }
            throw new InvalidOperationException("DSH 接受了无效 offset");
        }
        foreach (string command in new[] { "dsh-create", "dsh-rename", "dsh-reply" })
        {
            var Call = AgentCli.Parse([command]);
            try { await DshCli.ExecuteAsync(Call, Settings, CancellationToken.None); }
            catch (InvalidOperationException Error) when (Error.Message.StartsWith("缺少 --", StringComparison.Ordinal))
            {
                Check(true, "DSH 写入和回复调用先校验本地参数");
                continue;
            }
            throw new InvalidOperationException("DSH 命令未先校验必填项");
        }
    }

    private static void VerifyNativeToolStatus(Action<bool, string> Check)
    {
        var Assembly = typeof(CodexWorkbenchProvider).Assembly;
        var Codex = Assembly.GetType("CodexInstanceManager.Workbench.CodexWorkbenchStream")!.GetMethod("ReadItem")!;
        var Ag = Assembly.GetType("CodexInstanceManager.Workbench.AntigravityWorkbenchHistory")!.GetMethod("Items")!;
        var Now = DateTimeOffset.UtcNow;
        foreach (var (Status, ExitCode, eExpected) in new[]
        {
            ("declined", -1, eWorkbenchItemStatus.Cancelled), ("interrupted", 130, eWorkbenchItemStatus.Cancelled),
            ("cancelled", 1, eWorkbenchItemStatus.Cancelled), ("completed", 1, eWorkbenchItemStatus.Failed),
            ("completed", 0, eWorkbenchItemStatus.Completed)
        })
        {
            var Payload = JsonSerializer.SerializeToElement(new { type = "commandExecution", id = "command", status = Status, exitCode = ExitCode });
            var Item = (WorkbenchTranscriptItem)Codex.Invoke(null, [Payload, "seat", "turn", true, Now])!;
            Check(Item.Status == eExpected && Item.Tool!.IsError == (eExpected == eWorkbenchItemStatus.Failed), "Codex 原生命令状态 " + Status);
            using var Details = JsonDocument.Parse(Item.Tool!.InputJson);
            Check(Details.RootElement.GetProperty("exitCode").GetInt32() == ExitCode, "Codex 原生命令退出码 " + Status);
        }
        var Mcp = JsonSerializer.SerializeToElement(new { type = "mcpToolCall", id = "mcp", status = "completed", result = new { isError = true } });
        var McpItem = (WorkbenchTranscriptItem)Codex.Invoke(null, [Mcp, "seat", "turn", true, Now])!;
        Check(McpItem.Status == eWorkbenchItemStatus.Failed && McpItem.Tool!.IsError, "兼容 MCP 在结果对象内携带错误");

        foreach (string status in new[] { "CORTEX_STEP_STATUS_CANCELED", "CORTEX_STEP_STATUS_CANCELLED", "CORTEX_STEP_STATUS_DONE" })
        {
            var Step = JsonSerializer.SerializeToElement(new { type = "CORTEX_STEP_TYPE_RUN_COMMAND", status, runCommand = new { exitCode = 1 } });
            var Item = ((IEnumerable<WorkbenchTranscriptItem>)Ag.Invoke(null, [Step, 0, "seat", "turn"])!).Single();
            bool failed = status.EndsWith("_DONE", StringComparison.Ordinal);
            Check(Item.Status == (failed ? eWorkbenchItemStatus.Failed : eWorkbenchItemStatus.Cancelled) &&
                Item.Tool!.IsError == failed, "Antigravity 原生命令状态 " + status);
        }
    }
    #endregion

    #region Child process
    private static async Task VerifyChildPathAsync(string Root, Action<bool, string> Check)
    {
        string inherited = Directory.CreateDirectory(Path.Combine(Root, "inherited")).FullName;
        string gitDir = Directory.CreateDirectory(Path.Combine(Root, "git-installation")).FullName;
        string codexDir = Directory.CreateDirectory(Path.Combine(Root, "codex-installation")).FullName;
        string git = Path.Combine(gitDir, "git.exe");
        File.WriteAllText(git, "");
        File.WriteAllText(Path.Combine(codexDir, "rg.exe"), "");
        var BuildPath = typeof(CodexWorkbenchProvider).GetMethod("BuildWindowsToolPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        string PathFor(string Value) => (string)BuildPath.Invoke(null, [Value, codexDir, git])!;
        string expanded = PathFor(inherited);
        Check(expanded.Split(Path.PathSeparator).SequenceEqual(new[] { inherited, gitDir, codexDir }), "只在子进程 PATH 末尾补齐工具");
        File.WriteAllText(Path.Combine(inherited, "git.cmd"), "");
        Check(PathFor(inherited).Split(Path.PathSeparator).SequenceEqual(new[] { inherited, codexDir }), "保留用户原有 Git 命令");
        Check(PathFor(expanded) == expanded, "重复构造 PATH 不重复加入目录");
        string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var Info = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "Get-Command git,rg -CommandType Application | ForEach-Object Name" })
            Info.ArgumentList.Add(argument);
        Info.Environment["PATH"] = expanded;
        using var Child = Process.Start(Info)!;
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string output = await Child.StandardOutput.ReadToEndAsync(Deadline.Token);
        await Child.WaitForExitAsync(Deadline.Token);
        Check(Child.ExitCode == 0 && output.Contains("git.exe") && output.Contains("rg.exe"), "隔离 PowerShell 子进程解析两条命令");
    }
    #endregion
}
