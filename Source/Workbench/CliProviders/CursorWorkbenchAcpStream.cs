using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class CursorWorkbenchAcpStream
{
    private readonly CliWorkbenchTurn? Turn;
    private readonly CliWorkbenchTurns? Turns;
    private readonly JsonRpcStdioClient? Rpc;
    private readonly string SeatId;
    private readonly string SessionId;
    private readonly DateTimeOffset ReplayTimestamp;
    private readonly List<WorkbenchTranscriptItem> ItemList = new();
    private readonly Dictionary<string, WorkbenchTranscriptItem> ToolDict = new(StringComparer.Ordinal);
    private WorkbenchTranscriptItem? CurrentItem;
    private int messageNumber;
    private int turnNumber;

    public static object CancelledPermission { get; } = new { outcome = new { outcome = "cancelled" } };
    public List<WorkbenchTranscriptItem> HistoryList => ItemList;

    public CursorWorkbenchAcpStream(CliWorkbenchTurn Turn, CliWorkbenchTurns Turns, JsonRpcStdioClient Rpc)
        : this(Turn.Request.SeatId, Turn.SessionId, DateTimeOffset.UtcNow)
    {
        this.Turn = Turn;
        this.Turns = Turns;
        this.Rpc = Rpc;
    }

    public CursorWorkbenchAcpStream(string SeatId, string SessionId, DateTimeOffset ReplayTimestamp)
    {
        this.SeatId = SeatId;
        this.SessionId = SessionId;
        this.ReplayTimestamp = ReplayTimestamp;
    }

    public async Task ReadAsync(JsonRpcStdioClient.Message Message, CancellationToken Cancellation)
    {
        if (Message.Id.ValueKind != JsonValueKind.Undefined)
        {
            if (Message.Method == "session/request_permission") await ReadPermissionAsync(Message, Cancellation).ConfigureAwait(false);
            else await Rpc!.RejectAsync(Message.Id, -32601, "Unsupported ACP client request " + Message.Method, Cancellation).ConfigureAwait(false);
        }
        else if (Message.Method == "session/update" && Message.Params.Text("sessionId") == SessionId)
            await ReadUpdateAsync(Message.Params.Field("update")).ConfigureAwait(false);
    }

    public Task ReportPromptUsageAsync(JsonElement Result)
    {
        var DetailList = new List<WorkbenchContextDetail>();
        WorkbenchUsageSamples.AddCounts(DetailList, "本轮用量", Result.Field("usage"), ("inputTokens", "输入"),
            ("cachedReadTokens", "缓存读取"), ("cachedWriteTokens", "缓存写入"), ("outputTokens", "输出"),
            ("thoughtTokens", "推理"), ("totalTokens", "本轮合计"));
        return DetailList.Count == 0 || Turn is null ? Task.CompletedTask : Turn.ContextAsync(new(null, null, null, DetailList));
    }

    public async Task ReadUpdateAsync(JsonElement Update)
    {
        switch (Update.Text("sessionUpdate"))
        {
            case "usage_update" when Turn is not null:
                await Turn.ContextAsync(WorkbenchUsageSamples.FromCounts(WorkbenchUsageSamples.Count(Update, "used"),
                    WorkbenchUsageSamples.Count(Update, "size"))).ConfigureAwait(false);
                break;
            case "plan" when Turn is not null:
                await Turn.PlanAsync(Update.Field("entries"), "content").ConfigureAwait(false);
                break;
            case "agent_message_chunk":
                await ReadChunkAsync(eWorkbenchItemKind.AssistantMessage, Update.Field("content")).ConfigureAwait(false);
                break;
            case "agent_thought_chunk":
                await ReadChunkAsync(eWorkbenchItemKind.Reasoning, Update.Field("content")).ConfigureAwait(false);
                break;
            case "user_message_chunk" when Turn is null:
                await ReadChunkAsync(eWorkbenchItemKind.UserMessage, Update.Field("content")).ConfigureAwait(false);
                break;
            case "tool_call":
            case "tool_call_update":
                await FinishChunkAsync().ConfigureAwait(false);
                await ReadToolAsync(Update).ConfigureAwait(false);
                break;
        }
    }

    public async Task FinishChunkAsync()
    {
        if (CurrentItem is not { } Item) return;
        CurrentItem = null;
        if (Turn is not null)
            await Turn.ItemAsync(Item.ItemId, Item.Kind, eWorkbenchItemStatus.Completed, Item.Text).ConfigureAwait(false);
        else
            ItemList.Add(Item with { Status = eWorkbenchItemStatus.Completed, Seq = ItemList.Count + 1 });
    }

    private async Task ReadChunkAsync(eWorkbenchItemKind Kind, JsonElement Content)
    {
        string text = Content.Text("text");
        if (text.Length == 0) return;
        if (CurrentItem is null || CurrentItem.Kind != Kind)
        {
            await FinishChunkAsync().ConfigureAwait(false);
            if (Kind == eWorkbenchItemKind.UserMessage) turnNumber++;
            string turnId = Turn?.Id ?? SessionId + ":turn:" + turnNumber;
            string itemId = turnId + ":" + messageNumber++;
            CurrentItem = new(itemId, SeatId, turnId, Kind, eWorkbenchItemStatus.Streaming, "", null, null, 0, ReplayTimestamp);
        }
        var Item = CurrentItem!;
        CurrentItem = Item with { Text = Item.Text + text };
        if (Turn is not null)
            await Turn.DeltaAsync(Kind == eWorkbenchItemKind.Reasoning ? WorkbenchEventTypes.ReasoningDelta : WorkbenchEventTypes.TextDelta, Item.ItemId, text).ConfigureAwait(false);
    }

    private async Task ReadToolAsync(JsonElement Update)
    {
        string callId = Update.RequiredText("toolCallId");
        var Previous = ToolDict.GetValueOrDefault(callId);
        var eStatus = Update.Text("status") switch
        {
            "completed" => eWorkbenchItemStatus.Completed,
            "failed" => eWorkbenchItemStatus.Failed,
            "cancelled" => eWorkbenchItemStatus.Cancelled,
            "pending" => eWorkbenchItemStatus.Pending,
            "in_progress" => eWorkbenchItemStatus.Running,
            _ => Previous?.Status ?? eWorkbenchItemStatus.Pending
        };
        string name = CliWorkbenchJson.Or(Update.Text("name"), CliWorkbenchJson.Or(Update.Text("title"), Previous?.Tool?.Name ?? CliWorkbenchJson.Or(Update.Text("kind"), callId)));
        string input = Update.Has("rawInput") ? Update.Field("rawInput").Raw() : Previous?.Tool?.InputJson ?? "";
        string output = CliWorkbenchJson.Or(Update.Field("rawOutput").Display(), string.Join("\n", Update.Field("content").Elements()
            .Select(Part => CliWorkbenchJson.Or(Part.Field("content").Text("text"), Part.Display()))));
        output = CliWorkbenchJson.Or(output, Previous?.Tool?.OutputText ?? "");
        var Tool = new WorkbenchToolDetail(callId, name, input, output, eStatus == eWorkbenchItemStatus.Failed);
        string turnId = Previous?.TurnId ?? Turn?.Id ?? SessionId + ":turn:" + turnNumber;
        var Item = new WorkbenchTranscriptItem(callId, SeatId, turnId, eWorkbenchItemKind.ToolCall, eStatus, name, Tool, null, Previous?.Seq ?? ItemList.Count + 1, ReplayTimestamp);
        ToolDict[callId] = Item;
        if (Turn is not null)
            await Turn.ItemAsync(callId, Item.Kind, eStatus, name, Tool).ConfigureAwait(false);
        else if (Previous is null)
            ItemList.Add(Item);
        else
            ItemList[(int)Previous.Seq - 1] = Item;
    }

    private async Task ReadPermissionAsync(JsonRpcStdioClient.Message Message, CancellationToken Cancellation)
    {
        var Data = Message.Params;
        var Tool = Data.Field("toolCall");
        var Input = Tool.Field("rawInput");
        string id = Turn!.Id + ":approval:" + Message.Id.Raw();
        string path = string.Join("\n", Tool.Field("locations").Elements().Select(Location => Location.Text("path")).Where(PathValue => PathValue.Length > 0));
        var OptionList = Data.Field("options").Elements().ToList();
        var Allow = OptionList.FirstOrDefault(Option => Option.Text("kind") == "allow_once");
        var Reject = OptionList.FirstOrDefault(Option => Option.Text("kind") == "reject_once");
        if (Allow.ValueKind == JsonValueKind.Undefined)
        {
            await Rpc!.RespondAsync(Message.Id, CancelledPermission, Cancellation).ConfigureAwait(false);
            await Turn.EmitAsync(WorkbenchEventTypes.Error, id, new { message = "ACP 执行端未提供仅批准本次的选项" }).ConfigureAwait(false);
            return;
        }
        var Approval = new WorkbenchApprovalDetail(id, "session/request_permission", CliWorkbenchJson.Or(Tool.Text("title"), Tool.Text("kind")),
            CliWorkbenchJson.Or(Input.Display(), Tool.Text("toolCallId")), Input.Text("command"), path, false, null);
        try
        {
            await Turns!.HandleApprovalAsync(Turn, Approval, eDecision =>
            {
                var Option = eDecision == eWorkbenchApprovalDecision.Approve ? Allow : Reject;
                object Response = Option.ValueKind == JsonValueKind.Undefined
                    ? CancelledPermission : new { outcome = new { outcome = "selected", optionId = Option.RequiredText("optionId") } };
                return Rpc!.RespondAsync(Message.Id, Response, Cancellation);
            }, Cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
            if (Rpc!.IsHealthy) await Rpc.RespondAsync(Message.Id, CancelledPermission, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
