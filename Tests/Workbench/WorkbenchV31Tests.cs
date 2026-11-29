using System.Net;
using System.Net.Http;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    #region V3.1 gateway
    private static async Task TestV31Async(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "v31")).FullName;
        string separateRoot = Directory.CreateDirectory(Path.Combine(root, "separate")).FullName;
        string dbPath = Path.Combine(root, "workbench.sqlite");
        var Now = DateTimeOffset.UtcNow;
        var Host = new InstanceProfile { Id = "primary", HomePath = root, Name = "主实例", IsPrimary = true };
        var Target = new InstanceProfile { Id = "helper", HomePath = root, Name = "执行实例" };
        var Settings = new ManagerSettings { InstanceList = [Host, Target] };
        var Relay = new RelayStore(Path.Combine(root, "relay"));
        using var Coordinator = new RelayCoordinator(Relay, new StubRelayBridge());
        var Catalog = new V31Catalog(root);
        var AgentService = new AgentManagementService(Relay, Coordinator, Catalog, Environment.ProcessPath!, () => Settings);
        var WorkerProvider = new ReviewProvider(root, eWorkbenchProviderKind.Codex, Target.Id) { ImportedItemList = [] };
        var Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using (var Store = new WorkbenchSessionStore(dbPath))
        using (var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [new ReviewProvider(root, eWorkbenchProviderKind.Antigravity, "antigravity")
            {
                BeforeTurnCompletion = Token => Held.Task.WaitAsync(Token),
                ExternalSessionList = [new("separate-native", "独立目录执行", separateRoot, false, Now)],
                MaterializeSession = Title => new("eager-" + Title, Title, Title == "不同目录" ? Path.GetTempPath() : root, false, Now)
            }, WorkerProvider], () => Settings, Relay: Relay))
        {
            Store.SaveWorkspace(new("v31-ws", "项目", root, false, null, Now, Now));
            var Parent = AddSeat("parent", eWorkbenchProviderKind.Codex, Host.Id, "main-session", "主会话");
            var Registered = AddSeat("registered", eWorkbenchProviderKind.Codex, Target.Id, "workbench-native", "同名任务");
            var Antigravity = AddSeat("ag", eWorkbenchProviderKind.Antigravity, "antigravity", "ag-original", "子会话工具", eWorkbenchSeatOwner.Workbench);
            var Other = AddSeat("other", eWorkbenchProviderKind.Antigravity, "antigravity", "ag-other", "另一个席位");
            string childId = Guid.NewGuid().ToString("D");
            string longPrompt = new('长', 100);
            using var ToolFrame = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                type = "CORTEX_STEP_TYPE_INVOKE_SUBAGENT", status = "CORTEX_STEP_STATUS_DONE",
                invokeSubagent = new
                {
                    subagents = new[] { new { typeName = "general", role = "H基米子代理 2 号", initialPrompt = longPrompt } },
                    results = new[] { new { conversationId = childId, summary = "子会话结果", logAbsoluteUri = "file:///private/chat" } }
                }
            }));
            var Projection = typeof(AntigravityWorkbenchProvider).Assembly.GetType("CodexInstanceManager.Workbench.AntigravityWorkbenchHistory", true)!;
            var Projected = ((List<WorkbenchTranscriptItem>)Projection.GetMethod("Project")!.Invoke(null,
                [Antigravity.Id, new List<JsonElement> { ToolFrame.RootElement }])!).Single();
            Store.UpsertItem(Projected with { Seq = 1 });
            Check(!Projected.Tool!.InputJson.Contains("/private/chat"), "V3.1 projected subagent tool retains role and child ID without internal log path");
            const string report = """<mm-report>{"outcome":"completed","summary":"回报摘要","artifacts":[]}</mm-report>""";
            using var Replies = JsonDocument.Parse(JsonSerializer.Serialize(new[]
            {
                new { status = "CORTEX_STEP_STATUS_DONE", plannerResponse = new { response = "验证完成喵～\n\n" + report } },
                new { status = "CORTEX_STEP_STATUS_DONE", plannerResponse = new { response = report } }
            }));
            var ReplyList = (List<WorkbenchTranscriptItem>)Projection.GetMethod("Project")!.Invoke(null,
                [Antigravity.Id, Replies.RootElement.EnumerateArray().ToList()])!;
            Check(ReplyList.All(Item => Item.Kind == eWorkbenchItemKind.AssistantMessage) &&
                ReplyList.Select(Item => Item.Text).SequenceEqual(new[] { "验证完成喵～", "回报摘要" }),
                "Antigravity chat projection hides the trailing report and displays the summary of a pure envelope");
            await Gateway.StartAsync(Deadline.Token);
            using var Http = ReviewHttp(Gateway);
            var Preferences = await GetJsonAsync(Http, "api/v1/preferences");
            Check(Preferences.GetProperty("followUpMode").GetString() == "steer", "V3.1 new preference defaults to steer");
            var Changed = await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { followUpMode = "queue" }, HttpStatusCode.OK);
            Check(Changed.GetProperty("followUpMode").GetString() == "queue" && Changed.GetProperty("sidebarWidth").GetInt32() == 260,
                "V3.1 queue preference partial update preserves other defaults");
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { followUpMode = "later" }, HttpStatusCode.BadRequest);
            var Immediate = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "v31-ws", provider = "antigravity", instanceId = "antigravity", title = "前端新会话", deferNativeSession = true }, HttpStatusCode.Created);
            var ImmediateSeat = Immediate.GetProperty("seat").Deserialize<WorkbenchSeatSession>(WorkbenchWireJson.Options)!;
            Check(ImmediateSeat.ExternalSessionId is null && Store.FindSeat(ImmediateSeat.Id) is not null,
                "Workbench defers native session creation while immediately persisting the seat");
            var Eager = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "v31-ws", provider = "antigravity", instanceId = "antigravity", title = "空会话" }, HttpStatusCode.Created);
            Check(Eager.GetProperty("seat").GetProperty("externalSessionId").GetString() == "eager-空会话",
                "V3.1 ready Antigravity targets return materialized empty sessions");
            string eagerSeatId = Eager.GetProperty("seat").GetProperty("id").GetString()!;
            var EagerHistory = await GetJsonAsync(Http, $"api/v1/seats/{eagerSeatId}/history");
            Check(EagerHistory.GetProperty("items")[0].GetProperty("text").GetString() == "history:eager-空会话",
                "an empty local Antigravity transcript reads the bound native ID");
            var Deferred = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "v31-ws", provider = "antigravity", instanceId = "antigravity", title = "不同目录" }, HttpStatusCode.Created);
            Check(!Deferred.GetProperty("seat").TryGetProperty("externalSessionId", out var Unbound) || Unbound.ValueKind == JsonValueKind.Null,
                "V3.1 mismatched native cwd is never bound to the new Workbench seat");

            string agPath = $"api/v1/seats/{Antigravity.Id}";
            var CardList = (await GetJsonAsync(Http, agPath + "/subagents")).GetProperty("cards");
            var Card = CardList[0];
            string cardId = Card.GetProperty("id").GetString()!;
            Check(Card.GetProperty("title").GetString() == "H基米子代理 2 号" &&
                Card.GetProperty("detail").GetString() == longPrompt && Card.GetProperty("childSessionId").GetString() == childId,
                "V3.1 Antigravity card shows role as title and prompt as detail");
            var Context = await GetJsonAsync(Http, $"{agPath}/subagents/{Uri.EscapeDataString(cardId)}");
            Check(Context.GetProperty("sourceLabel").GetString() == "父会话记录" &&
                Context.GetProperty("items")[0].GetProperty("text").GetString() == longPrompt &&
                Context.GetProperty("items")[1].GetProperty("text").GetString() == "子会话结果", "V3.1 native context fallback exposes scoped task and output");
            using (var Response = await Http.GetAsync($"api/v1/seats/{Other.Id}/subagents/{Uri.EscapeDataString(cardId)}", Deadline.Token))
                Check(Response.StatusCode == HttpStatusCode.NotFound, "V3.1 another seat cannot read the child card");
            using (var PublicHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway.BaseUri })
            using (var Response = await PublicHttp.GetAsync($"{agPath}/subagents/{Uri.EscapeDataString(cardId)}", Deadline.Token))
                Check(Response.StatusCode == HttpStatusCode.Unauthorized, "V3.1 child context requires token");

            await SendReviewJsonAsync(Http, HttpMethod.Post, agPath + "/messages",
                new { clientRequestId = "ag-msg", prompt = "开始" }, HttpStatusCode.Accepted);
            while (Store.FindReceipt(Antigravity.Id, "ag-msg")?.TurnId != "native-ag-msg") await Task.Delay(20, Deadline.Token);
            var Rejected = await SendReviewJsonAsync(Http, HttpMethod.Post, agPath + "/steer",
                new { clientRequestId = "do-not-deliver", prompt = "运行中引导" }, HttpStatusCode.Conflict);
            Check(Rejected.GetProperty("code").GetString() == "steer_not_supported" &&
                Store.FindReceipt(Antigravity.Id, "do-not-deliver") is null, "V3.1 unsupported active client returns queue fallback before receipt");
            Held.SetResult();
            await WaitReviewCompletedAsync(Store, Antigravity.Id, "ag-msg");
            await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{ImmediateSeat.Id}/messages",
                new { clientRequestId = "first-front-end-message", prompt = "你好" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, ImmediateSeat.Id, "first-front-end-message");
            Check(Store.FindSeat(ImmediateSeat.Id)?.ExternalSessionId == "review-created", "Workbench first send creates and binds the deferred native session");

            var PreferredList = (List<AgentSession>)await ExecuteAsync("agent_sessions", new { instance = Target.Id, session = "同名任务" });
            Check(PreferredList.Single().Id == Registered.ExternalSessionId, "V3.1 name lookup prefers active registered Workbench over a matching native title");
            var Named = await StartAsync("by-title", session: "同名任务");
            Check(Named.GetProperty("thread_id").GetString() == "workbench-native", "V3.1 Relay dispatch by name uses Workbench seat identity");
            await Coordinator.CancelAsync(Named.GetProperty("task_id").GetString()!);
            var ById = await StartAsync("by-id", session: "external-old");
            Check(ById.GetProperty("thread_id").GetString() == "external-old", "V3.1 explicit instance and old native ID bypass name preference");
            await Coordinator.CancelAsync(ById.GetProperty("task_id").GetString()!);
            var Created = await StartAsync("created", createTitle: "新建执行会话", project: "project");
            string relayId = Created.GetProperty("task_id").GetString()!;
            string childThread = Created.GetProperty("thread_id").GetString()!;
            while (!Store.ListSeats().Any(Seat => Seat.ExternalSessionId == childThread)) await Task.Delay(20, Deadline.Token);
            var Adopted = Store.ListSeats().Single(Seat => Seat.ExternalSessionId == childThread);
            Check(Adopted.WorkspaceId == Parent.WorkspaceId && Adopted.Owner == eWorkbenchSeatOwner.External &&
                Adopted.Title == "新建执行会话" && Relay.Get(relayId).Channel.WorkerSessionCreated,
                "V3.1 Relay confirmation immediately adopts the worker under its registered cwd");
            Check(!new WorkbenchLeaseRegistry(Relay).TryAcquire(Adopted.Provider, Adopted.InstanceId, childThread, "fixture", out _),
                "V3.1 auto-adoption preserves active Relay reservation");
            Store.UpsertItem(new("unrelated-worker-message", Adopted.Id, "another-task-turn", eWorkbenchItemKind.AssistantMessage,
                eWorkbenchItemStatus.Completed, "另一项任务的旧消息", null, null, 1, Now));
            var RelayContext = await GetJsonAsync(Http, $"api/v1/seats/{Parent.Id}/subagents/relay:{relayId}");
            Check(RelayContext.GetProperty("sourceLabel").GetString() == "联调任务记录" &&
                RelayContext.GetProperty("items")[0].GetProperty("text").GetString() == "读取夹具" &&
                !RelayContext.GetProperty("items").EnumerateArray().Any(Item => Item.GetProperty("turnId").GetString() == "another-task-turn" ||
                    Item.GetProperty("text").GetString() == "另一项任务的旧消息"),
                "V3.1 Relay drawer falls back to the current task ledger when the worker transcript is unavailable");
            var CurrentTask = Relay.Get(relayId);
            WorkbenchTranscriptItem WorkerItem(string Id, string TurnId, eWorkbenchItemKind Kind, string Text, long Seq, WorkbenchToolDetail? Tool = null) =>
                new(Id, Adopted.Id, TurnId, Kind, eWorkbenchItemStatus.Completed, Text, Tool, null, Seq, CurrentTask.CreatedAt.AddMilliseconds(Seq));
            WorkerProvider.ImportedItemList =
            [
                WorkerItem("old-user", "old-turn", eWorkbenchItemKind.UserMessage, "上一个任务输入", 1),
                WorkerItem("old-reply", "old-turn", eWorkbenchItemKind.AssistantMessage, "上一个任务结果", 2),
                WorkerItem("relay-user", "relay-turn", eWorkbenchItemKind.UserMessage, new System.Xml.Linq.XElement("codex_delegation",
                    new System.Xml.Linq.XElement("input", RelayCoordinator.BuildWorkerPrompt(CurrentTask))).ToString(), 3),
                WorkerItem("relay-tool", "relay-turn", eWorkbenchItemKind.ToolCall, "fixture-read", 4,
                    new("fixture-call", "fixture-read", """{"file":"fixture.txt"}""", "真实工具输出", false)),
                WorkerItem("relay-reply", "relay-turn", eWorkbenchItemKind.AssistantMessage, "夹具校验完成", 5),
                WorkerItem("next-user", "next-turn", eWorkbenchItemKind.UserMessage,
                    "[AIMoreMoreWork 联调任务] task_id=other 返工\n请参考原 task_id=" + relayId, 6),
                WorkerItem("unrelated", "next-turn", eWorkbenchItemKind.AssistantMessage, "其他任务的产物", 7),
                WorkerItem("resume", "resumed-turn", eWorkbenchItemKind.UserMessage,
                    "[AIMoreMoreWork 原任务恢复]\n核对原轮次\n" + RelayCoordinator.BuildWorkerPrompt(CurrentTask), 8),
                WorkerItem("resume-reply", "resumed-turn", eWorkbenchItemKind.AssistantMessage, "本任务续跑完成", 9)
            ];
            await Coordinator.ProgressAsync(Target.Id, childThread, relayId, "progress", "进度备注",
                new("核对输出", ["读取夹具完成"], ["对照验收"], ["fixture.txt"]));
            var LiveContext = await GetJsonAsync(Http, $"api/v1/seats/{Parent.Id}/subagents/relay:{relayId}");
            var LiveItemList = LiveContext.GetProperty("items").EnumerateArray().ToList();
            var LiveTextList = LiveItemList.Select(Item => Item.GetProperty("text").GetString()!).ToList();
            Check(LiveContext.GetProperty("sourceLabel").GetString() == "执行会话记录" &&
                LiveTextList.Contains("夹具校验完成") && LiveTextList.Contains("本任务续跑完成") && LiveItemList.Any(Item => Item.TryGetProperty("tool", out var Tool) &&
                    Tool.ValueKind == JsonValueKind.Object && Tool.GetProperty("outputText").GetString() == "真实工具输出") &&
                LiveItemList.All(Item => Item.GetProperty("turnId").GetString() is not ("old-turn" or "next-turn")),
                "V3.1 Relay drawer shows the current worker turn and tool output only");
            var RelayCard = (await GetJsonAsync(Http, $"api/v1/seats/{Parent.Id}/subagents")).GetProperty("cards").EnumerateArray()
                .Single(Item => Item.GetProperty("id").GetString() == "relay:" + relayId);
            Check(RelayCard.GetProperty("progressNow").GetString() == "核对输出" && RelayCard.GetProperty("detail").GetString() == "核对输出" &&
                LiveTextList.Any(Value => Value.Contains("核对输出") && Value.Contains("读取夹具完成") &&
                    Value.Contains("对照验收") && Value.Contains("fixture.txt")),
                "V3.1 Relay drawer and card expose the latest compact progress");
            await Coordinator.CancelAsync(relayId);
            await SendReviewJsonAsync(Http, HttpMethod.Patch, $"api/v1/groups/{Adopted.GroupId}", new { archived = true }, HttpStatusCode.OK);
            await GetJsonAsync(Http, "api/v1/bootstrap");
            await GetJsonAsync(Http, "api/v1/bootstrap");
            Check(Store.ListSeats().Count(Seat => Seat.ExternalSessionId == childThread) == 1 && Store.FindGroup(Adopted.GroupId)!.Archived,
                "V3.1 startup and bootstrap adoption remain idempotent and preserve archives");

            Relay.Save(new()
            {
                Id = "different-cwd-task", RequestKey = "different-cwd-task", Title = "独立目录执行", State = eRelayState.Accepted,
                Channel = new()
                {
                    MainInstance = Host, MainThreadId = Parent.ExternalSessionId!, WorkerInstance = new() { Id = "antigravity" },
                    WorkerThreadId = "separate-native", CreateTitle = "独立目录执行", WorkingDirectory = separateRoot, WorkerSessionCreated = true
                }
            });
            await GetJsonAsync(Http, "api/v1/bootstrap");
            Check(!Store.ListSeats().Any(Seat => Seat.ExternalSessionId == "separate-native"),
                "V3.1 review known unregistered worker cwd is never attached to the parent workspace");
            var Workspace = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/workspaces",
                new { rootPath = separateRoot, name = "独立目录" }, HttpStatusCode.Created);
            var Separate = Store.ListSeats().Single(Seat => Seat.ExternalSessionId == "separate-native");
            Check(Separate.WorkspaceId == Workspace.GetProperty("id").GetString() && Separate.WorkspaceId != Parent.WorkspaceId,
                "V3.1 review registering the actual directory imports its pending Relay seat");
            await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{Separate.Id}/messages",
                new { clientRequestId = "separate-send", prompt = "续接独立工作区" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, Separate.Id, "separate-send");
            Check(Store.ListSeats().Count(Seat => Seat.ExternalSessionId == "separate-native") == 1,
                "V3.1 review the adopted seat passes native cwd checks and sends");

            WorkbenchSeatSession AddSeat(string Id, eWorkbenchProviderKind Provider, string InstanceId, string ExternalId, string Title,
                eWorkbenchSeatOwner Owner = eWorkbenchSeatOwner.External)
            {
                Store.SaveGroup(new(Id, "v31-ws", eWorkbenchGroupKind.Single, Title, null, false, Now, Now));
                return Store.SaveSeat(new(Id, Id, "v31-ws", Provider, InstanceId, ExternalId, Title, "", "", Owner, null, false, 0, Now, Now));
            }
        }

        using var Reopened = new WorkbenchSessionStore(dbPath);
        using var LifecycleProvider = new ReviewProvider(Root);
        using var Restarted = new WorkbenchGatewayServer(Reopened, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [LifecycleProvider], () => Settings, Relay: Relay);
        await Restarted.StartAsync(Deadline.Token);
        using var RestartedHttp = ReviewHttp(Restarted);
        var RestartedState = await GetJsonAsync(RestartedHttp, "api/v1/bootstrap");
        Check(RestartedState.GetProperty("preferences").GetProperty("followUpMode").GetString() == "queue" &&
            Reopened.ListSeats().Count(Seat => Seat.ExternalSessionId == "relay-created") == 1, "V3.1 queue preference and archived adoption survive restart");
        var ArchivedSeat = Reopened.ListSeats().Single(Seat => Seat.ExternalSessionId == "relay-created");
        using (var Removed = await RestartedHttp.DeleteAsync($"api/v1/groups/{ArchivedSeat.GroupId}"))
            Check(Removed.StatusCode == System.Net.HttpStatusCode.NoContent &&
                LifecycleProvider.SessionActionList.Contains(("relay-created", eWorkbenchSessionAction.Delete)), "archived relay chat deletes its exact native binding");
        await GetJsonAsync(RestartedHttp, "api/v1/bootstrap");
        Check(Reopened.ListSeats().All(Seat => Seat.ExternalSessionId != "relay-created"), "completed relay history cannot recreate a permanently deleted chat");

        Task<object> ExecuteAsync(string Command, object Arguments) =>
            AgentService.ExecuteAsync(new(Host.Id, "main-session", Command, JsonSerializer.SerializeToElement(Arguments)), Deadline.Token);

        async Task<JsonElement> StartAsync(string Id, string? session = null, string? createTitle = null, string? project = null)
        {
            var Result = await ExecuteAsync("agent_start", new
            {
                request_id = Id, instance = Target.Id, session, create_title = createTitle, project, title = "执行夹具",
                instructions = "读取夹具", acceptance = "回报读取结果", workspace = new { access = "read_only" }, timeout_minutes = 0
            });
            return JsonSerializer.SerializeToElement(Result);
        }
    }

    #endregion

    #region Relay fixture
    private sealed class V31Catalog(string Root) : IAgentCatalog
    {
        public Task<List<AgentProject>> ProjectsAsync(InstanceProfile Instance, CancellationToken Cancellation) =>
            Task.FromResult<List<AgentProject>>([new("project", "项目", Root, false)]);

        public List<AgentSession> Sessions(InstanceProfile Instance, AgentProject? Project, string? Selector, int Offset) =>
            new[] { Session(Instance, "external-old"), Session(Instance, "workbench-native") }
                .Where(Item => Selector is null || Item.Title == Selector || Item.Id == Selector).Skip(Offset).ToList();

        public AgentSession Session(InstanceProfile Instance, string Id) =>
            new(Id, Id == "external-old" ? "同名任务" : Id, "project", Root);

        public Task RequireIdleAsync(InstanceProfile Instance, string ThreadId, CancellationToken Cancellation) => Task.CompletedTask;

        public Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, CancellationToken Cancellation) =>
            Task.FromResult(new RelayThread("relay-created", Title, "active"));
    }
    #endregion
}
