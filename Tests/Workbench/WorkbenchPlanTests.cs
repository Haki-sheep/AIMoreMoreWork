using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestPlanToolsAsync(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "plan-tools")).FullName;
        using var Claude = new ReviewProvider(root, eWorkbenchProviderKind.Claude, "claude");
        using var Dsh = new ReviewProvider(root, eWorkbenchProviderKind.Dsh, "dsh");
        Claude.ToolEventList.Add((new("create", "TaskCreate", """{"subject":"Check API"}""", "Task #1 created successfully: Check API", false), eWorkbenchItemStatus.Completed));
        Claude.ToolEventList.Add((new("update", "TaskUpdate", """{"taskId":"1","status":"in_progress"}""", "Updated task #1 status", false), eWorkbenchItemStatus.Completed));
        Claude.ToolEventList.Add((new("failed", "TaskUpdate", """{"taskId":"1","status":"completed"}""", "denied", true), eWorkbenchItemStatus.Failed));
        Dsh.ToolEventList.Add((new("todo", "write_todos", """{"todos":[{"content":"Review inputs","status":"pending"}]}""", "ok", false), eWorkbenchItemStatus.Completed));
        using var Store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Claude, Dsh], () => new ManagerSettings());
        var Now = DateTimeOffset.UtcNow;
        Store.SaveWorkspace(new("plan-ws", "Fixture", root, false, null, Now, Now));
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        string claudeId = await RunSeatAsync("claude");
        string dshId = await RunSeatAsync("dsh");

        Check(Store.ReadPlan(claudeId)?.Steps.Single() is { Text: "Check API", Status: "in_progress" } &&
            Store.ListEventsAfter(claudeId, 0).Count(Event => Event.EventType == WorkbenchEventTypes.PlanUpdated) == 2,
            "successful Claude TaskCreate and TaskUpdate advance the same plan step while failures are ignored");
        Check(Store.ReadPlan(dshId)?.Steps.Single() is { Text: "Review inputs", Status: "pending" } &&
            Store.ReadPlan(claudeId)?.Steps.Single().Text == "Check API", "structured todo tools update only their own seat plan");
        var Instructions = typeof(WorkbenchSendRequest).GetProperty("AgentInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check(((string)Instructions.GetValue(Dsh.LastRequest)!).Contains("结构化计划工具") &&
            !((string)Instructions.GetValue(Claude.LastRequest)!).Contains("结构化计划工具"),
            "non-Codex adapters receive plan guidance only for an explicit request");

        var Assembly = typeof(CodexWorkbenchProvider).Assembly;
        var TurnType = Assembly.GetType("CodexInstanceManager.Workbench.CliWorkbenchTurn", true)!;
        var PlanList = new List<WorkbenchProviderEvent>();
        using var Lifetime = new CancellationTokenSource();
        var Turn = Activator.CreateInstance(TurnType, new WorkbenchSendRequest("acp-seat", "acp-turn", "", "", "", root), "acp-session",
            (Func<WorkbenchProviderEvent, Task>)(Event => { PlanList.Add(Event); return Task.CompletedTask; }), Lifetime)!;
        var StreamType = Assembly.GetType("CodexInstanceManager.Workbench.CursorWorkbenchAcpStream", true)!;
        var AcpStream = Activator.CreateInstance(StreamType, Turn, null, null)!;
        using var Update = JsonDocument.Parse("""{"sessionUpdate":"plan","entries":[{"content":"Validate ACP","priority":"high","status":"in_progress"}]}""");
        await (Task)StreamType.GetMethod("ReadUpdateAsync")!.Invoke(AcpStream, [Update.RootElement])!;
        Check(PlanList.Single().Payload is WorkbenchPlan AcpPlan && AcpPlan.Steps.Single() is { Text: "Validate ACP", Status: "in_progress" },
            "the shared Cursor and Antigravity ACP stream maps native structured plan notifications");

        async Task<string> RunSeatAsync(string Provider)
        {
            var Result = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "plan-ws", provider = Provider, instanceId = Provider }, HttpStatusCode.Created);
            string id = Result.GetProperty("seat").GetProperty("id").GetString()!;
            string prompt = Provider == "dsh" ? "请用计划卡检查输入" : "Summarize the work";
            await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{id}/messages",
                new { clientRequestId = "plan", prompt }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, id, "plan");
            return id;
        }
    }
}
