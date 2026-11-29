using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal static class DesktopWorkbenchJson
{
    public static JsonElement DesktopField(this JsonElement Value, string Name) =>
        Value.ValueKind == JsonValueKind.Object && Value.TryGetProperty(Name, out var Result) ? Result : default;

    public static string DesktopText(this JsonElement Value, string Name) => Value.DesktopField(Name).StringValue();
    public static string StringValue(this JsonElement Value) => Value.ValueKind == JsonValueKind.String ? Value.GetString()! : "";
    public static string DesktopDisplay(this JsonElement Value) => Value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.String => Value.GetString()!,
        _ => Value.GetRawText()
    };

    public static IEnumerable<JsonElement> ArrayItems(this JsonElement Value) =>
        Value.ValueKind == JsonValueKind.Array ? Value.EnumerateArray() : Enumerable.Empty<JsonElement>();

    public static string FirstText(params string[] ValueList) => ValueList.FirstOrDefault(Value => Value.Length != 0) ?? "";

    public static DateTimeOffset ReadTimestamp(JsonElement Value, DateTimeOffset Default)
    {
        if (Value.ValueKind == JsonValueKind.String && Value.TryGetDateTimeOffset(out var Timestamp)) return Timestamp;
        if (Value.ValueKind == JsonValueKind.Number && Value.TryGetInt64(out long ms) && ms is >= 0 and <= 253402300799999)
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return Default;
    }
}

internal class DesktopWorkbenchTurn(WorkbenchSendRequest SendRequest, Func<WorkbenchProviderEvent, Task> OnEvent)
{
    private readonly Dictionary<string, WorkbenchTranscriptItem> ItemDict = new(StringComparer.Ordinal);
    protected WorkbenchSendRequest Request { get; } = SendRequest;
    public string Id => Request.ClientRequestId;

    public WorkbenchTranscriptItem? FindItem(string ItemId) => ItemDict.GetValueOrDefault(ItemId);

    public Task StartedAsync() => EmitAsync("", WorkbenchEventTypes.TurnStarted, new { clientRequestId = Id });

    public Task<WorkbenchCommandReceipt> FinishObservationErrorAsync(
        string Agent, Exception Error, bool PromptSent, bool CancellationAccepted, CancellationToken Cancellation)
    {
        if (!PromptSent && (CancellationAccepted || Cancellation.IsCancellationRequested))
            return FinishAsync(eWorkbenchCommandState.Cancelled);

        string detail = CancellationAccepted
            ? "已发出取消请求但尚未观察到原生终态"
            : Error is OperationCanceledException
                ? (Cancellation.IsCancellationRequested ? "本地已停止观察轮次" : "等待桌面结果超时")
                : Error.Message;
        return PromptSent
            ? FinishAsync(eWorkbenchCommandState.DeliveryUnknown, Agent + " 已发起原请求，轮次结果待确认。请按原 requestId " + Id + " 核对。原因：" + detail)
            : FinishAsync(eWorkbenchCommandState.Failed, Agent + " " + detail);
    }

    public async Task PublishAsync(WorkbenchTranscriptItem Item, bool AppendText = false)
    {
        var Previous = FindItem(Item.ItemId);
        if (Previous is not null && (Previous with { UpdatedAt = Item.UpdatedAt }) == Item) return;
        if (AppendText && Item.Text.Length != 0 && (Previous is null ||
            (Previous.Status == Item.Status && Item.Text.Length > Previous.Text.Length && Item.Text.StartsWith(Previous.Text, StringComparison.Ordinal))))
        {
            string delta = Previous is null ? Item.Text : Item.Text[Previous.Text.Length..];
            string EventType = Item.Kind == eWorkbenchItemKind.Reasoning ? WorkbenchEventTypes.ReasoningDelta : WorkbenchEventTypes.TextDelta;
            await EmitAsync(Item.ItemId, EventType, new { delta });
        }
        else
        {
            string EventType = Item.Kind == eWorkbenchItemKind.ToolCall ? WorkbenchEventTypes.ToolUpdate : WorkbenchEventTypes.ItemUpsert;
            await EmitAsync(Item.ItemId, EventType, Item);
        }
        ItemDict[Item.ItemId] = Item;
    }

    public async Task<WorkbenchCommandReceipt> FinishAsync(eWorkbenchCommandState State, string ErrorMessage = "")
    {
        var eItemStatus = State switch
        {
            eWorkbenchCommandState.Cancelled => eWorkbenchItemStatus.Cancelled,
            eWorkbenchCommandState.Completed => eWorkbenchItemStatus.Completed,
            _ => eWorkbenchItemStatus.Failed
        };
        foreach (var Item in ItemDict.Values.Where(Item => Item.Status is eWorkbenchItemStatus.Streaming or eWorkbenchItemStatus.Running or eWorkbenchItemStatus.Pending).ToList())
            await PublishAsync(Item with { Status = eItemStatus, UpdatedAt = DateTimeOffset.UtcNow });

        string EventType = State switch
        {
            eWorkbenchCommandState.Completed => WorkbenchEventTypes.TurnCompleted,
            eWorkbenchCommandState.Cancelled => WorkbenchEventTypes.TurnCancelled,
            _ => WorkbenchEventTypes.TurnFailed
        };
        await EmitAsync("", EventType, new { clientRequestId = Id, state = State, errorMessage = ErrorMessage });
        return new(Id, Request.SeatId, Id, State, ErrorMessage, 0, DateTimeOffset.UtcNow);
    }

    protected Task EmitAsync(string ItemId, string EventType, object Payload) => OnEvent(new(Id, ItemId, EventType, Payload));
}
