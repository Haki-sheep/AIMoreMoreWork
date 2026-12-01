using System.Text.Json;
using System.Globalization;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private readonly FormationService? Formation;
    private readonly SemaphoreSlim FormationGate = new(1, 1);
    private readonly HashSet<string> FormationLifecycleHashList = new(StringComparer.Ordinal);
    private sealed record FormationSeatPlan(WorkbenchSeatSession? Previous, WorkbenchSeatSession Seat, bool Rebound, bool ImportHistory);

    private async Task<WorkbenchFormationsResponse> ListFormationsAsync(CancellationToken Cancellation)
    {
        List<FormationRun> RunList;
        List<FormationTemplate> TemplateList;
        if (Formations is not null) (RunList, TemplateList) = Formations.Snapshot();
        else if (Formation is not null)
        {
            RunList = (List<FormationRun>)await ExecuteFormationAsync("list", new { }, Cancellation).ConfigureAwait(false);
            TemplateList = (List<FormationTemplate>)await ExecuteFormationAsync("templates", new { }, Cancellation).ConfigureAwait(false);
        }
        else (RunList, TemplateList) = ([], []);

        Dictionary<string, string> GroupDict;
        lock (SeatGate)
            GroupDict = Store.ListGroups().Where(Group => Group.FormationRunId is not null)
                .GroupBy(Group => Group.FormationRunId!, StringComparer.Ordinal)
                .ToDictionary(Group => Group.Key, Group => Group.First().Id, StringComparer.Ordinal);
        return new(RunList.Where(Run => !Run.Archived && !Run.RemovedFromView && !Run.CardDeleted)
            .Select(Run => SummarizeFormation(Run, GroupDict.GetValueOrDefault(Run.Id))).ToList(),
            TemplateList.Select(Template => new WorkbenchFormationTemplateSummary(Template.Id, Template.Name, Template.Version,
                Template.MaxParallel, Template.MemberList.Count)).ToList(),
            [DescribePreset("basic", "基础编队", "一位统筹和一位执行者"),
                DescribePreset("reviewed", "带审核编队", "一位统筹、两位执行者和一位审核者")]);
    }

    private async Task<WorkbenchCreateFormationResponse> CreateFormationAsync(JsonElement Body, CancellationToken Cancellation)
    {
        var FormationService = RequireFormationService();
        string WorkspaceId = RequiredText(Body, "workspaceId");
        if (Field(Body, "members") is { ValueKind: JsonValueKind.Array } Members)
        {
            foreach (var Member in Members.EnumerateArray())
            {
                EnumValue<eFormationRole>(RequiredText(Member, "role"), "role");
                if (OptionalText(Member, "dispatchMode") is { } Mode) EnumValue<eFormationDispatchMode>(Mode, "dispatchMode");
            }
        }
        var Input = Body.Deserialize<WorkbenchCreateFormationRequest>(WorkbenchWireJson.Options)!;
        string Requirement = Input.Requirement?.Trim() ?? "";
        WorkbenchCreateFormationResponse Linked;
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            var Workspace = RequireWorkspace(WorkspaceId);
            string Theme = Input.Theme?.Trim() ?? "";
            if (Theme.Length == 0 && Requirement.Length != 0) Theme = "编队 " + DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            if (Input.TemplateId is not null && Input.Members is { Count: > 0 })
                throw BadRequest("模板和自定义席位只能指定一项");

            FormationTemplate? Template = Input.TemplateId is null ? null
                : await FindFormationTemplateAsync(Required(Input.TemplateId, "templateId"), Cancellation).ConfigureAwait(false);
            string? DefaultInstance = Input.CoordinatorInstanceId;
            List<FormationMember> MemberList;
            if (Template is not null) MemberList = Template.MemberList;
            else if (Input.Members is { Count: > 0 } MemberInputList)
            {
                DefaultInstance ??= MemberInputList.FirstOrDefault(Member => Member.Role == eFormationRole.Coordinator)?.InstanceId;
                MemberList = MemberInputList.Select(Member => new FormationMember
                {
                    Role = Member.Role,
                    DisplayName = Member.DisplayName ?? "",
                    InstanceId = Member.InstanceId ?? DefaultInstance ?? PrimaryInstanceId(),
                    Model = Member.Model ?? (Member.Role == eFormationRole.Coordinator ? Input.Model ?? "" : ""),
                    Effort = Member.Effort ?? (Member.Role == eFormationRole.Coordinator ? Input.Effort ?? "" : ""),
                    SessionId = Member.SessionId ?? "",
                    DispatchMode = Member.DispatchMode ?? eFormationDispatchMode.Session,
                    FollowCoordinator = Member.FollowCoordinator ?? false,
                    SubagentMax = Member.SubagentMax ?? 0
                }).ToList();
            }
            else MemberList = FormationPresets.Members(Input.Preset ?? "basic", DefaultInstance ?? PrimaryInstanceId(),
                Input.Model ?? "", Input.Effort ?? "");

            foreach (var Member in MemberList)
            {
                bool usesCwd = SeatProviders.For(Member.InstanceId).UsesCwd;
                bool native = Member.DispatchMode == eFormationDispatchMode.Native;
                Member.Project = !native && !usesCwd ? Workspace.RootPath : "";
                Member.Cwd = !native && usesCwd ? Workspace.RootPath : "";
            }
            await FormationService.ValidateWorkbenchProjectsAsync(MemberList, Cancellation).ConfigureAwait(false);
            await ResolveFormationModelsAsync(MemberList, Cancellation).ConfigureAwait(false);
            if (MemberList.FirstOrDefault(Member => Member.Role == eFormationRole.Coordinator) is { } Coordinator &&
                SeatProviders.IsExternal(Coordinator.InstanceId) && FormationProvider(Coordinator.InstanceId) is { } eProvider &&
                (await FindTargetAsync(eProvider, Coordinator.InstanceId, Cancellation).ConfigureAwait(false))?.Availability != eWorkbenchAvailability.Ready)
                throw Conflict("所选统筹 Agent 未连接，请刷新本机 Agent 后重试");

            var Request = new FormationCreate
            {
                SetupOnly = Requirement.Length == 0, Theme = Theme, Requirement = Requirement, Context = Input.Context ?? "",
                MaxParallel = Input.MaxParallel ?? Template?.MaxParallel ?? 3, MemberList = MemberList
            };
            var Run = (FormationRun)await ExecuteFormationAsync("create", new { operation_id = NewId(), formation = Request }, Cancellation).ConfigureAwait(false);
            Linked = await LinkFormationAsync(Run, Workspace.Id, Cancellation).ConfigureAwait(false);
        }
        finally { FormationGate.Release(); }
        if (Requirement.Length == 0) return Linked;
        var Controller = Linked.Seats.Single(Seat => Seat.Owner == eWorkbenchSeatOwner.Workbench);
        try
        {
            var Message = WorkbenchWireJson.ToElement(new { clientRequestId = "formation-start:" + Linked.Formation.RunId, prompt = Requirement });
            var Queued = await QueueMessageAsync(Controller.Id, Message, Lifetime.Token).ConfigureAwait(false);
            return Linked with { Seats = Linked.Seats.Select(Seat => Seat.Id == Controller.Id ? Queued.Seat : Seat).ToList() };
        }
        catch (Exception Error) when (Error is ApiError or IOException or InvalidOperationException)
        {
            return Linked with { StartupError = "编队需求已保存，发送未入队：" + Error.Message };
        }
    }

    private async Task ResolveFormationModelsAsync(List<FormationMember> MemberList, CancellationToken Cancellation)
    {
        var CursorMemberList = MemberList.Where(Member => Member.DispatchMode != eFormationDispatchMode.Native &&
            FormationProvider(Member.InstanceId) == eWorkbenchProviderKind.Cursor && (Member.Model.Length != 0 || Member.Effort.Length != 0)).ToList();
        if (CursorMemberList.Count == 0) return;
        if (!ProviderDict.TryGetValue(eWorkbenchProviderKind.Cursor, out var Provider) || Provider is not IWorkbenchFormationModelResolver Resolver)
            throw new ApiError(400, "unsupported_model_thinking", "无法读取 Cursor 原生模型目录，请检查 Cursor CLI 后重试");

        var Settings = LoadSettings();
        var ModelDict = new Dictionary<(string InstanceId, string Model, string Effort), string>();
        foreach (var Member in CursorMemberList)
        {
            var Key = (Member.InstanceId, Member.Model, Member.Effort);
            if (!ModelDict.TryGetValue(Key, out string? model))
            {
                try
                {
                    model = await Resolver.ResolveFormationModelAsync(Settings, Member.InstanceId, Member.Model.Trim(),
                        Member.Effort.Trim(), Cancellation).ConfigureAwait(false);
                }
                catch (Exception Error) when (Error is IOException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
                {
                    throw new ApiError(400, "unsupported_model_thinking", "无法核对 Cursor 原生模型目录，请检查 Cursor CLI 后重试");
                }
                if (string.IsNullOrEmpty(model))
                    throw new ApiError(400, "unsupported_model_thinking",
                        $"Cursor 席位 {Member.DisplayName} 的模型 {Member.Model} 与档位 {Member.Effort} 未在原生目录登记");
                ModelDict.Add(Key, model);
            }
            Member.Model = model;
            Member.Effort = "";
        }
    }

    private async Task<WorkbenchCreateFormationResponse> AttachFormationAsync(string RunId, string WorkspaceId, CancellationToken Cancellation)
    {
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            RequireWorkspace(WorkspaceId);
            return await LinkFormationAsync(await FindFormationAsync(RunId, Cancellation).ConfigureAwait(false), WorkspaceId, Cancellation).ConfigureAwait(false);
        }
        finally { FormationGate.Release(); }
    }

    private async Task<WorkbenchCreateFormationResponse> LinkFormationAsync(FormationRun Run, string WorkspaceId, CancellationToken Cancellation, string? MemberId = null)
    {
        RequireWritableFormation(Run);
        WorkbenchThreadGroup Group;
        List<FormationSeatPlan> PlanList;
        string Cwd;
        lock (SeatGate)
        {
            var ExistingGroup = FindFormationGroup(Run.Id);
            var Workspace = RequireWorkspace(ExistingGroup?.WorkspaceId ?? WorkspaceId);
            Cwd = ExistingGroup is null ? Workspace.RootPath : FormationWorkingDirectory(ExistingGroup, Workspace);
            CheckFormationWorkspace(Run, Cwd);
            var Now = DateTimeOffset.UtcNow;
            Group = ExistingGroup ?? new(NewId(), Workspace.Id, eWorkbenchGroupKind.Formation, Run.Theme, Run.Id, false, Now, Now);
            var PreviousDict = Store.ListSeats(Group.Id).Where(Seat => Seat.FormationMemberId is not null)
                .ToDictionary(Seat => Seat.FormationMemberId!, StringComparer.Ordinal);
            PlanList = Run.MemberList.Where(Member => MemberId is null || Member.Id == MemberId).Select(Member =>
            {
                var Previous = PreviousDict.GetValueOrDefault(Member.Id);
                var Seat = ProjectMember(Previous ?? new(NewId(), Group.Id, Group.WorkspaceId, eWorkbenchProviderKind.Codex, "", null, "", "", "",
                    eWorkbenchSeatOwner.Formation, Member.Id, false, 0, Now, Now, WorkingDirectory: Cwd), Member);
                bool rebound = Previous is not null && !SameNativeBinding(Previous, Seat);
                bool running = Previous is not null && (Previous.Running || TurnDict.ContainsKey(Previous.Id));
                if (rebound && running) throw Conflict("统筹或成员正在运行 请等待本轮结束后同步新绑定");
                bool importHistory = !running && Seat.ExternalSessionId is not null && (Previous is null || rebound || Store.ListItems(Previous.Id).Count == 0);
                return new FormationSeatPlan(Previous, Seat, rebound, importHistory);
            }).ToList();
            if (MemberId is not null && PlanList.Count == 0) throw Conflict("编队席位已移除");
        }
        if (PlanList.Any(Plan => Plan.Previous is null && CanManagePermissions(Plan.Seat.Provider)))
        {
            var eDefaultMode = ReadPreferences().DefaultPermissionMode;
            PlanList = (await Task.WhenAll(PlanList.Select(async Plan =>
            {
                if (Plan.Previous is not null) return Plan;
                var Seat = Plan.Seat;
                var eMode = await ReadInitialPermissionModeAsync(Seat.Provider, Seat.InstanceId, Cancellation, eDefaultMode).ConfigureAwait(false);
                return Plan with { Seat = Seat with { PermissionMode = eMode } };
            })).ConfigureAwait(false)).ToList();
        }
        var HistoryList = await Task.WhenAll(PlanList.Select(Plan => Plan.ImportHistory ? LoadFormationHistoryAsync(Plan.Seat, Cancellation)
            : Task.FromResult<List<WorkbenchTranscriptItem>?>(null))).ConfigureAwait(false);
        return await WithFormationRunAsync(Run.Id, Current =>
        {
            RequireWritableFormation(Current);
            lock (SeatGate)
            {
                var Workspace = RequireWorkspace(Group.WorkspaceId);
                var Existing = FindFormationGroup(Run.Id);
                string Directory = Existing is null ? Workspace.RootPath : FormationWorkingDirectory(Existing, Workspace);
                if (!SameWorkspacePath(Cwd, Directory)) throw Conflict("编队工作目录已变化，请重新挂载");
                CheckFormationWorkspace(Current!, Directory);
                if ((MemberId is null && Current!.MemberList.Count != PlanList.Count) || PlanList.Any(Plan =>
                    Current!.MemberList.Find(Member => Member.Id == Plan.Seat.FormationMemberId) is not { } Member || ProjectMember(Plan.Seat, Member) != Plan.Seat))
                    throw Conflict("原生编队席位已变化 请重新挂载或发送");
                var EventList = new List<WorkbenchEventEnvelope>();
                var Result = Atomic(() =>
                {
                    var Latest = FindFormationGroup(Run.Id);
                    if (Latest is null || Latest.Archived)
                        Latest = Store.SaveGroup((Latest ?? Group) with { Archived = false, UpdatedAt = DateTimeOffset.UtcNow });
                    for (int i = 0; i < PlanList.Count; i++) ApplyFormationSeat(PlanList[i], HistoryList[i], EventList);
                    return new WorkbenchCreateFormationResponse(SummarizeFormation(Current!, Latest.Id), Latest, Store.ListSeats(Latest.Id));
                });
                PublishEvents(EventList);
                return Result;
            }
        }, Cancellation).ConfigureAwait(false);
    }

    private string FormationWorkingDirectory(WorkbenchThreadGroup Group, WorkbenchWorkspace Workspace) =>
        Store.ListSeats(Group.Id).FirstOrDefault()?.WorkingDirectory ?? Workspace.RootPath;

    private static WorkbenchSeatSession ProjectMember(WorkbenchSeatSession Seat, FormationMember Member)
    {
        var eProvider = FormationProvider(Member.InstanceId) ?? eWorkbenchProviderKind.Codex;
        string? externalId = EmptyAsNull(Member.SessionId);
        string defaultTitle = FormationStore.RoleName(Member.Role) + " · " + Member.DisplayName;
        string Directory = SeatProviders.For(Member.InstanceId).UsesCwd ? Member.Cwd : Member.Project;
        bool sameBinding = Seat.FormationMemberId == Member.Id && Seat.Provider == eProvider &&
            Seat.InstanceId == Member.InstanceId && Seat.ExternalSessionId == externalId;
        bool customized = sameBinding && Seat.Title.Length != 0 && (Seat.FormationTitleCustomized ?? Seat.Title != defaultTitle);
        return Seat with
        {
            Provider = eProvider, InstanceId = Member.InstanceId, ExternalSessionId = externalId,
            Title = customized ? Seat.Title : defaultTitle, Model = Member.Model, Thinking = Member.Effort,
            FormationTitleCustomized = customized,
            NativeFormationSeat = Member.DispatchMode == eFormationDispatchMode.Native,
            WorkingDirectory = Path.IsPathFullyQualified(Directory) ? Directory : Seat.WorkingDirectory,
            Owner = Member.Role == eFormationRole.Coordinator ? eWorkbenchSeatOwner.Workbench : eWorkbenchSeatOwner.Formation
        };
    }

    private static bool SameNativeBinding(WorkbenchSeatSession Left, WorkbenchSeatSession Right) =>
        Left.Provider == Right.Provider && Left.InstanceId == Right.InstanceId && Left.ExternalSessionId == Right.ExternalSessionId;

    private async Task<List<WorkbenchTranscriptItem>?> LoadFormationHistoryAsync(WorkbenchSeatSession Seat, CancellationToken Cancellation)
    {
        if (!ProviderDict.TryGetValue(Seat.Provider, out var Provider)) return null;
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try { return await Provider.LoadHistoryAsync(LoadSettings(), Seat, Deadline.Token).ConfigureAwait(false); }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning("Workbench formation seat {0} history: {1}", Seat.Id, Error.Message);
            return null;
        }
    }

    private void ApplyFormationSeat(FormationSeatPlan Plan, List<WorkbenchTranscriptItem>? Items, List<WorkbenchEventEnvelope> EventList)
    {
        var Previous = Plan.Previous is null ? null : RequireSeat(Plan.Previous.Id);
        if (Previous is not null && !SameNativeBinding(Previous, Plan.Previous!)) throw Conflict("挂载期间会话绑定已变化 请重试");
        var Seat = Plan.Seat with { Running = Previous?.Running ?? false, LastSeq = Previous?.LastSeq ?? 0, UpdatedAt = Previous?.UpdatedAt ?? Plan.Seat.UpdatedAt };
        if (Plan.Rebound && (Seat.Running || TurnDict.ContainsKey(Seat.Id))) throw Conflict("原席位仍在运行 暂不能同步换绑");
        bool replaceItems = Plan.Rebound || (Items is { Count: > 0 } && !Seat.Running && Store.ListItems(Seat.Id).Count == 0);
        if (replaceItems)
        {
            if (Plan.Rebound && Previous is not null && Store is WorkbenchSessionStore Database) Database.ResetReceiptsForRebind(Previous);
            if (Plan.Rebound)
            {
                Store.SavePlan(Seat.Id, null);
                Store.SaveContextUsage(Seat.Id, null);
            }
            Store.SaveSeat(Seat with { UpdatedAt = DateTimeOffset.UtcNow });
            ReplaceSeatHistory(Seat.Id, Items ?? []);
            EventList.Add(Append(Seat.Id, "", "", WorkbenchEventTypes.Snapshot, (seq, _) =>
            {
                var History = ReadHistory(Seat.Id);
                return WorkbenchWireJson.ToElement(History with { Seat = History.Seat with { LastSeq = seq }, WatermarkSeq = seq });
            }));
        }
        else if (Previous is null) Store.SaveSeat(Seat);
        else if (Previous != Seat) RecordSeat(Seat, EventList);
    }

    private static void CheckFormationWorkspace(FormationRun Run, string RootPath)
    {
        var Coordinator = Run.MemberList.Single(Member => Member.Role == eFormationRole.Coordinator);
        string Directory = SeatProviders.For(Coordinator.InstanceId).UsesCwd ? Coordinator.Cwd : Coordinator.Project;
        if (Path.IsPathFullyQualified(Directory) && !ManagerPaths.Same(Directory, RootPath))
            throw Conflict("统筹会话的工作目录与工作区不匹配");
    }

    internal async Task SendExternalFormationMessageAsync(string RunId, FormationMember Controller, string Prompt, CancellationToken Cancellation)
    {
        WorkbenchSeatSession Seat;
        string Cwd;
        lock (SeatGate)
        {
            var Group = FindFormationGroup(RunId) ?? throw new InvalidOperationException("请先在工作台打开此编队");
            Seat = Store.ListSeats(Group.Id).Single(Item => Item.FormationMemberId == Controller.Id);
            if (Group.Archived || Controller.SessionId != Seat.ExternalSessionId || Controller.InstanceId != Seat.InstanceId)
                throw new InvalidOperationException("工作台统筹会话绑定已变化");
            if (Seat.Archived)
                throw new WorkbenchSessionBusyException(Seat.InstanceId, Controller.SessionId, "archived", "统筹会话已单独归档，恢复后才能发送通知");
            Cwd = SeatWorkingDirectory(Seat);
        }
        string requestId = Guid.NewGuid().ToString("D");
        string holder = "formation-message:" + requestId;
        if (!WorkbenchLeaseRegistry.TryAcquireExternalSend(Seat.InstanceId, Controller.SessionId, holder, out string conflict))
            throw new WorkbenchSessionBusyException(Seat.InstanceId, Controller.SessionId, conflict, "统筹会话忙或有待核对的投递 " + conflict);
        try
        {
            using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var Provider = RequireProvider(Seat.Provider);
            await RequireNativeCursorPermissionAsync(Seat, Seat.PermissionMode, Deadline.Token).ConfigureAwait(false);
            var Request = new WorkbenchSendRequest(Seat.Id, requestId, Prompt, Seat.Model, Seat.Thinking, Cwd) { PermissionMode = Seat.PermissionMode };
            var Receipt = await Provider.SendMessageAsync(LoadSettings(), Seat, Request, _ => Task.CompletedTask, Deadline.Token).ConfigureAwait(false);
            if (Receipt.ClientRequestId != requestId || Receipt.SeatId != Seat.Id || Receipt.State != eWorkbenchCommandState.Completed)
                throw new IOException("统筹消息未确认完成 " + Receipt.ErrorMessage);
        }
        finally { WorkbenchLeaseRegistry.ReleaseExternalSend(Seat.InstanceId, Controller.SessionId, holder); }
    }

    private FormationRun? ReadFormationRun(string RunId) => Formations is not null
        ? Formations.Read(Database => Database.RunList.Find(Run => Run.Id == RunId)) : Formation?.FindWorkbenchRun(RunId);

    private async Task<T> WithFormationRunAsync<T>(string RunId, Func<FormationRun?, T> Use, CancellationToken Cancellation)
    {
        if (Formation is not null) return await Formation.WithWorkbenchRunAsync(RunId, Use, Cancellation).ConfigureAwait(false);
        Cancellation.ThrowIfCancellationRequested();
        return Use(ReadFormationRun(RunId));
    }

    private static void RequireWritableFormation(FormationRun? Run)
    {
        if (Run is null || Run.CardDeleted || Run.RemovedFromView) throw Conflict("原生编队已移除或删除");
        if (Run.Archived) throw Conflict("原生编队已归档 请先取消归档");
        if (Run.LifecycleOperation is { Completed: false }) throw Conflict("原生编队会话操作尚未完成");
    }

    private async Task<WorkbenchFormationSummary> ApplyFormationActionAsync(string RunId, string Action, CancellationToken Cancellation)
    {
        RequireFormationService();
        if (Action is not ("pause" or "resume" or "archive" or "unarchive")) throw BadRequest("编队操作必须是 pause、resume、archive 或 unarchive");
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try { return await ApplyFormationActionCoreAsync(RunId, Action, Cancellation).ConfigureAwait(false); }
        finally { FormationGate.Release(); }
    }

    private async Task<WorkbenchFormationSummary> ApplyFormationActionCoreAsync(string RunId, string Action, CancellationToken Cancellation)
    {
        RequireFormationService();
        bool lifecycle = Action is "archive" or "unarchive";
        try
        {
            var Initial = await FindFormationAsync(RunId, Cancellation).ConfigureAwait(false);
            if (lifecycle && (Initial.Archived != (Action == "archive") || Initial.LifecycleOperation is { Completed: false }))
            {
                lock (SeatGate)
                {
                    if (FindFormationGroup(RunId) is { } Group && Store.ListSeats(Group.Id).Any(Seat => Seat.Running || TurnDict.ContainsKey(Seat.Id)))
                        throw Conflict("编队仍有进行中的工作台轮次");
                    FormationLifecycleHashList.Add(RunId);
                }
                var Plan = (FormationLifecyclePlan)await ExecuteFormationAsync("lifecycle-preview", new { run_id = RunId, action = Action }, Cancellation).ConfigureAwait(false);
                await ExecuteFormationAsync(Action, new
                {
                    run_id = RunId, operation_id = EmptyAsNull(Plan.ResumeOperationId) ?? NewId(), plan_token = Plan.Token
                }, Cancellation).ConfigureAwait(false);
            }
            else if (!lifecycle) await ExecuteFormationAsync(Action, new { run_id = RunId, operation_id = NewId() }, Cancellation).ConfigureAwait(false);

            var Run = await FindFormationAsync(RunId, Cancellation).ConfigureAwait(false);
            lock (SeatGate)
            {
                var Group = FindFormationGroup(RunId);
                if (Group is not null && Group.Archived != Run.Archived) Store.SaveGroup(Group with { Archived = Run.Archived, UpdatedAt = DateTimeOffset.UtcNow });
                return SummarizeFormation(Run, Group?.Id);
            }
        }
        finally
        {
            if (lifecycle) lock (SeatGate) FormationLifecycleHashList.Remove(RunId);
        }
    }

    private WorkbenchThreadGroup? FindFormationGroup(string RunId) => Store.ListGroups().Find(Group => Group.FormationRunId == RunId);

    private string PrimaryInstanceId() => LoadSettings().InstanceList.Single(Profile => Profile.IsPrimary).Id;

    private async Task<FormationTemplate> FindFormationTemplateAsync(string TemplateId, CancellationToken Cancellation)
    {
        var TemplateList = Formations?.ListTemplates() ?? (List<FormationTemplate>)await ExecuteFormationAsync("templates", new { }, Cancellation).ConfigureAwait(false);
        return TemplateList.Find(Template => Template.Id == TemplateId) ?? throw NotFound("编队模板不存在 " + TemplateId);
    }

    private async Task<FormationRun> FindFormationAsync(string RunId, CancellationToken Cancellation)
    {
        if (Formations is not null) return Formations.List().Find(Run => Run.Id == RunId && !Run.CardDeleted) ?? throw NotFound("编队不存在 " + RunId);
        var RunList = (List<FormationRun>)await ExecuteFormationAsync("list", new { }, Cancellation).ConfigureAwait(false);
        return RunList.Find(Run => Run.Id == RunId && !Run.CardDeleted) ?? throw NotFound("编队不存在 " + RunId);
    }

    private FormationService RequireFormationService() => Formation ?? throw new ApiError(503, "formation_unavailable", "工作台未接入编队服务");

    private Task<object> ExecuteFormationAsync(string Action, object Arguments, CancellationToken Cancellation) =>
        RequireFormationService().ExecuteAsync(Action, FormationService.Output(Arguments), FormationCaller.Operator(), Cancellation);

    private static WorkbenchFormationPresetSummary DescribePreset(string Id, string Name, string Description) =>
        new(Id, Name, Description, FormationPresets.Members(Id, "").Select(Member => Member.Role).ToList());

    private static WorkbenchFormationSummary SummarizeFormation(FormationRun Run, string? GroupId)
    {
        var Attempts = Run.TaskList.SelectMany(Task => Task.AttemptList).ToLookup(Attempt => Attempt.MemberId);
        var Members = Run.MemberList.Select(Member =>
        {
            var AttemptList = Attempts[Member.Id];
            return new WorkbenchFormationMemberSummary(Member.Id, Member.Role, Member.DisplayName, Member.InstanceId,
                FormationProvider(Member.InstanceId), Member.Model, Member.Effort, EmptyAsNull(Member.SessionId), Member.DispatchMode,
                AttemptList.Any(ObservedFormationAttemptRunning), AttemptList.LastOrDefault()?.Id);
        }).ToList();
        return new(Run.Id, Run.Theme, Run.State, Run.Status, Run.SetupOnly, Run.Archived, Run.MaxParallel, Members.Count,
            Attempts.SelectMany(Item => Item).Count(ObservedFormationAttemptRunning), GroupId, Run.CreatedAt, Members,
            Run.RevisionList.LastOrDefault()?.Requirement ?? "");
    }

    private static bool ObservedFormationAttemptRunning(FormationAttempt Attempt) =>
        Attempt.State is eFormationAttemptState.Dispatching or eFormationAttemptState.Running or eFormationAttemptState.AwaitingStop;

    private static eWorkbenchProviderKind? FormationProvider(string InstanceId) => SeatProviders.For(InstanceId).Id switch
    {
        ClaudeRelayRunner.InstanceId => eWorkbenchProviderKind.Claude,
        CursorRelayRunner.InstanceId => eWorkbenchProviderKind.Cursor,
        DshRelayRunner.InstanceId => eWorkbenchProviderKind.Dsh,
        AntigravityRelayRunner.InstanceId => eWorkbenchProviderKind.Antigravity,
        _ => string.IsNullOrWhiteSpace(InstanceId) ? null : eWorkbenchProviderKind.Codex
    };

    private static string? EmptyAsNull(string Value) => Value.Length == 0 ? null : Value;
}
