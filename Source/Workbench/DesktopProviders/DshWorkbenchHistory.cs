using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal static class DshWorkbenchHistory
{
    #region Paging
    public static async Task<List<JsonElement>> ReadAsync(
        DshDesktopClient Client, string SessionId, long AfterSeq, CancellationToken Cancellation)
    {
        var Page = await Client.HistoryAsync(SessionId, Cancellation);
        var LatestList = PageEvents(Page);
        long throughSeq = LatestList.Count == 0 ? -1 : Sequence(LatestList[^1]);
        var PageList = new List<List<JsonElement>> { LatestList };
        while (Page.GetProperty("hasMore").GetBoolean())
        {
            if (LatestList.Count == 0) throw new InvalidDataException("DSH 历史分页缺少游标 " + SessionId);
            long beforeSeq = Sequence(LatestList[0]);
            if (beforeSeq <= AfterSeq + 1) break;
            Page = await Client.CallAsync("session/page", new
            {
                request = new { address = new { kind = "session", sessionId = SessionId }, throughSeq, beforeSeq, maxMessages = 100 }
            }, Cancellation);
            LatestList = PageEvents(Page);
            if (LatestList.Count == 0 || Sequence(LatestList[^1]) >= beforeSeq)
                throw new InvalidDataException("DSH 历史分页游标未前进 " + SessionId);
            PageList.Add(LatestList);
        }
        PageList.Reverse();
        return PageList.SelectMany(List => List).Where(Event => Sequence(Event) > AfterSeq).ToList();
    }

    public static List<JsonElement> PageEvents(JsonElement Page) =>
        Page.GetProperty("records").EnumerateArray().Where(Row => Row.DesktopText("type") == "event")
            .Select(Row => Row.GetProperty("event")).ToList();

    public static long Sequence(JsonElement Event) => Event.GetProperty("seq").GetInt64();

    public static int? NativeTurn(JsonElement Data) =>
        Data.DesktopField("turn") is { ValueKind: JsonValueKind.Number } Turn ? Turn.GetInt32() : null;

    public static string RequestId(JsonElement UserData) => UserData.DesktopField("source").DesktopText("rpcId");

    public static bool IsRuntimeContext(JsonElement Data) => RequestId(Data).Length == 0 &&
        Data.DesktopField("source").DesktopText("kind") is "agent-instructions" or "runtime-context" or "skill-catalog" or "time-context";
    #endregion

    #region Transcript
    public static List<WorkbenchTranscriptItem> Project(WorkbenchSeatSession Seat, List<JsonElement> EventList)
    {
        var RequestDict = new Dictionary<int, string>();
        var ItemDict = new Dictionary<string, WorkbenchTranscriptItem>(StringComparer.Ordinal);
        var ApprovalItemIdDict = new Dictionary<string, string>(StringComparer.Ordinal);
        int currentTurn = 0;
        foreach (var Event in EventList)
        {
            var Data = Event.GetProperty("data");
            currentTurn = NativeTurn(Data) ?? currentTurn;
            if (Event.DesktopText("type") != "user/message") continue;
            string requestId = RequestId(Data);
            if (requestId.Length != 0) RequestDict.TryAdd(currentTurn, requestId);
        }

        currentTurn = 0;
        foreach (var Event in EventList)
        {
            var Data = Event.GetProperty("data");
            currentTurn = NativeTurn(Data) ?? currentTurn;
            string turnId = RequestDict.GetValueOrDefault(currentTurn) ?? "dsh-turn-" + currentTurn;
            foreach (var Item in Items(Event, Seat.Id, turnId, ItemId => ItemDict.GetValueOrDefault(ItemId), ApprovalItemIdDict))
                ItemDict[Item.ItemId] = Item;

            if (Event.DesktopText("type") == "turn/end")
            {
                var (State, _) = EndState(Data);
                var eItemStatus = State switch
                {
                    eWorkbenchCommandState.Completed => eWorkbenchItemStatus.Completed,
                    eWorkbenchCommandState.Cancelled => eWorkbenchItemStatus.Cancelled,
                    _ => eWorkbenchItemStatus.Failed
                };
                foreach (var Item in ItemDict.Values.Where(Item => Item.TurnId == turnId && Item.Status == eWorkbenchItemStatus.Running).ToList())
                    ItemDict[Item.ItemId] = Item with { Status = eItemStatus, UpdatedAt = EventTime(Event) };
            }
        }
        return ItemDict.Values.OrderBy(Item => Item.Seq).ThenBy(Item => Item.ItemId, StringComparer.Ordinal).ToList();
    }

    public static IEnumerable<WorkbenchTranscriptItem> Items(
        JsonElement Event, string SeatId, string TurnId, Func<string, WorkbenchTranscriptItem?> FindItem,
        Dictionary<string, string> ApprovalItemIdDict)
    {
        var Data = Event.GetProperty("data");
        long seq = Sequence(Event);
        var Timestamp = EventTime(Event);
        switch (Event.GetProperty("type").GetString())
        {
            case "user/message":
            {
                if (IsRuntimeContext(Data)) yield break;
                string id = "dsh-user-" + DesktopWorkbenchJson.FirstText(Data.DesktopText("id"), seq.ToString());
                yield return new(id, SeatId, TurnId, eWorkbenchItemKind.UserMessage, eWorkbenchItemStatus.Completed, Content(Data, "text"), null, null, seq, Timestamp);
                break;
            }
            case "assistant/message":
            {
                var Message = Data.GetProperty("message");
                var eStatus = Data.DesktopField("interrupted").ValueKind == JsonValueKind.True ? eWorkbenchItemStatus.Cancelled : eWorkbenchItemStatus.Completed;
                var Step = Data.DesktopField("step");
                var Turn = Data.DesktopField("turn");
                string identity = Turn.ValueKind == JsonValueKind.Number && Step.ValueKind == JsonValueKind.Number
                    ? Turn.GetInt32() + "-" + Step.GetInt32() : DesktopWorkbenchJson.FirstText(Message.DesktopText("id"), seq.ToString());
                string id = "dsh-assistant-" + identity;
                string text = Content(Message, "text");
                if (text.Length != 0 || FindItem(id) is not null)
                    yield return new(id, SeatId, TurnId, eWorkbenchItemKind.AssistantMessage, eStatus, text, null, null, seq, Timestamp);
                id = "dsh-reasoning-" + identity;
                string reasoning = Content(Message, "reasoning");
                if (reasoning.Length != 0 || FindItem(id) is not null)
                    yield return new(id, SeatId, TurnId, eWorkbenchItemKind.Reasoning, eStatus, reasoning, null, null, seq, Timestamp);
                foreach (var Block in Message.DesktopField("content").ArrayItems().Where(Block => Block.DesktopText("type") == "tool-call"))
                    yield return Tool(SeatId, TurnId, seq, Timestamp, Block.DesktopText("id"), Block.DesktopText("name"),
                        Block.DesktopField("arguments").DesktopDisplay(), null, false, FindItem);
                break;
            }
            case "tool/call":
                yield return Tool(SeatId, TurnId, seq, Timestamp, Data.GetProperty("callId").GetString()!,
                    Data.DesktopText("name"), Data.DesktopField("arguments").DesktopDisplay(), null, false, FindItem);
                break;
            case "tool/result":
            {
                var Message = Data.GetProperty("message");
                var Error = Data.DesktopField("error");
                bool isError = Message.DesktopField("isError").ValueKind == JsonValueKind.True || Error.ValueKind == JsonValueKind.Object;
                string output = DesktopWorkbenchJson.FirstText(Content(Message, "text"), Error.DesktopText("reason"), Message.DesktopField("content").DesktopDisplay());
                yield return Tool(SeatId, TurnId, seq, Timestamp, Message.GetProperty("toolCallId").GetString()!, "", "", output, isError, FindItem);
                break;
            }
            case "approval/asked":
            {
                string requestId = Data.GetProperty("id").GetString()!;
                string itemId = "dsh-approval-" + DesktopWorkbenchJson.FirstText(Data.DesktopText("callId"), requestId);
                ApprovalItemIdDict[requestId] = itemId;
                string toolName = Data.DesktopText("toolName");
                string reason = Data.DesktopText("reason");
                string description = "请在 DeepSeek Harness 桌面处理此审批" + (reason.Length == 0 ? "" : "。 " + reason);
                var Approval = new WorkbenchApprovalDetail(requestId, "desktop", "工具审批 · " + toolName,
                    description, "", "", false, null);
                // Running 让工作台展示审批卡片且隐藏仅适用于本地可操作审批的按钮
                yield return new(itemId, SeatId, TurnId, eWorkbenchItemKind.Approval, eWorkbenchItemStatus.Running,
                    description, null, Approval, seq, Timestamp);
                break;
            }
            case "approval/decided":
            {
                string requestId = Data.GetProperty("id").GetString()!;
                if (!ApprovalItemIdDict.Remove(requestId, out string? itemId) ||
                    FindItem(itemId) is not { Approval: { } PreviousApproval } Previous || PreviousApproval.ApprovalId != requestId)
                    break;
                string outcome = Data.GetProperty("outcome").GetString()!;
                eWorkbenchApprovalDecision? eDecision = outcome switch
                {
                    "allowed-once" => eWorkbenchApprovalDecision.Approve,
                    "rejected" => eWorkbenchApprovalDecision.Reject,
                    _ => null
                };
                string description = outcome switch
                {
                    "cancelled" => "DeepSeek Harness 已取消此审批",
                    "unavailable" => "DeepSeek Harness 此次审批不可用",
                    _ => "DeepSeek Harness 已处理此审批"
                };
                var Approval = PreviousApproval with { Description = description, Resolved = true, Decision = eDecision };
                yield return Previous with { Status = eWorkbenchItemStatus.Completed, Text = description, Approval = Approval, UpdatedAt = Timestamp };
                break;
            }
        }
    }

    public static WorkbenchTranscriptItem Tool(string SeatId, string TurnId, long Seq, DateTimeOffset Timestamp, string CallId,
        string Name, string Input, string? Output, bool IsError, Func<string, WorkbenchTranscriptItem?> FindItem)
    {
        if (CallId.Length == 0) throw new InvalidDataException("DSH 工具记录缺少调用 ID");
        string id = "dsh-tool-" + CallId;
        var Previous = FindItem(id);
        string name = DesktopWorkbenchJson.FirstText(Name, Previous?.Tool?.Name ?? "", CallId);
        var Detail = new WorkbenchToolDetail(
            CallId, name, DesktopWorkbenchJson.FirstText(Input, Previous?.Tool?.InputJson ?? ""),
            Output ?? Previous?.Tool?.OutputText ?? "", Output is null ? Previous?.Tool?.IsError ?? false : IsError);
        var eStatus = Output is null ? Previous?.Status ?? eWorkbenchItemStatus.Running :
            IsError ? eWorkbenchItemStatus.Failed : eWorkbenchItemStatus.Completed;
        return new(id, SeatId, TurnId, eWorkbenchItemKind.ToolCall, eStatus, name, Detail, null, Previous?.Seq ?? Seq, Timestamp);
    }

    public static (eWorkbenchCommandState State, string Error) EndState(JsonElement Data)
    {
        var Reason = Data.GetProperty("reason");
        string kind = Reason.GetProperty("kind").GetString()!;
        return kind switch
        {
            "completed" => (eWorkbenchCommandState.Completed, ""),
            "aborted" or "cancelled" or "canceled" => (eWorkbenchCommandState.Cancelled, ""),
            _ => (eWorkbenchCommandState.Failed, DesktopWorkbenchJson.FirstText(
                Reason.DesktopField("error").DesktopText("message"), Reason.DesktopText("message"), "DSH 轮次结束 " + kind))
        };
    }

    private static string Content(JsonElement Message, string Type) => string.Concat(
        Message.DesktopField("content").ArrayItems().Where(Block => Block.DesktopText("type") == Type)
            .Select(Block => Block.DesktopText("text")));

    private static DateTimeOffset EventTime(JsonElement Event) =>
        DesktopWorkbenchJson.ReadTimestamp(Event.DesktopField("time"), DateTimeOffset.MinValue);
    #endregion
}
