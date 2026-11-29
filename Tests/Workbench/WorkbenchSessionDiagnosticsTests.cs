using CodexInstanceManager;
using CodexInstanceManager.Workbench;
using System.Text.Json;

internal static partial class WorkbenchTests
{
    private static void TestSessionDiagnostics(string Root, Action<bool, string> Check)
    {
        string path = Path.Combine(Root, "session-diagnostics.sqlite");
        var Now = DateTimeOffset.UtcNow;
        using var Store = new WorkbenchSessionStore(path);
        foreach (string id in new[] { "a", "b" })
        {
            Store.SaveWorkspace(new(id, "测试 " + id, Root, false, null, Now, Now));
            Store.SaveGroup(new("group-" + id, id, eWorkbenchGroupKind.Single, "同名会话", null, false, Now, Now));
            Store.SaveSeat(new("seat-" + id, "group-" + id, id, eWorkbenchProviderKind.Codex, "primary",
                "native-" + id, "原生标题", "", "", eWorkbenchSeatOwner.External, null, false, 0, Now, Now));
        }

        AddTool("syntax", "commandExecution", "ParserError");
        AddTool("missing-command", "commandExecution", "CommandNotFoundException");
        AddTool("hidden-error", "commandExecution", "git.exe", "-ErrorAction SilentlyContinue");
        AddTool("c2c", "codex_with_chatgpt_codex_with_chatgpt_x20.workspace_info", "Mcp error: -32603: Internal error");
        AddTool("dsh", "agent_sessions", "DSH 本机服务尚未启动 请确认管理器正在运行 保留 request_id 重试");
        string response = JsonSerializer.Serialize(new { error = "DSH 本机服务尚未启动", error_kind = "dependency_unavailable" });
        AddTool("structured-dsh", "agent_sessions", JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = response } } }));
        AddTool("ag-command", "runCommand", JsonSerializer.Serialize(new { full = "Command output:\r\n" + response }), """{"exitCode":1}""");
        AddTool("success", "commandExecution", "done", Failed: false);
        Store.SaveReceipt(new("product-request", "seat-a", "turn", eWorkbenchCommandState.Failed, "供应商回执与发起请求不匹配", 1, Now));
        Store.SaveReceipt(new("unconfirmed-request", "seat-a", "turn", eWorkbenchCommandState.DeliveryUnknown, "观察超时", 2, Now));

        var Report = WorkbenchSessionDiagnostics.Read("同名会话", "测试 a", path);
        var FailureDict = Report.Failures.ToDictionary(Item => Item.ItemId);
        Check(Report.ToolCount == 8 && Report.FailureCount == 7 && Report.SessionTitle == "同名会话", "诊断按项目标题读取工具记录");
        Check(FailureDict["syntax"].Diagnosis.Category == eWorkbenchDiagnosisCategory.AgentCommand, "诊断区分 AI 命令语法错误");
        Check(FailureDict["missing-command"].Diagnosis.Category == eWorkbenchDiagnosisCategory.ShellEnvironment, "诊断区分未找到命令");
        Check(FailureDict["hidden-error"].Diagnosis.Category == eWorkbenchDiagnosisCategory.Unknown, "诊断保留被静默的失败");
        Check(FailureDict["c2c"].Diagnosis.Category == eWorkbenchDiagnosisCategory.ExternalService, "诊断区分独立连接器内部错误");
        Check(FailureDict["dsh"].Diagnosis is { Category: eWorkbenchDiagnosisCategory.DependencyUnavailable, ProductNote: not null }, "诊断区分 DSH 离线和产品提示");
        Check(FailureDict["structured-dsh"].Diagnosis.Category == eWorkbenchDiagnosisCategory.DependencyUnavailable &&
            FailureDict["structured-dsh"].Diagnosis.ProductNote is null, "诊断跟随新的 MCP 错误分类");
        Check(FailureDict["ag-command"].Diagnosis.Category == eWorkbenchDiagnosisCategory.DependencyUnavailable &&
            FailureDict["ag-command"].Diagnosis.Evidence.Contains("退出码 1"), "诊断提取 Antigravity 包装后的 CLI 错误和退出码");
        Check(Report.RequestIssues.Count == 2 && Report.RequestIssues[0].Diagnosis.Category == eWorkbenchDiagnosisCategory.Product &&
            Report.RequestIssues[1].Diagnosis.Category == eWorkbenchDiagnosisCategory.Unknown, "诊断区分回执错误和送达待确认");
        Check(WorkbenchSessionDiagnostics.Read("native-a", DatabasePath: path).SeatId == "seat-a" &&
            WorkbenchSessionDiagnostics.Read("seat-b", DatabasePath: path).ToolCount == 0, "诊断支持原生和席位 ID 以及没有工具记录的会话");
        Check(Store.FindReceipt("seat-a", "unconfirmed-request")?.State == eWorkbenchCommandState.DeliveryUnknown, "诊断保留原回执");

        string ambiguity = "";
        try { WorkbenchSessionDiagnostics.Read("同名会话", DatabasePath: path); }
        catch (InvalidOperationException Error) { ambiguity = Error.Message; }
        Check(ambiguity.Contains("seat-a") && ambiguity.Contains("seat-b"), "重名时提示候选席位 ID");

        Store.SaveSeat(Store.FindSeat("seat-b")! with { ExternalSessionId = "native-a" });
        ambiguity = "";
        try { WorkbenchSessionDiagnostics.Read("native-a", DatabasePath: path); }
        catch (InvalidOperationException Error) { ambiguity = Error.Message; }
        Check(ambiguity.Contains("seat-a") && ambiguity.Contains("seat-b"), "同一原生会话被多个席位引用时要求消歧");
        Check(WorkbenchSessionDiagnostics.Read("native-a", "测试 a", path).SeatId == "seat-a", "原生会话 ID 可用工作区消歧");
        Store.SaveDeliveryUnknownLock(new(eWorkbenchProviderKind.Codex, "primary", "native-a", "lock-a", "seat-a", "", Now));
        Store.SaveDeliveryUnknownLock(new(eWorkbenchProviderKind.Codex, "primary", "native-b", "old-lock", "seat-b", "", Now));
        Store.SaveDeliveryUnknownLock(new(eWorkbenchProviderKind.Codex, "second", "native-a", "other-instance", "seat-b", "", Now));
        var Shared = WorkbenchSessionDiagnostics.Read("seat-b", DatabasePath: path);
        Check(Shared.RequestIssues.Count == 0 && Shared.DeliveryLocks.Single() is { OriginSeatId: "seat-a", ClientRequestId: "lock-a" },
            "诊断查共享原生会话的持久锁并排除已换绑来源的旧会话和其他实例");

        var Call = AgentCli.Parse(["session-doctor", "--session", "同名会话", "--project", "测试 a"]);
        Check(Call.Command == "session-doctor" && Call.Arguments.GetProperty("project").GetString() == "测试 a", "CLI 解析会话诊断命令");

        void AddTool(string Id, string Name, string Output, string Input = "", bool Failed = true)
        {
            var eStatus = Failed ? eWorkbenchItemStatus.Failed : eWorkbenchItemStatus.Completed;
            Store.UpsertItem(new(Id, "seat-a", "turn", eWorkbenchItemKind.ToolCall, eStatus,
                Name, new(Id, Name, Input, Output, Failed), null, 0, Now));
        }
    }
}
