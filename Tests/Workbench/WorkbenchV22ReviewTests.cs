using System.Net;
using System.Net.Http;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    #region Images

    private static async Task TestV22ReviewImagesAsync(string Root, Action<bool, string> Check)
    {
        using var Catalog = JsonDocument.Parse("""
            {"clientModelConfigs":[
              {"modelId":"gemini-4-neon-high","modelOrAlias":{"model":"M532"},"supportsImages":true,"supportedMimeTypes":{"image/png":true,"image/gif":false}},
              {"modelId":"gpt-oss-120b-medium","modelOrAlias":{"model":"M700"},"supportsImages":false,"supportedMimeTypes":{"image/png":true}},
              {"modelId":"compat","modelOrAlias":{"model":"M701"},"supportsImages":true,"supportedMimeTypes":["image/jpeg"]}
            ],"defaultOverrideModelConfig":{"modelOrAlias":{"model":"M532"}}}
            """);
        var ModelType = WorkbenchInternalType("AntigravityWorkbenchModels");
        var Models = Activator.CreateInstance(ModelType, Catalog.RootElement)!;
        var Resolve = ModelType.GetMethod("Resolve")!;
        var Validate = ModelType.GetMethod("ValidateImages")!;
        WorkbenchAttachmentValidationError? ValidateSelection(string Model, string Thinking, IEnumerable<string> MimeTypeList) =>
            (WorkbenchAttachmentValidationError?)Validate.Invoke(Models, [Resolve.Invoke(Models, [Model, Thinking]), MimeTypeList]);

        Check(ValidateSelection("compat", "", ["image/jpeg"]) is null &&
            ValidateSelection("compat", "", ["image/png"])?.Code == "unsupported_image_format", "V2.2 review retains native MIME array compatibility");
        var Now = DateTimeOffset.UtcNow;
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "v22-review-images.sqlite"));
        Store.SaveWorkspace(new("review-images-ws", "图片校验", Root, false, null, Now, Now));
        Store.SaveGroup(new("review-images-group", "review-images-ws", eWorkbenchGroupKind.Single, "图片会话", null, false, Now, Now));
        const string SeatId = "review-images-seat";
        Store.SaveSeat(new(SeatId, "review-images-group", "review-images-ws", eWorkbenchProviderKind.Antigravity, AntigravityRelayRunner.InstanceId,
            "review-native-2", "图片会话", "", "", eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        using var Provider = new ReviewProvider(Root, eWorkbenchProviderKind.Antigravity, AntigravityRelayRunner.InstanceId)
        {
            SupportsImages = true,
            ImageValidator = Request => ValidateSelection(Request.Model, Request.Thinking, Request.Attachments.Select(Item => Item.MimeType))
        };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => new ManagerSettings());
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        string pngId = await UploadAsync("image/png", Convert.ToBase64String([137, 80, 78, 71, 13, 10, 26, 10]));
        string gifId = await UploadAsync("image/gif", Convert.ToBase64String("GIF89a"u8.ToArray()));
        string messagePath = $"api/v1/seats/{SeatId}/messages";
        foreach (var (Id, Model, Attachment, Error) in new[]
        {
            ("gif-rejected", "gemini-4-neon", gifId, "unsupported_image_format"),
            ("text-rejected", "gpt-oss-120b", pngId, "model_images_not_supported")
        })
        {
            var Rejected = await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = Id, model = Model, attachmentIds = new[] { Attachment } }, HttpStatusCode.BadRequest);
            Check(Rejected.GetProperty("code").GetString() == Error && Store.FindReceipt(SeatId, Id) is null &&
                Provider.SentList.Count == 0, "V2.2 review rejects selected variant before receipt or native send " + Error);
        }
        await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
            new { clientRequestId = "png-ok", model = "gemini-4-neon", thinking = "high", attachmentIds = new[] { pngId } }, HttpStatusCode.Accepted);
        await WaitReviewCompletedAsync(Store, SeatId, "png-ok");
        Check(Provider.SentList.Count == 1 && Provider.LastRequest?.Attachments.Single().AttachmentId == pngId,
            "V2.2 review queues PNG only when the native variant explicitly supports it");

        async Task<string> UploadAsync(string MimeType, string Data)
        {
            var Attachment = await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{SeatId}/attachments",
                new { fileName = "test." + MimeType.Split('/')[1], mimeType = MimeType, dataBase64 = Data }, HttpStatusCode.Created);
            return Attachment.GetProperty("attachmentId").GetString()!;
        }
    }

    #endregion

    #region Formation preflight

    private static async Task TestExternalWorkbenchCoordinatorAsync(string Root, Action<bool, string> Check)
    {
        const string InstanceId = ClaudeRelayRunner.InstanceId;
        var Now = DateTimeOffset.UtcNow;
        var Settings = new ManagerSettings();
        var Formations = new FormationStore(Path.Combine(Root, "external-coordinator"));
        var Formation = new FormationService(Formations, Settings, Conversations: new FormationLifecycleTests.Fake());
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "external-coordinator.sqlite"));
        var Workspace = Store.SaveWorkspace(new("external-coordinator-ws", "测试工作区", Root, false, null, Now, Now));
        using var Provider = new ReviewProvider(Root, eWorkbenchProviderKind.Claude, InstanceId);
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => Settings, Formations: Formations, Formation: Formation);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/formations", new
        {
            workspaceId = Workspace.Id,
            members = new[] { new { role = "coordinator", instanceId = InstanceId }, new { role = "executor", instanceId = InstanceId } }
        }, HttpStatusCode.Created);
        string runId = Created.GetProperty("formation").GetProperty("runId").GetString()!;
        var Seat = Created.GetProperty("seats").EnumerateArray().Single(Item => Item.GetProperty("owner").GetString() == "workbench");
        string seatId = Seat.GetProperty("id").GetString()!;
        Check(Seat.GetProperty("provider").GetString() == "claude" && Provider.CreateCount == 0, "external coordinator is selected and created on first message");

        string messagePath = $"api/v1/seats/{seatId}/messages";
        await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
            new { clientRequestId = "external-start", prompt = "开始统筹" }, HttpStatusCode.Accepted);
        await WaitReviewCompletedAsync(Store, seatId, "external-start");
        var Run = Formations.Get(runId);
        var Controller = Run.MemberList.Single(Item => Item.Role == eFormationRole.Coordinator);
        Check(Run.ActivationState == eFormationDeliveryState.Delivered && Controller.SessionId == "review-created" &&
            Controller.Cwd == Root && Controller.SubagentMax == 0 && Provider.CreateCount == 1, "external coordinator binds its native session and workspace");
        var Instructions = typeof(WorkbenchSendRequest).GetProperty("AgentInstructions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        string prompt = (string)Instructions.GetValue(Provider.LastRequest)!;
        string credential = System.Text.RegularExpressions.Regex.Match(prompt, "MMCODEX_FORMATION_MEMBER_TOKEN = '([A-F0-9]{64})'").Groups[1].Value;
        Check(credential.Length == 64 && prompt.Contains("--caller-instance 'claude' --caller-thread 'review-created'") &&
            Store.ListItems(seatId).All(Item => !Item.Text.Contains(credential)), "startup targets the bound CLI identity and keeps the credential out of displayed messages");
        var Context = JsonSerializer.SerializeToElement(new
        {
            @operator = false, credential, arguments = new { run_id = runId, operation_id = "external-context", requirement = "测试统筹权限" }
        });
        await FormationCli.HandleRequestAsync(Formation, new RelayRequest(InstanceId, Controller.SessionId, "formation_context", Context), CancellationToken.None);
        Check(!Formations.Get(runId).SetupOnly, "the selected coordinator can invoke formation commands under its own credential");

        await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
            new { clientRequestId = "external-continue", prompt = "继续统筹" }, HttpStatusCode.Accepted);
        await WaitReviewCompletedAsync(Store, seatId, "external-continue");
        Check(Provider.CreateCount == 1 && Provider.SentList.All(Item => Item.SessionId == Controller.SessionId) &&
            ((string?)Instructions.GetValue(Provider.LastRequest))?.Contains(credential) != true, "subsequent messages reuse the external coordinator without resending its credential");
    }

    private static async Task TestFormationInitialMessageAndManualSeatAsync(string Root, Action<bool, string> Check)
    {
        const string Requirement = "整理验收清单\n保留两层标题";
        var Now = DateTimeOffset.UtcNow;
        var Settings = new ManagerSettings { InstanceList = [new() { Id = "primary", Name = "测试主实例", HomePath = Root, IsPrimary = true }] };
        var Formations = new FormationStore(Path.Combine(Root, "manual-formation"));
        var Formation = new FormationService(Formations, Settings, Catalog: new ReviewCatalog(Root), Conversations: new FormationLifecycleTests.Fake());
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "manual-formation.sqlite"));
        var Workspace = Store.SaveWorkspace(new("manual-formation-ws", "测试工作区", Root, false, null, Now, Now));
        using var Coordinator = new ReviewProvider(Root, eWorkbenchProviderKind.Claude, ClaudeRelayRunner.InstanceId);
        using var Executor = new ReviewProvider(Root) { SupportsPermissionMode = true };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Coordinator, Executor], () => Settings, Formations: Formations, Formation: Formation);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/formations", new
        {
            workspaceId = Workspace.Id, requirement = Requirement,
            members = new[] { new { role = "coordinator", instanceId = ClaudeRelayRunner.InstanceId }, new { role = "executor", instanceId = "primary" } }
        }, HttpStatusCode.Created);
        var FormationInfo = Created.GetProperty("formation");
        string runId = FormationInfo.GetProperty("runId").GetString()!;
        var SeatList = Created.GetProperty("seats").EnumerateArray().ToList();
        string coordinatorId = SeatList.Single(Item => Item.GetProperty("owner").GetString() == "workbench").GetProperty("id").GetString()!;
        string executorId = SeatList.Single(Item => Item.GetProperty("owner").GetString() == "formation").GetProperty("id").GetString()!;
        await WaitReviewCompletedAsync(Store, coordinatorId, "formation-start:" + runId);
        Check(FormationInfo.GetProperty("requirement").GetString() == Requirement && Coordinator.LastRequest?.Prompt == Requirement &&
            Store.ListItems(coordinatorId).Any(Item => Item.Kind == eWorkbenchItemKind.UserMessage && Item.Text == Requirement),
            "creating a formation sends the complete saved requirement and shows it as a user message");

        string PathValue = $"api/v1/seats/{executorId}";
        await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue + "/messages",
            new { clientRequestId = "manual-executor", prompt = "直接发给执行者", permissionMode = "full" }, HttpStatusCode.Accepted);
        await WaitReviewCompletedAsync(Store, executorId, "manual-executor");
        var Member = Formations.Get(runId).MemberList.Single(Item => Item.Role == eFormationRole.Executor);
        Check(Executor.CreateCount == 1 && Executor.LastRequest?.PermissionMode == eWorkbenchPermissionMode.Full &&
            Member.SessionId == Store.FindSeat(executorId)?.ExternalSessionId &&
            Store.FindSeat(executorId)?.PermissionMode == eWorkbenchPermissionMode.Full, "manual executor turn binds its session and saves permissions");

        var Archived = await SendReviewJsonAsync(Http, HttpMethod.Patch, PathValue, new { archived = true }, HttpStatusCode.OK);
        Check(Archived.GetProperty("archived").GetBoolean() && !Store.FindSeat(coordinatorId)!.Archived &&
            !Store.FindGroup(Store.FindSeat(executorId)!.GroupId)!.Archived &&
            Executor.SessionActionList.Single().Action == eWorkbenchSessionAction.Archive, "archives just the selected native session");
        await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue + "/messages",
            new { clientRequestId = "hidden-executor", prompt = "归档后不可发送" }, HttpStatusCode.Conflict);
        await SendReviewJsonAsync(Http, HttpMethod.Patch, PathValue, new { archived = false }, HttpStatusCode.OK);
        Check(!Store.FindSeat(executorId)!.Archived && Executor.SessionActionList.Last().Action == eWorkbenchSessionAction.Restore,
            "restores an individual session without changing its formation");
    }

    private static async Task TestFormationObservedSeatAsync(string Root, Action<bool, string> Check)
    {
        var Now = DateTimeOffset.UtcNow;
        string Directory = Path.Combine(Root, "observed-formation");
        var Formations = new FormationStore(Directory);
        var Run = Formations.Create(new() { Theme = "同步席位", SetupOnly = true, MemberList = FormationPresets.Members("basic", "primary") });
        var Controller = Run.MemberList.Single(Item => Item.Role == eFormationRole.Coordinator);
        var Member = Run.MemberList.Single(Item => Item.Role == eFormationRole.Executor);
        Controller.SessionId = "observed-controller";
        Member.SessionId = "observed-native";
        var Attempt = new FormationAttempt
        {
            Id = "observed-attempt", MemberId = Member.Id, InstanceId = Member.InstanceId, SessionId = Member.SessionId,
            ControllerInstanceId = Controller.InstanceId, ControllerSessionId = Controller.SessionId,
            RequestId = "observed-request", State = eFormationAttemptState.Running, DispatchMode = eFormationDispatchMode.Session
        };
        Run.TaskList.Add(new() { Id = "observed-task", Title = "实际派单", State = eFormationTaskState.Running, AttemptList = [Attempt] });
        SettingsStore.AtomicWrite(Path.Combine(Directory, "formations.json"), JsonSerializer.SerializeToUtf8Bytes(new { RunList = new[] { Run } }));

        var Relay = new RelayStore(Path.Combine(Root, "observed-relay"));
        var Channel = new RelayChannel { MainInstance = new() { Id = Controller.InstanceId }, MainThreadId = Controller.SessionId,
            WorkerInstance = new() { Id = Member.InstanceId }, WorkerThreadId = Member.SessionId, WorkingDirectory = Root };
        typeof(RelayChannel).GetProperty("FormationRunId")!.SetValue(Channel, Run.Id);
        var TaskItem = new RelayTask
        {
            Id = "observed-relay-task", State = eRelayState.Running, Channel = Channel, CreatedAt = Now,
            RequestKey = Controller.InstanceId + "/" + Controller.SessionId + "/" + Attempt.RequestId, Instructions = "这条任务已交给原生 Agent"
        };
        Relay.Save(TaskItem);
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "observed-formation.sqlite"));
        Store.SaveWorkspace(new("observed-ws", "测试工作区", Root, false, null, Now, Now));
        Store.SaveGroup(new("observed-group", "observed-ws", eWorkbenchGroupKind.Formation, Run.Theme, Run.Id, false, Now, Now));
        const string SeatId = "observed-seat";
        Store.SaveSeat(new(SeatId, "observed-group", "observed-ws", eWorkbenchProviderKind.Codex, Member.InstanceId,
            null, Member.DisplayName, "", "", eWorkbenchSeatOwner.Formation, Member.Id, false, 0, Now, Now));
        using var Provider = new ReviewProvider(Root) { ImportedItemList = [] };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => new ManagerSettings(), Relay: Relay, Formations: Formations);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var Summary = (await GetJsonAsync(Http, "api/v1/formations")).GetProperty("runs")[0].GetProperty("members")[1];
        Check(Summary.GetProperty("running").GetBoolean() && Summary.GetProperty("sessionId").GetString() == Member.SessionId,
            "a running native assignment appears on its original member");
        string historyPath = $"api/v1/seats/{SeatId}/history";
        var Pending = await GetJsonAsync(Http, historyPath);
        Check(Store.FindSeat(SeatId)!.ExternalSessionId == Member.SessionId &&
            Pending.GetProperty("items")[0].GetProperty("text").GetString() == TaskItem.Instructions,
            "first read binds the real session and shows assignment before native history is available");

        Provider.ImportedItemList =
        [
            new("native-user", SeatId, "native-run", eWorkbenchItemKind.UserMessage, eWorkbenchItemStatus.Completed,
                "[AIMoreMoreWork 联调任务] task_id=" + TaskItem.Id, null, null, 1, Now),
            new("native-response", SeatId, "native-run", eWorkbenchItemKind.AssistantMessage, eWorkbenchItemStatus.Completed,
                "原生 Agent 正在整理验证结果", null, null, 2, Now)
        ];
        var Following = await GetJsonAsync(Http, historyPath);
        Check(Following.GetProperty("items").EnumerateArray().Any(Item => Item.GetProperty("itemId").GetString() == "native-response") &&
            Provider.CreateCount == 0 && Provider.SentList.Count == 0, "native work becomes visible without opening or writing another session");
    }

    private static async Task TestV22ReviewFormationPreflightAsync(string Root, Action<bool, string> Check)
    {
        string workspace = Directory.CreateDirectory(Path.Combine(Root, "v22-review-registered")).FullName;
        string dshHome = Directory.CreateDirectory(Path.Combine(Root, "v22-review-dsh")).FullName;
        Directory.CreateDirectory(Path.Combine(dshHome, "storages"));
        string dshPath = Path.Combine(dshHome, "storages", "workspace.json");
        var Settings = new ManagerSettings
        {
            InstanceList = [new() { Id = "primary", Name = "Fixture", HomePath = Root, IsPrimary = true }],
            Dsh = new DshSettings { HomePath = dshHome, ServerUrl = "http://127.0.0.1:32189/" }
        };
        var Catalog = new ReviewCatalog(workspace) { ProjectRegistered = false };
        var Formations = new FormationStore(Path.Combine(Root, "v22-review-preflight"));
        var Formation = new FormationService(Formations, Settings, Catalog: Catalog, Conversations: new FormationLifecycleTests.Fake());
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "v22-review-preflight.sqlite"));
        var Now = DateTimeOffset.UtcNow;
        Store.SaveWorkspace(new("review-preflight-ws", "编队项目", workspace, false, null, Now, Now));
        var ModelType = WorkbenchInternalType("CursorWorkbenchModels");
        var Models = Activator.CreateInstance(ModelType, new List<string> { "claude-sonnet-4-6-thinking-high", "claude-4.6-sonnet-medium-thinking" },
            default(JsonElement), "", "", null, "")!;
        var Resolve = ModelType.GetMethod("ResolveFormation")!;
        using var Provider = new ReviewProvider(workspace, eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId)
        {
            FormationModelResolver = (Model, Effort) => (string?)Resolve.Invoke(Models, [Model, Effort])
        };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => Settings, Formations: Formations, Formation: Formation);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        const string PathValue = "api/v1/formations";
        var Coordinator = new { role = "coordinator", instanceId = "primary", displayName = "统筹席" };
        var Dsh = new { role = "executor", instanceId = DshRelayRunner.InstanceId, displayName = "DSH 执行席" };
        object DshRequest = new { workspaceId = "review-preflight-ws", theme = "DSH 目录预检", members = new[] { Coordinator, Dsh } };
        var MissingCodex = await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue, DshRequest, HttpStatusCode.Conflict);
        CheckProjectError(MissingCodex, "统筹席", "primary");
        Catalog.ProjectRegistered = true;
        WriteDshProject(Root);
        var MissingDsh = await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue, DshRequest, HttpStatusCode.Conflict);
        CheckProjectError(MissingDsh, "DSH 执行席", DshRelayRunner.InstanceId);
        WriteDshProject(workspace);
        await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue, DshRequest, HttpStatusCode.Created);
        Check(Formations.List().Single().MemberList.All(Item => Item.Project == workspace) && Store.ListGroups().Count == 1,
            "V2.2 review accepts registered Codex and DSH projects");

        var CursorMembers = new[]
        {
            new { role = "executor", instanceId = CursorRelayRunner.InstanceId, displayName = "高档执行", model = "claude-sonnet-4-6-thinking", effort = "high" },
            new { role = "executor", instanceId = CursorRelayRunner.InstanceId, displayName = "中档执行", model = "claude-sonnet-4-6-thinking", effort = "medium" },
            new { role = "executor", instanceId = CursorRelayRunner.InstanceId, displayName = "旧前端高档", model = "claude-4.6-sonnet-high-thinking", effort = "" }
        };
        var CursorRequest = new { workspaceId = "review-preflight-ws", theme = "Cursor 权威目录", members = new object[] { Coordinator, CursorMembers[0], CursorMembers[1], CursorMembers[2] } };
        var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue, CursorRequest, HttpStatusCode.Created);
        var Saved = Formations.Get(Created.GetProperty("formation").GetProperty("runId").GetString()!);
        var CursorDict = Saved.MemberList.Where(Item => Item.InstanceId == CursorRelayRunner.InstanceId).ToDictionary(Item => Item.DisplayName);
        Check(CursorDict["高档执行"].Model == "claude-sonnet-4-6-thinking-high" &&
            CursorDict["中档执行"].Model == "claude-4.6-sonnet-medium-thinking" &&
            CursorDict["旧前端高档"].Model == "claude-sonnet-4-6-thinking-high" &&
            CursorDict.Values.All(Member => Member.Effort == ""), "V2.2 review persists exact Cursor IDs for both real model tiers and guessed UI ID");
        var Invalid = await SendReviewJsonAsync(Http, HttpMethod.Post, PathValue,
            new { workspaceId = "review-preflight-ws", members = new object[] { Coordinator, CursorMembers[0] with { effort = "max" } } }, HttpStatusCode.BadRequest);
        Check(Invalid.GetProperty("code").GetString() == "unsupported_model_thinking" &&
            Formations.List().Count == 2 && Store.ListGroups().Count == 2, "V2.2 review invalid Cursor combination creates no run or group");

        void CheckProjectError(JsonElement Error, string Member, string InstanceId)
        {
            string message = Error.GetProperty("message").GetString()!;
            Check(message.Contains(Member) && message.Contains(InstanceId) && message.Contains(workspace) && message.Contains("登记") &&
                Formations.List().Count == 0 && Store.ListGroups().Count == 0, "V2.2 review unregistered project rejects before any write " + InstanceId);
        }

        void WriteDshProject(string PathValue) => File.WriteAllText(dshPath, JsonSerializer.Serialize(new
        {
            unit = new { version = 2 },
            global = new { defaultWorkspaceId = "fixture", workspaceIds = new[] { "fixture" }, archivedSessionIds = Array.Empty<string>() },
            tables = new { workspaces = new { fixture = new { title = "Fixture", path = PathValue, sessionIds = Array.Empty<string>() } } }
        }));
    }

    #endregion

    #region Imported history and subagent cards

    private static async Task TestV22ReviewSubagentsAsync(string Root, Action<bool, string> Check)
    {
        var Now = DateTimeOffset.UtcNow;
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "v22-review-subagents.sqlite"));
        Store.SaveWorkspace(new("review-subagents-ws", "子智能体卡片", Root, false, null, Now, Now));
        string formationRoot = Path.Combine(Root, "v22-review-active-formation");
        var Formations = new FormationStore(formationRoot);
        var Relay = new RelayStore(Path.Combine(Root, "v22-review-active-relay"));
        using var Provider = new ReviewProvider(Root);
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => new ManagerSettings(), Relay: Relay, Formations: Formations);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        foreach (bool reversed in new[] { false, true })
        {
            string threadId = reversed ? "review-native-3" : "review-native-2";
            var Spawn = CodexFrame("z-spawn", "spawnAgent", threadId, "running", null);
            var Wait = CodexFrame("a-wait", "wait", threadId, "completed", "原生结果已返回");
            Provider.ImportedItemList = reversed ? [Wait, Spawn] : [Spawn, Wait];
            var Mounted = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "review-subagents-ws", provider = "codex", instanceId = "primary", externalSessionId = threadId }, HttpStatusCode.Created);
            string seatId = Mounted.GetProperty("seat").GetProperty("id").GetString()!;
            var ItemList = Store.ListItems(seatId);
            Check(ItemList.Select(Item => Item.ItemId).SequenceEqual(Provider.ImportedItemList.Select(Item => Item.ItemId)) &&
                ItemList.Select(Item => Item.Seq).SequenceEqual([1L, 2L]) && Store.CurrentWatermark(seatId) == 0,
                "V2.2 review preserves provider history order and leaves event watermark independent");
            var Cards = await ReadCardsAsync(seatId);
            Check(Cards.Cards.Single() is { Id: "native:z-spawn", State: eWorkbenchSubagentCardState.Completed, OutputPreview: "原生结果已返回" },
                "V2.2 review native completion survives arrival before or after spawn");
        }

        var Run = Formations.Create(new() { SetupOnly = true, Theme = "关联派单", MemberList =
        [
            new() { Role = eFormationRole.Coordinator, InstanceId = "primary", DisplayName = "统筹" },
            new() { Role = eFormationRole.Executor, InstanceId = "cursor", DisplayName = "执行" },
            new() { Role = eFormationRole.Reviewer, InstanceId = "claude", DisplayName = "审核" }
        ] });
        string executorId = Run.MemberList.Single(Member => Member.Role == eFormationRole.Executor).Id;
        var Attempt = new FormationAttempt
        {
            Id = "attempt-1", MemberId = executorId, ControllerInstanceId = "primary",
            ControllerSessionId = "formation-controller", RequestId = "formation-request", State = eFormationAttemptState.Running
        };
        Run.TaskList.Add(new() { Id = "task-1", Title = "实际派单", State = eFormationTaskState.Running, AttemptList = [Attempt] });
        PersistRun();
        var Channel = new RelayChannel { MainInstance = new() { Id = "primary" }, MainThreadId = "formation-controller", WorkerInstance = new() { Id = "cursor" } };
        typeof(RelayChannel).GetProperty("FormationRunId")!.SetValue(Channel, Run.Id);
        var RelayTask = new RelayTask { Id = "review-linked-relay", RequestKey = "primary/formation-controller/formation-request", State = eRelayState.Running, Channel = Channel };
        Relay.Save(RelayTask);
        Store.SaveGroup(new("review-active-group", "review-subagents-ws", eWorkbenchGroupKind.Formation, Run.Theme, Run.Id, false, Now, Now));
        foreach (var Member in Run.MemberList)
        {
            string id = Member.Role.ToString().ToLowerInvariant();
            var eProvider = Member.Role == eFormationRole.Coordinator ? eWorkbenchProviderKind.Codex :
                Member.Role == eFormationRole.Executor ? eWorkbenchProviderKind.Cursor : eWorkbenchProviderKind.Claude;
            Store.SaveSeat(new(id, "review-active-group", "review-subagents-ws", eProvider, Member.InstanceId,
                Member.Role == eFormationRole.Coordinator ? "formation-controller" : null, Member.DisplayName, "", "",
                eWorkbenchSeatOwner.Formation, Member.Id, false, 0, Now, Now));
        }
        var ByKey = await ReadCardsAsync("coordinator");
        Check(ByKey.RunningCount == 1 && ByKey.TotalCount == 2 &&
            ByKey.Cards.Single(Item => Item.SeatId == "reviewer") is { State: eWorkbenchSubagentCardState.Idle, Stage: "空闲" },
            "V2.2 review correlates pre-receipt Relay by request key and shows idle reviewer");
        Attempt.RelayId = RelayTask.Id;
        Attempt.RequestId = "legacy-request";
        PersistRun();
        var ById = await ReadCardsAsync("coordinator");
        Check(ById.RunningCount == 1 && ById.TotalCount == 2 && ById.Cards.All(Card => Card.Source == eWorkbenchSubagentSource.Formation),
            "V2.2 review keeps one running card when the persisted Relay ID takes over");

        async Task<WorkbenchSeatSubagentsResponse> ReadCardsAsync(string Id) =>
            (await GetJsonAsync(Http, $"api/v1/seats/{Id}/subagents")).Deserialize<WorkbenchSeatSubagentsResponse>(WorkbenchWireJson.Options)!;

        WorkbenchTranscriptItem CodexFrame(string Id, string Tool, string ThreadId, string Status, string? Message)
        {
            var Frame = JsonSerializer.SerializeToElement(new
            {
                type = "collabAgentToolCall", id = Id, tool = Tool, status = "completed", prompt = "测试",
                senderThreadId = ThreadId, receiverThreadIds = new[] { "child" }, agentsStates = new { child = new { status = Status, message = Message } }
            });
            return (WorkbenchTranscriptItem)WorkbenchInternalType("CodexWorkbenchStream").GetMethod("ReadItem")!
                .Invoke(null, [Frame, "placeholder", "turn", true, Now])!;
        }

        void PersistRun() => SettingsStore.AtomicWrite(Path.Combine(formationRoot, "formations.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { RunList = new[] { Run } }));
    }

    private static Type WorkbenchInternalType(string Name) =>
        typeof(WorkbenchRuntime).Assembly.GetType("CodexInstanceManager.Workbench." + Name, throwOnError: true)!;

    #endregion
}
