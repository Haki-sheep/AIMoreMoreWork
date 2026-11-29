using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    #region Seat, Relay and formation

    private WorkbenchSeatSubagentsResponse BuildSeatSubagents(string SeatId)
    {
        WorkbenchSeatSession Seat;
        WorkbenchThreadGroup Group;
        List<WorkbenchTranscriptItem> ToolList;
        List<WorkbenchSeatSession> MemberList;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            Group = RequireGroup(Seat.GroupId);
            ToolList = Store is WorkbenchSessionStore Database ? Database.ListToolItems(SeatId) : Store.ListItems(SeatId);
            MemberList = Group.Kind == eWorkbenchGroupKind.Formation ? Store.ListSeats(Group.Id) : [];
        }
        var CardList = ReadNativeSubagents(Seat, ToolList);
        var RelayTaskList = Relay is not null && !string.IsNullOrWhiteSpace(Seat.ExternalSessionId)
            ? Relay.ListWorkbenchSeatTasks(Seat.InstanceId, Seat.ExternalSessionId) : [];
        var LinkedRelayHashList = new HashSet<string>(StringComparer.Ordinal);
        if (MemberList.Count > 1)
        {
            var Run = Group.FormationRunId is { Length: > 0 } RunId ? ReadFormationRun(RunId) : null;
            foreach (var Member in MemberList)
                if (Member.Id != SeatId) CardList.Add(ReadFormationSubagent(Run, Member, RelayTaskList, LinkedRelayHashList));
        }
        CardList.AddRange(RelayTaskList.Where(TaskItem => !LinkedRelayHashList.Contains(TaskItem.Id)).Select(ReadRelaySubagent));
        return new(SeatId, CardList.Count(Card => Card.State == eWorkbenchSubagentCardState.Running), CardList.Count,
            CardList.OrderBy(Card => Card.State != eWorkbenchSubagentCardState.Running).ThenByDescending(Card => Card.UpdatedAt)
                .ThenBy(Card => Card.Id, StringComparer.Ordinal).ToList(), DateTimeOffset.UtcNow);
    }

    private static WorkbenchSeatSubagentCard ReadRelaySubagent(RelayTask TaskItem)
    {
        var Channel = TaskItem.Channel;
        var eProvider = InferProviderKind(Channel.WorkerInstance.Id);
        var eState = TaskItem switch
        {
            { Outcome: "failed" } or { State: eRelayState.TimedOut } => eWorkbenchSubagentCardState.Failed,
            _ when RelayLimits.IsBlocked(TaskItem.State, TaskItem.Outcome, TaskItem.ProgressStage) => eWorkbenchSubagentCardState.Attention,
            { State: eRelayState.Sending or eRelayState.Running or eRelayState.Recovering } => eWorkbenchSubagentCardState.Running,
            { State: eRelayState.Cancelled } => eWorkbenchSubagentCardState.Attention,
            _ => eWorkbenchSubagentCardState.Completed
        };
        return new("relay:" + TaskItem.Id, eWorkbenchSubagentSource.Relay, eState,
            CliWorkbenchJson.Or(Preview(TaskItem.Title, 56), "联调子任务"), CliWorkbenchJson.Or(Channel.WorkerInstance.Name, Channel.WorkerInstance.Id),
            eProvider, SubagentAvatar(eProvider), RelayLimits.StateText(TaskItem.State),
            Preview(CliWorkbenchJson.Or(TaskItem.ProgressNow, CliWorkbenchJson.Or(TaskItem.ProgressMessage,
                CliWorkbenchJson.Or(Channel.WorkerTitle, TaskItem.Instructions))), 320),
            OptionalPreview(TaskItem.Result), null, TaskItem.CreatedAt, TaskItem.ProgressAt ?? TaskItem.UpdatedAt,
            CliWorkbenchJson.Optional(Channel.WorkerThreadId), ProgressNow: OptionalPreview(TaskItem.ProgressNow));
    }

    private static WorkbenchSeatSubagentCard ReadFormationSubagent(FormationRun? Run, WorkbenchSeatSession Seat,
        List<RelayTask> RelayTaskList, HashSet<string> LinkedRelayHashList)
    {
        var Member = Run?.MemberList.Find(Item => Item.Id == Seat.FormationMemberId);
        var AttemptList = Run?.TaskList.SelectMany(Item => Item.AttemptList
            .Where(Attempt => Attempt.MemberId == Seat.FormationMemberId)
            .Select(Attempt => (Task: Item, Attempt))).ToList() ?? [];
        var Latest = AttemptList.LastOrDefault(Pair => Pair.Attempt.State is eFormationAttemptState.Dispatching or
            eFormationAttemptState.Running or eFormationAttemptState.AwaitingStop or eFormationAttemptState.DeliveryUnknown);
        var eState = Latest.Attempt?.State switch
        {
            eFormationAttemptState.DeliveryUnknown => eWorkbenchSubagentCardState.Attention,
            eFormationAttemptState.Dispatching or eFormationAttemptState.Running or eFormationAttemptState.AwaitingStop => eWorkbenchSubagentCardState.Running,
            _ => Seat.Running ? eWorkbenchSubagentCardState.Running : eWorkbenchSubagentCardState.Idle
        };
        string stage = Latest.Attempt?.State switch
        {
            eFormationAttemptState.Dispatching => "派发中",
            eFormationAttemptState.Running => Latest.Attempt.Kind == eFormationAttemptKind.Review ? "审核中" : "执行中",
            eFormationAttemptState.DeliveryUnknown => "送达待核对",
            eFormationAttemptState.AwaitingStop => "等待停止",
            _ => Seat.Running ? "执行中" : "空闲"
        };
        string role = Member is null ? "" : FormationStore.RoleName(Member.Role);
        string detail = string.Join(" · ", new[] { role, Latest.Task?.Title ?? "", Latest.Attempt?.Detail ?? "" }.Where(Value => Value.Length != 0));
        var Card = new WorkbenchSeatSubagentCard("formation:" + Seat.Id, eWorkbenchSubagentSource.Formation, eState,
            CliWorkbenchJson.Or(Preview(Member?.DisplayName ?? "", 56), Preview(Seat.Title, 56)),
            CliWorkbenchJson.Or(Member?.DisplayName ?? "", ProviderLabel(Seat.Provider, Seat.InstanceId)),
            Seat.Provider, SubagentAvatar(Seat.Provider), stage, Preview(detail, 320), null, Seat.Id,
            Latest.Attempt?.NativeClaimedAt ?? Seat.CreatedAt, Latest.Attempt?.NativeStopRequestedAt ?? Latest.Attempt?.NativeClaimedAt ?? Seat.UpdatedAt,
            Seat.ExternalSessionId);
        if (Run is null || Latest.Attempt is not { } Attempt) return Card;
        string requestKey = Attempt.ControllerInstanceId + "/" + Attempt.ControllerSessionId + "/" + Attempt.RequestId;
        var RelatedList = RelayTaskList.Where(TaskItem =>
            (Attempt.RelayId.Length != 0 && TaskItem.Id == Attempt.RelayId) ||
            (Attempt.RequestId.Length != 0 && TaskItem.Channel.FormationRunId == Run.Id && TaskItem.RequestKey == requestKey)).ToList();
        foreach (var Related in RelatedList) LinkedRelayHashList.Add(Related.Id);
        var RelayTask = RelatedList.FirstOrDefault(TaskItem => TaskItem.Id == Attempt.RelayId) ?? RelatedList.FirstOrDefault();
        if (RelayTask is null) return Card;
        var RelayCard = ReadRelaySubagent(RelayTask);
        return Card with { OutputPreview = RelayCard.OutputPreview, ProgressNow = RelayCard.ProgressNow,
            UpdatedAt = Card.UpdatedAt > RelayCard.UpdatedAt ? Card.UpdatedAt : RelayCard.UpdatedAt };
    }

    #endregion

    #region Native transcript tools

    private static List<WorkbenchSeatSubagentCard> ReadNativeSubagents(WorkbenchSeatSession Seat, List<WorkbenchTranscriptItem> ToolList)
    {
        var CardDict = new Dictionary<string, WorkbenchSeatSubagentCard>(StringComparer.Ordinal);
        var ThreadCardIdDict = new Dictionary<string, string>(StringComparer.Ordinal);
        var CodexFrameList = new List<(WorkbenchTranscriptItem Item, string Name, JsonElement Input)>();
        foreach (var Item in ToolList)
        {
            if (Item.Kind != eWorkbenchItemKind.ToolCall || Item.Tool is not { } Tool) continue;
            string name = NormalizeToolName(Tool.Name);
            if (!IsNativeSubagentTool(Seat.Provider, name)) continue;
            var Input = ParseToolJson(Tool.InputJson);
            if (Seat.Provider == eWorkbenchProviderKind.Codex && (Input.Text("type") == "collabAgentToolCall" ||
                Input.Has("receiverThreadIds") || Input.Has("receiverThreadId") || Input.Has("agentsStates")))
            {
                CodexFrameList.Add((Item, NormalizeToolName(CliWorkbenchJson.Or(Input.Text("tool"), name)), Input));
                continue;
            }
            if (Seat.Provider == eWorkbenchProviderKind.Codex && name is "wait" or "closeagent" or "sendinput" or "resumeagent") continue;
            var AgentList = Input.Field("subagents").Elements().ToList();
            if (AgentList.Count == 0) AgentList.Add(Input);
            var ResultList = Input.Field("results").Elements().ToList();
            for (int i = 0; i < AgentList.Count; i++)
            {
                var Agent = AgentList[i];
                string role = ReadFirstText(Agent, "role", "Role", "agentName", "subagentName", "subagent_type", "typeName", "agent_type");
                string title = ReadFirstText(Agent, "name", "title", "taskName");
                string prompt = ReadFirstText(Agent, "prompt", "initialPrompt", "taskSummary", "task", "instructions", "description");
                var Result = i < ResultList.Count ? ResultList[i] : default;
                string output = CliWorkbenchJson.Or(ReadFirstText(Result, "summary", "output", "response", "message"), Tool.OutputText);
                string childId = Seat.Provider == eWorkbenchProviderKind.Antigravity
                    ? CliWorkbenchJson.Or(Result.Text("conversationId"), AgentList.Count == 1 ? Input.Text("conversationId") : "") : "";
                string id = "native:" + CliWorkbenchJson.Or(Tool.CallId, Item.ItemId) + (AgentList.Count > 1 ? ":" + i : "");
                CardDict[id] = NativeCard(Seat, Item, id, ToolState(Item), role, title, prompt, output) with
                {
                    ChildSessionId = Guid.TryParse(childId, out _) ? childId : null
                };
            }
        }
        foreach (var Frame in CodexFrameList.OrderBy(Frame => Frame.Name != "spawnagent").ThenBy(Frame => Frame.Item.UpdatedAt))
            ApplyCodexCollab(Frame.Item, Frame.Name, Frame.Input);
        return CardDict.Values.ToList();

        void ApplyCodexCollab(WorkbenchTranscriptItem Item, string Name, JsonElement Input)
        {
            string sender = Input.Text("senderThreadId");
            if (sender.Length != 0 && Seat.ExternalSessionId is { Length: > 0 } SessionId && sender != SessionId) return;
            var States = Input.Field("agentsStates");
            var IdList = Input.Field("receiverThreadIds").Elements().Select(Thread => Thread.AsText())
                .Append(Input.Text("receiverThreadId"))
                .Concat(States.ValueKind == JsonValueKind.Object ? States.EnumerateObject().Select(Entry => Entry.Name) : [])
                .Where(Id => Id.Length != 0).Distinct(StringComparer.Ordinal).ToList();
            bool spawn = Name == "spawnagent";
            string prompt = Input.Text("prompt");
            string callId = CliWorkbenchJson.Or(Item.Tool!.CallId, Item.ItemId);
            if (spawn && IdList.Count == 0)
            {
                string id = "native:" + callId;
                var eStatus = Item.Status == eWorkbenchItemStatus.Completed ? eWorkbenchSubagentCardState.Running : ToolState(Item);
                CardDict[id] = NativeCard(Seat, Item, id, eStatus, ReadFirstText(Input, "role", "agentType", "model"), "", prompt, Item.Tool!.OutputText);
                return;
            }
            foreach (string ThreadId in IdList)
            {
                if (!ThreadCardIdDict.TryGetValue(ThreadId, out string? id))
                {
                    if (!spawn) continue;
                    id = "native:" + callId + (IdList.Count == 1 ? "" : ":" + ThreadId);
                    ThreadCardIdDict.Add(ThreadId, id);
                }
                var Agent = States.Field(ThreadId);
                CardDict.TryGetValue(id, out var Previous);
                string status = Agent.Text("status");
                var eStatus = status switch
                {
                    "pendingInit" or "running" when Name != "resumeagent" && Previous?.State is
                        eWorkbenchSubagentCardState.Failed or eWorkbenchSubagentCardState.Completed => Previous.State,
                    "pendingInit" or "running" => eWorkbenchSubagentCardState.Running,
                    "completed" => eWorkbenchSubagentCardState.Completed,
                    "errored" => eWorkbenchSubagentCardState.Failed,
                    "shutdown" when Previous?.State is eWorkbenchSubagentCardState.Failed or eWorkbenchSubagentCardState.Completed => Previous.State,
                    "interrupted" or "notFound" or "shutdown" => eWorkbenchSubagentCardState.Attention,
                    _ => Previous?.State ?? (Item.Tool!.IsError || Item.Status == eWorkbenchItemStatus.Failed
                        ? eWorkbenchSubagentCardState.Failed : eWorkbenchSubagentCardState.Running)
                };
                string role = ReadFirstText(Agent, "nickname", "name", "role");
                string title = spawn ? ReadFirstText(Input, "name", "nickname", "title", "agentName") : role;
                if (spawn && role.Length == 0) role = CliWorkbenchJson.Or(ReadFirstText(Input, "role", "agentType", "model"),
                    "子智能体 " + ThreadId[..Math.Min(8, ThreadId.Length)]);
                string output = CliWorkbenchJson.Or(Agent.Text("message"), IdList.Count == 1 ? Item.Tool.OutputText : "");
                var Card = NativeCard(Seat, Item, id, eStatus, role, title, spawn ? prompt : "", output) with
                {
                    ChildSessionId = sender == Seat.ExternalSessionId && Input.Text("type") == "collabAgentToolCall"
                        ? ThreadId : Previous?.ChildSessionId
                };
                if (Previous is not null)
                    Card = Card with { StartedAt = Previous.StartedAt, Title = title.Length == 0 ? Previous.Title : Card.Title, Detail = Previous.Detail,
                        UpdatedAt = Previous.UpdatedAt > Card.UpdatedAt ? Previous.UpdatedAt : Card.UpdatedAt,
                        AgentName = role.Length == 0 ? Previous.AgentName : role, OutputPreview = Card.OutputPreview ?? Previous.OutputPreview };
                CardDict[id] = Card;
            }
        }

        static eWorkbenchSubagentCardState ToolState(WorkbenchTranscriptItem Item) => Item.Status switch
        {
            _ when Item.Tool?.IsError == true => eWorkbenchSubagentCardState.Failed,
            eWorkbenchItemStatus.Pending or eWorkbenchItemStatus.Running or eWorkbenchItemStatus.Streaming => eWorkbenchSubagentCardState.Running,
            eWorkbenchItemStatus.Failed => eWorkbenchSubagentCardState.Failed,
            eWorkbenchItemStatus.Cancelled => eWorkbenchSubagentCardState.Attention,
            _ => eWorkbenchSubagentCardState.Completed
        };
    }

    private static WorkbenchSeatSubagentCard NativeCard(WorkbenchSeatSession Seat, WorkbenchTranscriptItem Item, string Id,
        eWorkbenchSubagentCardState State, string Role, string Title, string Prompt, string Output)
        => new(Id, eWorkbenchSubagentSource.Native, State, CliWorkbenchJson.Or(Preview(Title, 56), CliWorkbenchJson.Or(Preview(Role, 56), "原生子智能体")),
            CliWorkbenchJson.Or(Preview(Role, 56), "原生子智能体"), Seat.Provider, SubagentAvatar(Seat.Provider),
            State switch
            {
                eWorkbenchSubagentCardState.Running => "执行中",
                eWorkbenchSubagentCardState.Completed => "已完成",
                eWorkbenchSubagentCardState.Failed => "执行失败",
                _ => "待处理"
            }, Preview(Prompt, 320), OptionalPreview(Output), null, Item.UpdatedAt, Item.UpdatedAt);

    private static bool IsNativeSubagentTool(eWorkbenchProviderKind Provider, string Name) => Name switch
    {
        "spawnagent" or "subagent" or "invokesubagent" or "dispatchsubagent" or "launchsubagent" or "browsersubagent" or "runtaskagent" => true,
        "collabagenttoolcall" or "wait" or "closeagent" or "sendinput" or "resumeagent" => Provider == eWorkbenchProviderKind.Codex,
        "agent" or "task" => Provider is eWorkbenchProviderKind.Claude or eWorkbenchProviderKind.Cursor or eWorkbenchProviderKind.Antigravity,
        _ => false
    };

    private static string NormalizeToolName(string Name)
    {
        string name = Name.Trim().ToLowerInvariant();
        int separator = name.IndexOfAny([':', '(', ' ']);
        if (separator >= 0) name = name[..separator];
        int qualifier = name.LastIndexOfAny(['.', '/']);
        if (qualifier >= 0) name = name[(qualifier + 1)..];
        if (name.StartsWith("mcp__", StringComparison.Ordinal)) name = name[(name.LastIndexOf("__", StringComparison.Ordinal) + 2)..];
        return name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
    }

    private static string? SubagentAvatar(eWorkbenchProviderKind? Provider) => Provider switch
    {
        eWorkbenchProviderKind.Codex => "/avatars/codex.png",
        eWorkbenchProviderKind.Claude => "/avatars/claude.png",
        eWorkbenchProviderKind.Cursor => "/avatars/grok.png",
        eWorkbenchProviderKind.Antigravity => "/avatars/gemini.png",
        eWorkbenchProviderKind.Dsh => "/avatars/deepseek.png",
        _ => null
    };

    private static string Preview(string Value, int Length) => RelayLimits.Excerpt(Value.Trim(), Length);
    private static string? OptionalPreview(string Value) => CliWorkbenchJson.Optional(Preview(Value, 640));

    private static JsonElement ParseToolJson(string Value)
    {
        if (Value.Length == 0) return default;
        try
        {
            using var Document = JsonDocument.Parse(Value);
            return Document.RootElement.Clone();
        }
        catch (JsonException) { return default; }
    }

    private static string ReadFirstText(JsonElement Value, params string[] NameList) =>
        NameList.Select(Name => Value.Text(Name)).FirstOrDefault(Text => Text.Length != 0) ?? "";

    #endregion
}
