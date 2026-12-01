using System.Reflection;
using System.Text;
using System.Text.Json;
using CodexInstanceManager;
using Microsoft.Data.Sqlite;

internal static class AgentManagementTests
{
    private static int Count;

    #region Entry
    public static void Run() => Task.Run(VerifyAsync).GetAwaiter().GetResult();

    public static void RunDefaults() => Task.Run(VerifyDefaultBudgetsAsync).GetAwaiter().GetResult();

    public static int LiveProbe()
    {
        var Instance = SettingsStore.Load().InstanceList.Single(Item => Item.IsPrimary);
        var Catalog = new AgentCatalog();
        var ProjectList = Catalog.ProjectsAsync(Instance, CancellationToken.None).GetAwaiter().GetResult();
        var Project = ProjectList.Single(Item => Item.Name == "MmCodexMgr");
        var SessionList = Catalog.Sessions(Instance, Project, null, 0);
        Require(SessionList.Any(Item => Item.Id == Environment.GetEnvironmentVariable("CODEX_THREAD_ID")), "read-only project lookup includes current renamed conversation via canonical cwd");
        var Current = Catalog.Session(Instance, Environment.GetEnvironmentVariable("CODEX_THREAD_ID")!);
        Require(Catalog.Sessions(Instance, Project, Current.Title, 0).Any(Item => Item.Id == Current.Id), "display name resolves to the actual session id");
        Console.WriteLine($"PASS agent catalog read-only live probe projects={ProjectList.Count} sessions={SessionList.Count}");
        return 0;
    }
    #endregion

    #region Verification
    private static async Task VerifyDefaultBudgetsAsync()
    {
        string Root = Path.Combine(Path.GetTempPath(), "CodexAgentDefaultsTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        try
        {
            var Settings = new ManagerSettings { InstanceList = new() { new() { Id = "main", Name = "主实例", HomePath = Path.Combine(Root, "main") } } };
            var Store = new RelayStore(Path.Combine(Root, "relay"));
            using var Coordinator = new RelayCoordinator(Store, new FakeBridge());
            var Service = new AgentManagementService(Store, Coordinator, new FakeCatalog(Root), Environment.ProcessPath!, () => Settings);
            string PipeName = "CodexAgentDefaultsTests-" + Guid.NewGuid().ToString("N");
            using var Host = new RelayHost(Coordinator, PipeName, Service);
            await VerifySubagentDefaultsAsync(Root, PipeName, Settings, Coordinator, Store);
            Console.WriteLine($"PASS agent defaults {Count} assertions");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Root, true);
        }
    }

    private static async Task VerifyAsync()
    {
        string Root = Path.Combine(Path.GetTempPath(), "CodexAgentTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        var Settings = new ManagerSettings { InstanceList = new() { new() { Id = "main", Name = "主实例", HomePath = Path.Combine(Root, "main") }, new() { Id = "second", Name = "第二实例", HomePath = Path.Combine(Root, "second") } } };
        Require(AgentManagementService.ResolveInstance(Settings, "实例1").Id == "main" && AgentManagementService.ResolveInstance(Settings, "2").Id == "second", "instance numbers use registered order");
        Settings.InstanceList.Add(new() { Id = "duplicate", Name = "第二实例" });
        await RejectAsync(() => Task.FromResult(AgentManagementService.ResolveInstance(Settings, "第二实例")), "ambiguous instance name does not pick first match");
        Settings.InstanceList.RemoveAt(2);
        var Store = new RelayStore(Path.Combine(Root, "relay"));
        var Bridge = new FakeBridge();
        var Catalog = new FakeCatalog(Root);
        using var Coordinator = new RelayCoordinator(Store, Bridge);
        var Service = new AgentManagementService(Store, Coordinator, Catalog, Environment.ProcessPath!, () => Settings);
        string PipeName = "CodexAgentTests-" + Guid.NewGuid().ToString("N");
        using var Host = new RelayHost(Coordinator, PipeName, Service);
        var Instances = await CliAsync(new[] { "instances" }, Root, PipeName, Settings);
        Require(Instances.GetArrayLength() == 2, "console CLI crosses real named pipe and returns registry");
        VerifyCallerEnvironment(Settings);
        await VerifyExternalParametersAsync(Root, PipeName, Settings);
        var Request = Start("mixed-same", "main", "session-a");
        var Same = await StartAsync(Request, Root, PipeName, Settings);
        string SameId = Same.GetProperty("task_id").GetString()!;
        var Cross = await StartAsync(Start("mixed-cross", "second", "session-b"), Root, PipeName, Settings);
        Require(Bridge.SentList.Count == 2 && Same.GetProperty("thread_id").GetString() == "session-a", "same-instance Session and cross-instance Agent run together");
        await StartAsync(Request, Root, PipeName, Settings);
        Require(Bridge.SentList.Count == 2, "same CLI request id does not resend");
        await RejectAsync(() => StartAsync(Start("over-same", "main", "session-c"), Root, PipeName, Settings), "same-instance concurrency cap enforced independently");
        await RejectAsync(() => StartAsync(Start("over-cross", "second", "session-d"), Root, PipeName, Settings), "cross-instance concurrency cap enforced independently");
        var RaisedSameRequest = Start("raised-same", "main", "session-c");
        RaisedSameRequest["session_max"] = 2;
        var RaisedSame = await StartAsync(RaisedSameRequest, Root, PipeName, Settings);
        var RaisedCrossRequest = Start("raised-cross", "second", "session-d");
        RaisedCrossRequest["cross_agent_max"] = 2;
        var RaisedCross = await StartAsync(RaisedCrossRequest, Root, PipeName, Settings);
        Require(Bridge.SentList.Count == 4 && RaisedSame.GetProperty("session_max").GetInt32() == 2 && RaisedCross.GetProperty("cross_agent_max").GetInt32() == 2, "root raises same-instance and cross-instance concurrency while earlier tasks retain limit one");
        int BeforeRejected = Store.Count();
        await RejectAsync(() => StartAsync(Start("lower-same", "main", "session-e"), Root, PipeName, Settings), "lower current same-instance limit blocks further dispatch without cancelling existing tasks");
        await RejectAsync(() => StartAsync(Start("lower-cross", "second", "session-e"), Root, PipeName, Settings), "lower current cross-instance limit blocks further dispatch without cancelling existing tasks");
        var NestedSameEscalation = Start("nested-same-escalation", "main", "session-e");
        NestedSameEscalation["session_max"] = 2;
        await RejectAsync(() => StartAsync(NestedSameEscalation, Root, PipeName, Settings, "session-a"), "root limit increase does not raise existing worker same-instance budget");
        var NestedCrossEscalation = Start("nested-cross-escalation", "second", "session-e");
        NestedCrossEscalation["cross_agent_max"] = 2;
        await RejectAsync(() => StartAsync(NestedCrossEscalation, Root, PipeName, Settings, "session-a"), "root limit increase does not raise existing worker cross-instance budget");
        Require(Store.Count() == BeforeRejected && Bridge.SentList.Count == 4, "rejected concurrency changes create no task or delivery");
        await Coordinator.CancelAsync(RaisedSame.GetProperty("task_id").GetString()!);
        await Coordinator.CancelAsync(RaisedCross.GetProperty("task_id").GetString()!);
        var Nested = await StartAsync(Start("nested", "main", "session-c"), Root, PipeName, Settings, "session-a");
        string NestedId = Nested.GetProperty("task_id").GetString()!;
        Require(Bridge.SentList.Last().Thread == "session-c" && Bridge.SentList.Last().Prompt.Contains("subagent_max=2"), "worker can delegate to another Session while retaining Subagent budget");
        await RejectAsync(() => StartAsync(Start("cycle", "main", "main-thread"), Root, PipeName, Settings, "session-c"), "descendant cannot form a wait cycle back to root");
        var Escalation = Start("escalate", "second", "session-d");
        Escalation["subagent_max"] = 3;
        await RejectAsync(() => StartAsync(Escalation, Root, PipeName, Settings, "session-c"), "descendant cannot raise inherited budget");
        await RejectAsync(() => Coordinator.ReportAsync("main", "session-a", SameId, "completed", "premature", new()), "parent cannot finish while its child is executing");
        await Coordinator.ReportAsync("main", "session-c", NestedId, "completed", "child evidence", new());
        await RejectAsync(() => Coordinator.ReportAsync("main", "session-a", SameId, "completed", "premature", new()), "child report still requires parent acceptance before forwarding to root");
        await Coordinator.ReviewAsync("main", "session-a", NestedId);
        await Coordinator.ReportAsync("main", "session-a", SameId, "completed", "integrated evidence", new());
        Require(Store.Get(SameId).State == eRelayState.Returned && Bridge.SentList.Last().Thread == "main-thread", "nested callback returns through immediate parents");
        await Coordinator.ReviewAsync("main", "main-thread", SameId);
        await Coordinator.CancelAsync(Cross.GetProperty("task_id").GetString()!);
        var NewRequest = Start("created", "second", null);
        NewRequest["create_title"] = "资源执行 子对话";
        NewRequest["model"] = "provider-model";
        NewRequest["thinking"] = "ultra";
        var New = await StartAsync(NewRequest, Root, PipeName, Settings);
        int SentBefore = Bridge.SentList.Count;
        await StartAsync(NewRequest, Root, PipeName, Settings);
        Require(Catalog.CreateCount == 1 && Bridge.SentList.Count == SentBefore && New.GetProperty("thread_id").GetString() == "created-thread", "new conversation receives prompt in creation and retry never creates or sends twice");
        Require(Catalog.LastCreateOptions == ("provider-model", "ultra") && New.GetProperty("thinking").GetString() == "ultra", "CLI forwards new Codex session options to the catalog and reports them");
        var Changed = new Dictionary<string, object>(NewRequest) { ["create_title"] = "another title" };
        await RejectAsync(() => StartAsync(Changed, Root, PipeName, Settings), "idempotency includes new conversation identity");
        var ChangedThinking = new Dictionary<string, object>(NewRequest) { ["thinking"] = "medium" };
        await RejectAsync(() => StartAsync(ChangedThinking, Root, PipeName, Settings), "same request ID rejects a different thinking level", "同一请求标识");
        var ChangedModel = new Dictionary<string, object>(NewRequest) { ["model"] = "other-provider-model" };
        await RejectAsync(() => StartAsync(ChangedModel, Root, PipeName, Settings), "same request ID rejects a different model", "同一请求标识");
        Require(Catalog.CreateCount == 1, "changing model options for a saved request does not create another session");
        await Coordinator.CancelAsync(New.GetProperty("task_id").GetString()!);
        Catalog.Busy = true;
        int BeforeBusy = Bridge.SentList.Count;
        await RejectAsync(() => StartAsync(Start("busy", "second", "session-b"), Root, PipeName, Settings), "busy conversation is not interrupted");
        Require(Bridge.SentList.Count == BeforeBusy, "busy check fails before delivery");
        Catalog.Busy = false;
        Catalog.Duplicate = true;
        await RejectAsync(() => StartAsync(Start("duplicate", "second", "duplicate"), Root, PipeName, Settings), "duplicate session names require explicit id");
        Catalog.Duplicate = false;
        var CancelRoot = await StartAsync(Start("cancel-tree", "main", "session-a"), Root, PipeName, Settings);
        var CancelChild = await StartAsync(Start("cancel-child", "second", "session-d"), Root, PipeName, Settings, "session-a");
        await Coordinator.CancelAsync(CancelRoot.GetProperty("task_id").GetString()!);
        string ChildId = CancelChild.GetProperty("task_id").GetString()!;
        Require(Store.Get(ChildId).State == eRelayState.Cancelled, "cancelling parent closes descendants without stopping models");
        await RejectAsync(() => Coordinator.ReportAsync("second", "session-d", ChildId, "completed", "late", new()), "cancelled descendant cannot wake parent later");
        Catalog.FailCreate = true;
        var UncertainRequest = Start("uncertain-create", "second", null);
        UncertainRequest["create_title"] = "创建结果待核对";
        await RejectAsync(() => StartAsync(UncertainRequest, Root, PipeName, Settings), "unconfirmed creation error remains visible");
        var UncertainRetry = await StartAsync(UncertainRequest, Root, PipeName, Settings);
        Require(Catalog.CreateCount == 2 && UncertainRetry.GetProperty("instruction").GetString()!.Contains("待核对"), "uncertain creation retry returns saved record and never creates again");
        string UncertainId = UncertainRetry.GetProperty("task_id").GetString()!;
        var Status = await CliAsync(new[] { "status", "--task-id", UncertainId }, Root, PipeName, Settings);
        Require(Status.GetProperty("state").GetString() == "派发待核对" && Status.GetProperty("worker").GetProperty("thread_id").GetString() == "", "CLI status exposes uncertainty and missing thread id without full task logs");
        await Coordinator.CancelAsync(UncertainId);
        Catalog.FailCreate = false;
        int ProjectCalls = Catalog.ProjectCalls;
        var LooseRequest = Start("loose-session", "second", "loose-session");
        LooseRequest.Remove("project");
        LooseRequest["model"] = "existing-session-model";
        LooseRequest["thinking"] = "none";
        var Loose = await StartAsync(LooseRequest, Root, PipeName, Settings);
        Require(Bridge.LastWorkerOptions == ("existing-session-model", "none"), "existing Codex session receives this request's model and explicit no-thinking option");
        Require(Loose.GetProperty("project_id").GetString() == "" && Loose.GetProperty("thread_id").GetString() == "loose-session" && Catalog.ProjectCalls == ProjectCalls && Catalog.LastSessionProject is null, "standalone session starts without querying projects or imposing project ownership");
        await Coordinator.CancelAsync(Loose.GetProperty("task_id").GetString()!);
        var LooseCreate = Start("loose-create", "second", null);
        LooseCreate.Remove("project");
        LooseCreate["create_title"] = "独立执行会话";
        LooseCreate["model"] = "";
        var CreatedLoose = await StartAsync(LooseCreate, Root, PipeName, Settings);
        Require(CreatedLoose.GetProperty("project_id").GetString() == "" && Catalog.LastCreateProject is null && Catalog.ProjectCalls == ProjectCalls, "standalone creation passes no project to the desktop catalog");
        await Coordinator.CancelAsync(CreatedLoose.GetProperty("task_id").GetString()!);
        Require(Catalog.LastCreateOptions == ("", ""), "an empty model leaves the host model and thinking at their defaults");
        int BeforeInvalidOptions = Store.Count();
        var InvalidThinking = Start("invalid-thinking", "second", "session-b");
        InvalidThinking["thinking"] = "High";
        await RejectAsync(() => StartAsync(InvalidThinking, Root, PipeName, Settings), "Codex thinking is a strict case-sensitive enum", "thinking 必须为");
        Require(Store.Count() == BeforeInvalidOptions, "invalid thinking creates no task or dispatch");
        var LooseSessions = await CliAsync(new[] { "sessions", "--instance", "second", "--session", "loose-session" }, Root, PipeName, Settings);
        Require(LooseSessions[0].GetProperty("Id").GetString() == "loose-session" && Catalog.ProjectCalls == ProjectCalls, "CLI lists standalone sessions without a project option");
        await VerifyCodexCwdAsync(Root, PipeName, Settings, Coordinator, Catalog);
        await VerifyProgressAndWaitAsync(Root, PipeName, Settings, Bridge, Store);
        await VerifyReviewModesAsync(Root, PipeName, Settings, Coordinator, Catalog, Bridge, Store);
        await VerifyReviewDefaultsAsync(Root, PipeName, Settings, Coordinator);
        await VerifyWorkerSelfDispatchRestrictionsAsync(Root, PipeName, Settings, Catalog, Bridge, Store);
        await VerifySubagentDefaultsAsync(Root, PipeName, Settings, Coordinator, Store);
        await VerifyCatalogAsync(Root);
        VerifyCliRelocation(Path.Combine(Root, "cli-relocation"));
        VerifyDshIntegration(Path.Combine(Root, "dsh-integration"));
        Console.WriteLine($"PASS agent management {Count} assertions; fixture={Root}");
    }

    private static void VerifyCallerEnvironment(ManagerSettings Settings)
    {
        var EnvironmentDict = new Dictionary<string, string>
        {
            ["CODEX_HOME"] = Settings.InstanceList[0].HomePath,
            ["CODEX_THREAD_ID"] = "codex-thread",
            ["ANTIGRAVITY_CONVERSATION_ID"] = "antigravity-thread"
        };
        Func<string, string?> ReadEnvironment = Name => EnvironmentDict.GetValueOrDefault(Name);

        (string InstanceId, string ThreadId) ResolveCliCaller(string? Selector = null, string? ThreadId = null)
        {
            var Identity = CallStatic<object>(typeof(AgentCli), "ResolveCaller", Settings, Selector, ThreadId, ReadEnvironment);
            var Type = Identity.GetType();
            return ((string)Type.GetProperty("InstanceId")!.GetValue(Identity)!, (string)Type.GetProperty("ThreadId")!.GetValue(Identity)!);
        }

        string ResolveMcpThread(string InstanceId, string? BoundThread = null, string? MetadataThread = null) =>
            CallStatic<string>(typeof(RelayMcp), "ResolveThreadId", InstanceId, BoundThread, MetadataThread, ReadEnvironment);

        Require(ResolveCliCaller() == ("antigravity", "antigravity-thread"),
            "Antigravity CLI binds the provider conversation even with inherited Codex environment");
        Require(ResolveCliCaller("main", "explicit") == ("main", "explicit"),
            "explicit CLI identity takes precedence over environment");
        Require(ResolveMcpThread("antigravity") == "antigravity-thread",
            "Antigravity MCP reads its provider session environment");
        EnvironmentDict.Remove("ANTIGRAVITY_CONVERSATION_ID");
        EnvironmentDict["CLAUDE_CODE_SESSION_ID"] = "claude-thread";
        Require(ResolveCliCaller() == ("claude", "claude-thread") && ResolveMcpThread("claude") == "claude-thread", "Claude CLI and MCP bind the native session environment");
        Require(ResolveMcpThread("claude", BoundThread: "bound") == "bound" && ResolveMcpThread("claude", MetadataThread: "metadata") == "metadata",
            "MCP binding and metadata take precedence over environment");
        EnvironmentDict.Remove("CLAUDE_CODE_SESSION_ID");
        Require(ResolveCliCaller() == ("main", "codex-thread") && ResolveMcpThread("main") == "codex-thread", "Codex CLI and MCP retain environment recognition");
    }

    private static async Task VerifyExternalParametersAsync(string Root, string PipeName, ManagerSettings Settings)
    {
        foreach (string External in new[] { "cursor", "claude", "dsh", "antigravity" })
        {
            var RequestDict = Start("external-limits-" + External, External, "session-b");
            RequestDict["project"] = (External == "dsh" ? "default" : null)!;
            RequestDict["thinking"] = "high";
            if (External != "cursor") RequestDict["cursor_cli_path"] = "";
            if (External is "dsh" or "antigravity") RequestDict["model"] = null!;
            var (Arguments, WarningList) = CallStatic<(JsonElement, List<string>)>(typeof(AgentManagementService), "NormalizeExternalStartArguments",
                JsonSerializer.SerializeToElement(RequestDict), External);
            Require(!Arguments.TryGetProperty("thinking", out _) && WarningList.Count == (External is "cursor" ? 2 : External == "antigravity" ? 4 : 3),
                "external options downgrade unsupported thinking and empty inapplicable values " + External);
            var Leaf = CallStatic<RelayAgentLimits>(typeof(AgentManagementService), "ReadExternalWorkerLimits", Arguments, External);
            Require(Leaf.SubagentMax == 0 && Leaf.SessionMax == 0 && Leaf.CrossAgentMax == 0, "omitted external worker limits default to zero " + External);
            RequestDict["worker_limits"] = new { cross_agent_max = 0 };
            Leaf = CallStatic<RelayAgentLimits>(typeof(AgentManagementService), "ReadExternalWorkerLimits", JsonSerializer.SerializeToElement(RequestDict), External);
            Require(Leaf.SubagentMax == 0 && Leaf.SessionMax == 0 && Leaf.CrossAgentMax == 0, "partial external worker limits default to zero " + External);
            RequestDict["worker_limits"] = new { cross_agent_max = 1 };
            await RejectAsync(() => StartAsync(RequestDict, Root, PipeName, Settings), "positive external leaf budget rejected before contacting provider", "worker_limits 必须全部为零");
        }
    }

    private static async Task VerifyProgressAndWaitAsync(string Root, string PipeName, ManagerSettings Settings, FakeBridge Bridge, RelayStore Store)
    {
        var TaskRecord = await StartAsync(Start("progress-and-wait", "main", "progress-worker"), Root, PipeName, Settings);
        string id = TaskRecord.GetProperty("task_id").GetString()!;
        string ProgressPath = Path.Combine(Root, "progress.json");
        File.WriteAllText(ProgressPath, JsonSerializer.Serialize(new
        {
            task_id = id, stage = "progress", now = "检查回调", done = new[] { "接线" }, left = new[] { "运行测试" }, files = new[] { "AgentCli.cs" }
        }));
        await CliAsync(["progress", "--json-file", ProgressPath], Root, PipeName, Settings, "progress-worker");
        var Status = await CliAsync(["status", "--task-id", id], Root, PipeName, Settings);
        Require(Status.GetProperty("now").GetString() == "检查回调" && Status.GetProperty("done")[0].GetString() == "接线" &&
            Status.GetProperty("left")[0].GetString() == "运行测试" && Status.GetProperty("files")[0].GetString() == "AgentCli.cs", "CLI progress survives IPC and status returns structured snapshot");
        Require(!CallStatic<bool>(typeof(AgentCli), "IsWaitReady", Status), "running task without outcome still waits");
        var ReturnGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Bridge.ReturnGate = ReturnGate;
        try
        {
            string ReportPath = Path.Combine(Root, "review-report.json");
            File.WriteAllText(ReportPath, JsonSerializer.Serialize(new
            {
                task_id = id, outcome = "completed", summary = "回调已核对", artifacts = Array.Empty<string>(), review = new { passed = true, feedback = "验收通过" }
            }));
            await CliAsync(["report", "--json-file", ReportPath], Root, PipeName, Settings, "progress-worker");
            Require(Store.Get(id).State == eRelayState.Returning, "result is durable while desktop notification is blocked");
            using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var Wait = await CliAsync(["wait", "--task-ids", id], Root, PipeName, Settings, Cancellation: Deadline.Token);
            Require(Wait.GetProperty("ready")[0].GetProperty("outcome").GetString() == "completed", "wait exits while desktop notification is still blocked");
            Status = await CliAsync(["status", "--task-id", id], Root, PipeName, Settings);
            Require(Status.GetProperty("review").GetProperty("passed").GetBoolean() && Status.GetProperty("review").GetProperty("feedback").GetString() == "验收通过",
                "CLI structured review survives outbox delivery and appears in status");
            await CliAsync(["accept", "--task-id", id], Root, PipeName, Settings);
        }
        finally
        {
            Bridge.ReturnGate = null;
            ReturnGate.SetResult();
        }
    }

    private static async Task VerifyReviewModesAsync(string Root, string PipeName, ManagerSettings Settings, RelayCoordinator Coordinator,
        FakeCatalog Catalog, FakeBridge Bridge, RelayStore Store)
    {
        var ModeList = new[]
        {
            (Mode: "caller_subagent", Before: "调用方开只读审核子代理", After: "调用方开只读审核子代理"),
            (Mode: "caller_direct", Before: "调用方直接核对结果与产物", After: "调用方直接核对结果与产物"),
            (Mode: "worker_self", Before: "执行侧独立自审", After: "核对执行侧审核摘要")
        };
        foreach (var Strategy in ModeList)
        {
            var Request = Start("review-mode-" + Strategy.Mode, "main", null);
            Request.Remove("session");
            Request["create_title"] = "验收策略 " + Strategy.Mode;
            Request["review_mode"] = Strategy.Mode;
            int createCount = Catalog.CreateCount;
            int taskCount = Store.Count();
            int deliveryCount = Bridge.SentList.Count;
            var Started = await StartAsync(Request, Root, PipeName, Settings);
            string id = Started.GetProperty("task_id").GetString()!;
            string workerThread = Started.GetProperty("thread_id").GetString()!;
            var Replay = await RelayTests.CallMcpAsync("main", "main-thread", "agent_start", Request, PipeName);
            string startInstruction = Started.GetProperty("instruction").GetString()!;
            Require(Started.GetProperty("review_mode").GetString() == Strategy.Mode && Replay.GetProperty("review_mode").GetString() == Strategy.Mode &&
                Replay.GetProperty("task_id").GetString() == id && startInstruction.Contains(Strategy.Before) && !startInstruction.Contains("review=passed"),
                "CLI and MCP start share the explicit review mode and replay its original task before approval");
            await VerifyReviewStatusAsync(id, Strategy.Mode, null, Root, PipeName, Settings);

            var Changed = new Dictionary<string, object>(Request)
            {
                ["review_mode"] = Strategy.Mode == "caller_subagent" ? "caller_direct" : "caller_subagent"
            };
            await RejectAsync(() => StartAsync(Changed, Root, PipeName, Settings), "CLI rejects a changed review mode under the same request_id", "review_mode");
            await RejectAsync(() => RelayTests.CallMcpAsync("main", "main-thread", "agent_start", Changed, PipeName),
                "MCP rejects a changed review mode under the same request_id", "review_mode");
            if (Strategy.Mode == "worker_self")
            {
                Changed.Remove("review_mode");
                await RejectAsync(() => StartAsync(Changed, Root, PipeName, Settings),
                    "removing explicit worker_self would change its mode to caller_direct for a read-only task", "review_mode");
            }
            Require(Store.Count() == taskCount + 1 && Catalog.CreateCount == createCount + 1 && Bridge.SentList.Count == deliveryCount &&
                Store.Get(id).ReviewMode == Strategy.Mode && Store.Get(id).State == eRelayState.Running,
                "replay and rejected mode changes create no new task, session or delivery");

            var Evidence = new RelayReviewReport(true, "核对工作区产物与验证输出");
            await Coordinator.ReportAsync("main", workerThread, id, "completed", "已记录执行结果", new(), Review: Evidence);
            await VerifyReviewStatusAsync(id, Strategy.Mode, Evidence, Root, PipeName, Settings);
            using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var Wait = await CliAsync(["wait", "--task-ids", id], Root, PipeName, Settings, Cancellation: Deadline.Token);
            var Ready = Wait.GetProperty("ready")[0];
            string waitInstruction = Ready.GetProperty("instruction").GetString()!;
            string notification = Bridge.SentList.Last().Prompt;
            bool selfReviewed = Strategy.Mode == "worker_self";
            Require(Ready.GetProperty("review_mode").GetString() == Strategy.Mode && waitInstruction.Contains(Strategy.After) &&
                waitInstruction.Contains("accept") && waitInstruction.Contains("review=passed") == selfReviewed,
                "wait provides the requested acceptance strategy and marks a passing worker-side review only for worker_self");
            Require(Bridge.SentList.Last().Thread == "main-thread" && notification.Contains(Strategy.After) &&
                notification.Contains("accept") && notification.Contains("review=passed") == selfReviewed,
                "desktop notification uses the same review strategy");
            await CliAsync(["accept", "--task-id", id], Root, PipeName, Settings);
        }
    }

    private static async Task VerifyReviewStatusAsync(string Id, string Mode, RelayReviewReport? Evidence, string Root, string PipeName, ManagerSettings Settings)
    {
        var CliStatus = await CliAsync(["status", "--task-id", Id], Root, PipeName, Settings);
        var McpStatus = await RelayTests.CallMcpAsync("main", "main-thread", "agent_task", new { task_id = Id }, PipeName);
        foreach (var Status in new[] { CliStatus, McpStatus })
        {
            var Review = Status.GetProperty("review");
            Require(Status.GetProperty("review_mode").GetString() == Mode &&
                (Evidence is null ? Review.ValueKind == JsonValueKind.Null
                    : Review.GetProperty("passed").GetBoolean() == Evidence.Passed && Review.GetProperty("feedback").GetString() == Evidence.Feedback),
                "agent_task and CLI status preserve mode and structured review evidence");
        }
    }

    private static async Task VerifyReviewDefaultsAsync(string Root, string PipeName, ManagerSettings Settings, RelayCoordinator Coordinator)
    {
        foreach (string access in new[] { "read_only", "write" })
        {
            string mode = access == "read_only" ? "caller_direct" : "caller_subagent";
            foreach (string form in new[] { "omitted", "null", "empty" })
            {
                var Request = Start("review-default-" + access + "-" + form, "main", "default-review-worker");
                if (access == "write") Request["workspace"] = new { access, write_paths = new[] { Path.Combine(Root, "review-fixture") } };
                if (form != "omitted") Request["review_mode"] = form == "null" ? null! : "";
                var Started = await StartAsync(Request, Root, PipeName, Settings);
                string id = Started.GetProperty("task_id").GetString()!;
                var Replay = await RelayTests.CallMcpAsync("main", "main-thread", "agent_start", Request, PipeName);
                Require(Started.GetProperty("review_mode").GetString() == mode && Replay.GetProperty("review_mode").GetString() == mode &&
                    Replay.GetProperty("task_id").GetString() == id, "omitted, null and empty review defaults follow workspace access in CLI and MCP");
                Request["review_mode"] = mode;
                var Explicit = await StartAsync(Request, Root, PipeName, Settings);
                Require(Explicit.GetProperty("task_id").GetString() == id, "the explicit effective default replays the same request");
                await VerifyReviewStatusAsync(id, mode, null, Root, PipeName, Settings);
                await Coordinator.CancelAsync(id);
            }
        }
    }

    private static async Task VerifyWorkerSelfDispatchRestrictionsAsync(string Root, string PipeName, ManagerSettings Settings, FakeCatalog Catalog,
        FakeBridge Bridge, RelayStore Store)
    {
        int createCount = Catalog.CreateCount;
        int taskCount = Store.Count();
        int deliveryCount = Bridge.SentList.Count;
        foreach (string target in new[] { "cursor", "claude", "dsh", "antigravity", "main" })
        {
            var Request = Start("invalid-worker-self-" + target, target, null);
            Request.Remove("session");
            Request.Remove("project");
            Request["create_title"] = "尚未创建的执行会话";
            Request["review_mode"] = "worker_self";
            if (target == "main") Request["worker_limits"] = new { subagent_max = 0, session_max = 0, cross_agent_max = 0 };
            await RejectAsync(() => StartAsync(Request, Root, PipeName, Settings),
                "worker_self requires a Codex worker with native subagent budget before creating a session", "worker_self");
            await RejectAsync(() => RelayTests.CallMcpAsync("main", "main-thread", "agent_start", Request, PipeName),
                "MCP worker_self validates the target and budget before dispatch", "worker_self");
        }
        Require(Catalog.CreateCount == createCount && Store.Count() == taskCount && Bridge.SentList.Count == deliveryCount,
            "unsupported worker_self creates no task or session and sends no delivery");
    }

    private static async Task VerifyCodexCwdAsync(string Root, string PipeName, ManagerSettings Settings, RelayCoordinator Coordinator, FakeCatalog Catalog)
    {
        var ProjectRequest = Start("cwd-project", "second", "project-worker");
        ProjectRequest.Remove("project");
        ProjectRequest["cwd"] = Root;
        var ProjectTask = await StartAsync(ProjectRequest, Root, PipeName, Settings);
        Require(ProjectTask.GetProperty("project_id").GetString() == "project" && Catalog.LastSessionProject?.Id == "project",
            "Codex cwd selects an existing registered project");
        await Coordinator.CancelAsync(ProjectTask.GetProperty("task_id").GetString()!);
        string RawCwd = Path.Combine(Root, "unregistered-directory");
        Directory.CreateDirectory(RawCwd);
        var DirectoryRequest = Start("cwd-standalone", "second", null);
        DirectoryRequest.Remove("project");
        DirectoryRequest["cwd"] = RawCwd;
        DirectoryRequest["create_title"] = "独立目录执行会话";
        DirectoryRequest["model"] = "provider-model";
        DirectoryRequest["thinking"] = "high";
        var DirectoryTask = await StartAsync(DirectoryRequest, Root, PipeName, Settings);
        Require(DirectoryTask.GetProperty("cwd").GetString() == RawCwd && DirectoryTask.GetProperty("project_id").GetString() == "" &&
            Catalog.LastCreateCwd == RawCwd && Catalog.LastCreateProject is null && Catalog.LastCreateOptions == ("provider-model", "high"),
            "Codex opens an unregistered cwd with the requested worker model and thinking");
        await Coordinator.CancelAsync(DirectoryTask.GetProperty("task_id").GetString()!);
    }

    private static async Task VerifySubagentDefaultsAsync(string Root, string PipeName, ManagerSettings Settings, RelayCoordinator Coordinator, RelayStore Store)
    {
        var MissingLimits = JsonSerializer.Deserialize<RelayTask>("{\"WorkerLimits\":{}}")!;
        Require(MissingLimits.SubagentMax == 3 && MissingLimits.WorkerLimits.SubagentMax == 3, "omitted task and executor budgets deserialize as three instead of implicit zero");
        var DisabledLimits = JsonSerializer.Deserialize<RelayTask>("{\"SubagentMax\":0,\"WorkerLimits\":{\"SubagentMax\":0}}")!;
        Require(DisabledLimits.SubagentMax == 0 && DisabledLimits.WorkerLimits.SubagentMax == 0, "saved explicit zero remains disabled after loading");
        var RootIdList = new List<string>();
        for (int index = 0; index <= 3; index++)
        {
            var RequestDict = Start("implicit-budget-" + index, "main", "worker-" + index);
            RequestDict.Remove("session_max");
            RequestDict.Remove("cross_agent_max");
            if (index == 3)
                await RejectAsync(() => StartAsync(RequestDict, Root, PipeName, Settings), "fourth omitted session dispatch exceeds default concurrency", "session_max 上限 3");
            else
            {
                var TaskRecord = await StartAsync(RequestDict, Root, PipeName, Settings);
                Require(TaskRecord.GetProperty("session_max").GetInt32() == 3 && TaskRecord.GetProperty("cross_agent_max").GetInt32() == 3,
                    "omitted root concurrency defaults to three in both modes");
                RootIdList.Add(TaskRecord.GetProperty("task_id").GetString()!);
            }
        }
        foreach (string taskId in RootIdList) await Coordinator.CancelAsync(taskId);
        foreach (int Limit in new[] { 3, 1, 0 })
        {
            var RequestDict = Start("default-root-" + Limit, "main", "session-a");
            if (Limit == 3) RequestDict.Remove("subagent_max");
            else RequestDict["subagent_max"] = Limit;
            RequestDict["worker_limits"] = new { session_max = 1, cross_agent_max = 1 };
            var Started = await StartAsync(RequestDict, Root, PipeName, Settings);
            string RootId = Started.GetProperty("task_id").GetString()!;
            Require(Started.GetProperty("subagent_max").GetInt32() == Limit && Started.GetProperty("worker_limits").GetProperty("SubagentMax").GetInt32() == Limit, "omitted root and worker defaults preserve configured Subagent budget " + Limit);
            var ChildRequestDict = Start("default-child-" + Limit, "main", "session-c");
            ChildRequestDict.Remove("subagent_max");
            ChildRequestDict.Remove("session_max");
            ChildRequestDict.Remove("cross_agent_max");
            var Child = await StartAsync(ChildRequestDict, Root, PipeName, Settings, "session-a");
            Require(Child.GetProperty("session_max").GetInt32() == 1 && Child.GetProperty("cross_agent_max").GetInt32() == 1, "omitted child concurrency inherits upstream limits");
            Require(Child.GetProperty("subagent_max").GetInt32() == Limit && Child.GetProperty("worker_limits").GetProperty("SubagentMax").GetInt32() == Limit, "omitted child limit inherits parent budget including explicit zero " + Limit);
            await Coordinator.CancelAsync(Child.GetProperty("task_id").GetString()!);
            var EscalationDict = Start("default-escalation-" + Limit, "main", "session-d");
            EscalationDict["subagent_max"] = Limit + 1;
            await RejectAsync(() => StartAsync(EscalationDict, Root, PipeName, Settings, "session-a"), "explicit child limit cannot exceed inherited budget " + Limit);
            await Coordinator.CancelAsync(RootId);
            RequestDict.Remove("subagent_max");
            var Retried = await StartAsync(RequestDict, Root, PipeName, Settings);
            Require(Retried.GetProperty("task_id").GetString() == RootId && Retried.GetProperty("subagent_max").GetInt32() == Limit, "retry without limit retains original budget " + Limit);
        }
        var NativeOnlyRequestDict = Start("native-without-sessions", "main", "session-a");
        NativeOnlyRequestDict.Remove("subagent_max");
        NativeOnlyRequestDict["cross_agent_max"] = 0;
        NativeOnlyRequestDict["worker_limits"] = new { session_max = 0, cross_agent_max = 0 };
        NativeOnlyRequestDict["tree_session_max"] = 1;
        NativeOnlyRequestDict["max_depth"] = 1;
        var NativeOnly = await StartAsync(NativeOnlyRequestDict, Root, PipeName, Settings);
        string NativeOnlyId = NativeOnly.GetProperty("task_id").GetString()!;
        var WorkerLimits = NativeOnly.GetProperty("worker_limits");
        Require(NativeOnly.GetProperty("subagent_max").GetInt32() == 3 && WorkerLimits.GetProperty("SubagentMax").GetInt32() == 3 && WorkerLimits.GetProperty("SessionMax").GetInt32() == 0 && WorkerLimits.GetProperty("CrossAgentMax").GetInt32() == 0, "disabling executor sessions and limiting tree depth to one preserves three native Subagents");
        string Prompt = RelayCoordinator.BuildWorkerPrompt(Store.Get(NativeOnlyId));
        Require(Prompt.Contains("禁止递归创建 Subagent") && Prompt.Contains("subagent_max=0 session_max=0 cross_agent_max=0") && Prompt.Contains("每个 Subagent 必须有立即可执行的具体任务") && Prompt.Contains("可以不开 不要求凑满"), "executor handoff requires working leaf Subagents and does not require filling available slots");
        await Coordinator.CancelAsync(NativeOnlyId);
        var DisabledWorkerRequestDict = Start("native-worker-disabled", "main", "session-a");
        DisabledWorkerRequestDict.Remove("subagent_max");
        DisabledWorkerRequestDict["worker_limits"] = new { subagent_max = 0, session_max = 0, cross_agent_max = 0 };
        var DisabledWorker = await StartAsync(DisabledWorkerRequestDict, Root, PipeName, Settings);
        Require(DisabledWorker.GetProperty("subagent_max").GetInt32() == 3 && DisabledWorker.GetProperty("worker_limits").GetProperty("SubagentMax").GetInt32() == 0, "an explicitly disabled executor remains zero while its coordinator keeps the default three");
        await Coordinator.CancelAsync(DisabledWorker.GetProperty("task_id").GetString()!);
    }

    private static void VerifyCliRelocation(string Root)
    {
        var Instance = new InstanceProfile { Id = "relocated", HomePath = Path.Combine(Root, "home") };
        string SkillPath = Path.Combine(Instance.HomePath, "skills", SkillNames.Collaboration);
        Directory.CreateDirectory(SkillPath);
        string ConfigPath = Path.Combine(Instance.HomePath, "config.toml");
        string SkillConfigPath = Path.Combine(SkillPath, "config.json");
        File.WriteAllText(ConfigPath, "model='keep-model'\n[mcp_servers.existing]\ncommand='keep-command'\n[mcp_servers.mm_codex_mgr]\ncommand='legacy-cli'\nstartup_timeout_sec=23\n");
        File.WriteAllText(Path.Combine(SkillPath, "SKILL.md"), "fixture skill");
        File.WriteAllText(SkillConfigPath, "{\"cli_path\":\"old-cli.exe\",\"keep_setting\":true}");
        string LegacySkillPath = Path.Combine(Instance.HomePath, "skills", "moremore-work");
        Directory.CreateDirectory(LegacySkillPath);
        File.WriteAllText(Path.Combine(LegacySkillPath, "SKILL.md"), "legacy fixture");
        string PriorSkillPath = Path.Combine(Instance.HomePath, "skills", "mm-more-more-fucker");
        Directory.CreateDirectory(PriorSkillPath);
        File.WriteAllText(Path.Combine(PriorSkillPath, "SKILL.md"), "previous package");
        string OriginalDirectory = Path.Combine(Root, "original manager");
        string MovedDirectory = Path.Combine(Root, "迁移后的管理器");
        Directory.CreateDirectory(OriginalDirectory);
        Directory.CreateDirectory(MovedDirectory);
        string OriginalCli = Path.Combine(OriginalDirectory, "AIMoreMoreWork.Cli.exe");
        string MovedCli = Path.Combine(MovedDirectory, "AIMoreMoreWork.Cli.exe");
        File.Copy(Environment.ProcessPath!, OriginalCli);
        File.Copy(OriginalCli, MovedCli);
        var Installation = JsonSerializer.SerializeToElement(AgentCliDeployment.Install(Instance, OriginalCli, null, Path.Combine(Root, "install-backup")));
        Require(!Directory.Exists(LegacySkillPath) && File.Exists(Path.Combine(Installation.GetProperty("legacy_skill_backup").GetString()!, "SKILL.md")), "new collaboration install moves legacy alias into backup");
        Require(!Directory.Exists(PriorSkillPath) && File.Exists(Path.Combine(Path.GetDirectoryName(Installation.GetProperty("legacy_skill_backup").GetString()!)!, "mm-more-more-fucker", "SKILL.md")),
            "new collaboration install backs up both earlier skill names");
        string PreviousConfig = File.ReadAllText(ConfigPath);
        var Result = JsonSerializer.SerializeToElement(AgentCliDeployment.Install(Instance, MovedCli, null, Path.Combine(Root, "install-backup")));
        using var SkillConfig = JsonDocument.Parse(File.ReadAllText(SkillConfigPath));
        var Config = Tomlyn.Toml.ToModel(File.ReadAllText(ConfigPath));
        var Servers = (Tomlyn.Model.TomlTable)Config["mcp_servers"];
        var Definition = (Tomlyn.Model.TomlTable)Servers[RelayLimits.McpName];
        Require(RelayLimits.McpName == "AIMoreMoreWork" && !Servers.ContainsKey("mm_codex_mgr") && (long)Definition["startup_timeout_sec"] == 23,
            "MCP rename replaces the old key and preserves registration settings");
        Require((string)Definition["command"] == MovedCli && SkillConfig.RootElement.GetProperty("cli_path").GetString() == MovedCli, "reinstalling a relocated CLI updates both MCP and existing Skill paths");
        var Arguments = (Tomlyn.Model.TomlArray)Definition["args"];
        Require(Arguments.Cast<string>().SequenceEqual(new[] { "mcp", "--instance", Instance.Id }), "relocation retains the target instance identity");
        Require((string)Config["model"] == "keep-model" && Servers.ContainsKey("existing") && SkillConfig.RootElement.GetProperty("keep_setting").GetBoolean(), "relocation preserves model unrelated MCP servers and additional Skill settings");
        Require(File.ReadAllText(Result.GetProperty("config_backup").GetString()!) == PreviousConfig, "relocation retains the previous MCP configuration for recovery");
    }

    private static void VerifyDshIntegration(string Root)
    {
        string dshHome = Path.Combine(Root, "dsh-home");
        string skillSource = Path.Combine(Root, "skill-source");
        string pluginPath = Path.Combine(Root, "plugin", "miedeck-dsh-plugin.js");
        string cliPath = Path.Combine(Root, "AIMoreMoreWork.Cli.exe");
        Directory.CreateDirectory(dshHome);
        Directory.CreateDirectory(Path.Combine(skillSource, "references"));
        Directory.CreateDirectory(Path.GetDirectoryName(pluginPath)!);
        File.WriteAllText(Path.Combine(skillSource, "SKILL.md"), "---\nname: ai-more-more-work\n---\nOpenCode 必须 instance=opencode\n");
        File.WriteAllText(Path.Combine(skillSource, "references", "dsh.md"), "fixture reference");
        File.WriteAllText(pluginPath, "export function apply() {}\n");
        File.WriteAllText(cliPath, "fixture cli");
        var settings = new ManagerSettings { Dsh = new DshSettings { HomePath = dshHome } };

        var result = JsonSerializer.SerializeToElement(DshIntegrationInstaller.Install(settings, cliPath, skillSource, pluginPath));
        string patchPath = Path.Combine(dshHome, "profiles", "desktop", "cordis.patch.yml");
        string patch = File.ReadAllText(patchPath);
        Require(result.GetProperty("changed").GetBoolean() && patch.Contains("serverName: AIMoreMoreWork", StringComparison.Ordinal) &&
            patch.Contains("miedeck-caller-context", StringComparison.Ordinal) && patch.Contains("MIEDECK_DSH_CALLER_KEY", StringComparison.Ordinal),
            "DSH install writes the managed MCP and caller-context patch");
        Require(patch.Contains("command: '" + cliPath.Replace("'", "''") + "'", StringComparison.Ordinal) &&
            patch.Contains("name: '" + new Uri(pluginPath).AbsoluteUri + "'", StringComparison.Ordinal),
            "DSH managed patch points at the current CLI and plugin location");
        Require(File.Exists(Path.Combine(dshHome, "skills", SkillNames.Collaboration, "SKILL.md")) &&
            File.Exists(Path.Combine(dshHome, "skills", SkillNames.Collaboration, "references", "dsh.md")) &&
            File.Exists(result.GetProperty("patch_backup").GetString()!),
            "DSH install copies the skill tree and backs up the profile patch");
        var status = DshIntegrationInstaller.Inspect(settings, cliPath, pluginPath, skillSource);
        Require(status is { SkillReady: true, PatchReady: true, PluginPresent: true }, "DSH doctor inspection recognizes the completed integration");

        string unrelated = File.ReadAllText(patchPath) + "- insert:\n    - id: unrelated\n      name: 'fixture'\n";
        File.WriteAllText(patchPath, unrelated);
        result = JsonSerializer.SerializeToElement(DshIntegrationInstaller.Install(settings, cliPath, skillSource, pluginPath));
        Require(File.ReadAllText(patchPath).Contains("id: unrelated", StringComparison.Ordinal) &&
            !result.GetProperty("changed").GetBoolean(), "DSH reinstall is idempotent and preserves unrelated profile plugins");

        string stateDir = DshIntegrationInstaller.StateDirectory(dshHome);
        Directory.CreateDirectory(stateDir);
        string key = DshIntegrationInstaller.CallerKey(dshHome);
        File.WriteAllText(Path.Combine(stateDir, key + ".current.json"), JsonSerializer.Serialize(new
        {
            version = 1, token = "fixture", thread_id = "session-dsh-live", tool = "mcp__AIMoreMoreWork__agent_start", request_id = "r", created_at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }));
        var identity = CallStatic<object>(typeof(AgentCli), "ResolveCaller", settings, "dsh", null, (Func<string, string?>)(_ => null));
        Require((string)identity.GetType().GetProperty("ThreadId")!.GetValue(identity)! == "session-dsh-live",
            "DSH caller context supplies the real current session without a static thread id");
    }

    private static Dictionary<string, object> Start(string Key, string Instance, string? Session) => new()
    {
        ["request_id"] = Key, ["instance"] = Instance, ["project"] = "项目 有空格", ["session"] = Session!,
        ["title"] = "资源处理", ["instructions"] = "目的：提取资源\n任务分析：仅写输出目录", ["acceptance"] = "按清单验证",
        ["session_max"] = 1, ["subagent_max"] = 2, ["cross_agent_max"] = 1, ["workspace"] = new { access = "read_only" }
    };

    private static async Task<JsonElement> StartAsync(Dictionary<string, object> Request, string Root, string PipeName, ManagerSettings Settings, string CallerThread = "main-thread")
    {
        string FilePath = Path.Combine(Root, Guid.NewGuid().ToString("N") + " 请求.json");
        File.WriteAllText(FilePath, JsonSerializer.Serialize(Request), new UTF8Encoding(false));
        return await CliAsync(new[] { "start", "--json-file", FilePath }, Root, PipeName, Settings, CallerThread);
    }

    private static async Task<JsonElement> CliAsync(string[] Arguments, string Root, string PipeName, ManagerSettings Settings, string CallerThread = "main-thread", CancellationToken Cancellation = default)
    {
        using var Input = new MemoryStream();
        using var Output = new MemoryStream();
        using var Error = new StringWriter();
        int Exit = await AgentCli.RunAsync(Arguments.Concat(new[] { "--caller-instance", "main", "--caller-thread", CallerThread }).ToArray(), Input, Output, Error, Environment.ProcessPath!, Cancellation, PipeName, () => Settings, Path.Combine(Root, "outbox"));
        if (Exit != 0)
        {
            using var Problem = JsonDocument.Parse(Error.ToString());
            throw new InvalidOperationException("CLI exit=" + Exit + " " + Problem.RootElement.GetProperty("error").GetString());
        }
        using var Result = JsonDocument.Parse(Output.ToArray());
        return Result.RootElement.Clone();
    }

    private static Task VerifyCatalogAsync(string Root)
    {
        var Instance = new InstanceProfile { HomePath = Path.Combine(Root, "catalog") };
        Directory.CreateDirectory(Instance.HomePath);
        using var Database = new SqliteConnection("Data Source=" + Path.Combine(Instance.HomePath, "state_5.sqlite"));
        Database.Open();
        using var Command = Database.CreateCommand();
        Command.CommandText = "CREATE TABLE threads(id TEXT,title TEXT,name TEXT,project_id TEXT,cwd TEXT,archived INTEGER,updated_at INTEGER); INSERT INTO threads VALUES('a','old','同名',NULL,$path,0,1),('b','old','同名','project',$other,0,2),('c','old','同名','other',$path,0,3),('d','old','同名',NULL,$path,1,4)";
        Command.Parameters.AddWithValue("$path", @"\\?\C:\project");
        Command.Parameters.AddWithValue("$other", @"C:\project-worktree");
        Command.ExecuteNonQuery();
        var Catalog = new AgentCatalog();
        var Project = new AgentProject("project", "项目", @"C:\project", true);
        var Matches = Catalog.Sessions(Instance, Project, "同名", 0);
        Require(Matches.Select(Item => Item.Id).ToHashSet().SetEquals(new[] { "a", "b" }), "project lookup supports explicit membership and legacy canonical cwd without including archived or other project sessions");
        Command.CommandText = "INSERT INTO threads VALUES('loose','散落会话',NULL,NULL,'',0,5)";
        Command.Parameters.Clear();
        Command.ExecuteNonQuery();
        Require(Catalog.Sessions(Instance, null, "散落会话", 0).Single().Id == "loose" && Catalog.Sessions(Instance, null, null, 0).Select(Item => Item.Id).ToHashSet().SetEquals(new[] { "a", "b", "c", "loose" }), "unfiltered lookup includes standalone chats and all local projects while excluding archived chats");
        Require(Catalog.Sessions(Instance, Project, null, 0).All(Item => Item.Id != "loose"), "explicit project filter still excludes standalone chats with no workspace");
        File.WriteAllText(Path.Combine(Instance.HomePath, ".codex-global-state.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["app-server-project-id-by-legacy-project-id-by-host"] = new Dictionary<string, object>
            {
                ["local:" + Instance.HomePath] = new Dictionary<string, string> { ["legacy-project"] = "project" },
                ["local:" + Path.Combine(Root, "other-instance")] = new Dictionary<string, string> { ["legacy-project"] = "other" }
            }
        }));
        var ImportedMatches = Catalog.Sessions(Instance, new("legacy-project", "项目", Project.Path, true), "同名", 0);
        Require(ImportedMatches.Select(Item => Item.Id).ToHashSet().SetEquals(new[] { "a", "b" }), "legacy desktop project resolves stored import membership within the selected instance");
        return Task.CompletedTask;
    }
    #endregion

    #region Fixtures
    private static T CallStatic<T>(Type Owner, string Method, params object?[] ArgumentList) =>
        (T)Owner.GetMethod(Method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ArgumentList)!;

    private sealed class FakeBridge : IRelayBridge
    {
        public List<(string Thread, string Prompt)> SentList { get; } = new();
        public (string Model, string Thinking) LastWorkerOptions { get; private set; }
        public TaskCompletionSource? ReturnGate { get; set; }

        public Task SendAsync(InstanceProfile Instance, string ThreadId, string Prompt, string Model, string Thinking, CancellationToken Cancellation)
        {
            LastWorkerOptions = (Model, Thinking);
            return SendAsync(Instance, ThreadId, Prompt, Model, Cancellation);
        }

        public Task SendAsync(InstanceProfile Instance, string ThreadId, string Prompt, string Model, CancellationToken Cancellation)
        {
            if (ThreadId == "main-thread" && ReturnGate is { } Hold) return Hold.Task.WaitAsync(Cancellation);
            SentList.Add((ThreadId, Prompt));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCatalog : IAgentCatalog
    {
        private readonly string Root;
        public bool Busy { get; set; }
        public bool Duplicate { get; set; }
        public int CreateCount { get; private set; }
        public bool FailCreate { get; set; }
        public int ProjectCalls { get; private set; }
        public AgentProject? LastSessionProject { get; private set; }
        public AgentProject? LastCreateProject { get; private set; }
        public string LastCreateCwd { get; private set; } = "";
        public (string Model, string Thinking) LastCreateOptions { get; private set; }
        public FakeCatalog(string Root) => this.Root = Root;
        public Task<List<AgentProject>> ProjectsAsync(InstanceProfile Instance, CancellationToken Cancellation) { ProjectCalls++; return Task.FromResult(new List<AgentProject> { new("project", "项目 有空格", Root, true) }); }
        public AgentSession Session(InstanceProfile Instance, string Id) => new(Id, Id, "project", Root);
        public List<AgentSession> Sessions(InstanceProfile Instance, AgentProject? Project, string? Selector, int Offset) { LastSessionProject = Project; return Duplicate ? new() { Session(Instance, "dup-a"), Session(Instance, "dup-b") } : new() { Session(Instance, Selector!) }; }
        public Task RequireIdleAsync(InstanceProfile Instance, string ThreadId, CancellationToken Cancellation) => Busy ? Task.FromException(new InvalidOperationException("fixture active")) : Task.CompletedTask;
        public Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Cwd, string Title, string Prompt, string Model, string Thinking, CancellationToken Cancellation)
        {
            LastCreateCwd = Cwd;
            return CreateAsync(Instance, Project, Title, Prompt, Model, Thinking, Cancellation);
        }

        public Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, string Model, string Thinking, CancellationToken Cancellation)
        {
            LastCreateOptions = (Model, Thinking);
            return CreateAsync(Instance, Project, Title, Prompt, Cancellation);
        }

        public Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, CancellationToken Cancellation)
        {
            LastCreateProject = Project;
            CreateCount++;
            Require(Prompt.Contains("目的：提取资源") && Prompt.Contains("report --json-file"), "structured user requirements and callback CLI are preserved in new session prompt");
            if (FailCreate) throw new IOException("fixture uncertain creation");
            return Task.FromResult(new RelayThread("created-thread", Title, "active"));
        }
    }

    private static void Require(bool Condition, string Message)
    {
        if (!Condition) throw new Exception("FAILED agents: " + Message);
        Count++;
    }

    private static async Task RejectAsync(Func<Task> Action, string Message, string? ErrorText = null)
    {
        try { await Action(); }
        catch (InvalidOperationException Failure) when (ErrorText is null || Failure.Message.Contains(ErrorText, StringComparison.Ordinal)) { Count++; return; }
        throw new Exception("FAILED agents: " + Message);
    }
    #endregion
}
