using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class DshWorkbenchTurn(WorkbenchSendRequest SendRequest, Func<WorkbenchProviderEvent, Task> OnEvent)
    : DesktopWorkbenchTurn(SendRequest, OnEvent)
{
    private sealed class AssistantAttempt(string Id, int Turn, int Step)
    {
        public string Id { get; } = Id;
        public int Turn { get; } = Turn;
        public int Step { get; } = Step;
        public int NextIndex { get; set; }
        public bool Persisted { get; set; }
        public HashSet<string> ItemHashList { get; } = new(StringComparer.Ordinal);
    }

    private int? CurrentNativeTurn;
    private int? NativeTurn;
    private bool OtherInput;
    private long Revision = -1;
    private AssistantAttempt? ActiveAttempt;
    private static readonly TimeSpan PostCancelObservationGrace = TimeSpan.FromSeconds(15);
    private readonly CancellationTokenSource ConfirmedCancellationSignal = new();
    private readonly Dictionary<string, string> ApprovalItemIdDict = new(StringComparer.Ordinal);
    private volatile bool cancellationAccepted;
    private volatile bool removedFromQueue;
    public long Cursor { get; set; }
    public long? ContextWindow { get; set; }
    public bool PromptSent { get; set; }
    public bool CancellationAccepted => cancellationAccepted;
    public bool RemovedFromQueue => removedFromQueue;
    public CancellationToken ConfirmedCancellation => ConfirmedCancellationSignal.Token;
    public bool HasNativeTurn => NativeTurn.HasValue;
    public bool ObservationFinished { get; private set; }
    public SemaphoreSlim DispatchGate { get; } = new(1);

    public void AcceptCancellation(bool Immediate, bool RemovedFromQueue = false)
    {
        cancellationAccepted = true;
        if (RemovedFromQueue) removedFromQueue = true;
        if (Immediate) ConfirmedCancellationSignal.Cancel();
        else ConfirmedCancellationSignal.CancelAfter(PostCancelObservationGrace);
    }

    public void FinishObservation()
    {
        ObservationFinished = true;
        ConfirmedCancellationSignal.Dispose();
    }

    public void PrepareFollowReconnect() => Revision = -1;

    public Task PublishHistoryFallbackAsync() => PublishAsync(new(
        "dsh-follow-fallback-" + Id, Request.SeatId, Id, eWorkbenchItemKind.SystemNotice,
        eWorkbenchItemStatus.Completed, "DSH 实时连接重连失败，已改用桌面历史同步本轮结果。", null, null, Cursor, DateTimeOffset.UtcNow));

    #region Durable events
    public async Task<(eWorkbenchCommandState State, string Error)?> ObserveDurableAsync(JsonElement Event)
    {
        long seq = DshWorkbenchHistory.Sequence(Event);
        if (seq <= Cursor) return null;
        string type = Event.GetProperty("type").GetString()!;
        var Data = Event.GetProperty("data");
        if (type == "request/context") ContextWindow = WorkbenchUsageSamples.Count(Data, "contextWindow");
        int? turn = DshWorkbenchHistory.NativeTurn(Data);
        if (type is "approval/asked" or "approval/decided") turn ??= CurrentNativeTurn;

        if (type == "turn/start")
        {
            CurrentNativeTurn = turn;
            OtherInput = false;
        }
        if (type == "user/message" && !DshWorkbenchHistory.IsRuntimeContext(Data))
        {
            int current = turn ?? CurrentNativeTurn ?? throw new InvalidDataException("DSH 历史中的用户提示缺少所属轮次");
            string requestId = DshWorkbenchHistory.RequestId(Data);
            if (requestId == Id)
            {
                if (OtherInput || NativeTurn is { } Owned && Owned != current)
                    throw new InvalidOperationException("DSH 工作台请求混入其他桌面输入 " + Id);
                NativeTurn = current;
            }
            else
            {
                if (NativeTurn == current) throw new InvalidOperationException($"DSH 工作台轮次收到其他输入 {Id} source={Data.DesktopField("source").DesktopText("kind")} rpcId={requestId}");
                OtherInput = true;
            }
            turn = current;
        }

        if (NativeTurn.HasValue && turn == NativeTurn)
        {
            if (type == "assistant/message")
            {
                long? used = WorkbenchUsageSamples.PromptTokens(Data.Field("usage"), "inputTokens", "cacheReadTokens", "cacheWriteTokens");
                if (WorkbenchUsageSamples.FromCounts(used, ContextWindow) is { } Usage)
                    await EmitAsync("", WorkbenchEventTypes.ContextUpdated, Usage);
            }
            if (type != "user/message")
                foreach (var Item in DshWorkbenchHistory.Items(Event, Request.SeatId, Id, FindItem, ApprovalItemIdDict))
                    await PublishAsync(Item);

            if (type is ("assistant/message" or "assistant/attempt") && ActiveAttempt is { } Attempt && Attempt.Turn == turn &&
                Data.DesktopField("step") is { ValueKind: JsonValueKind.Number } Step && Step.GetInt32() == Attempt.Step)
            {
                if (type == "assistant/message") Attempt.Persisted = true;
                else await MarkAttemptFailedAsync(Attempt);
            }

            if (type == "turn/end")
            {
                Cursor = seq;
                return DshWorkbenchHistory.EndState(Data);
            }
        }
        if (type == "turn/end" && turn == CurrentNativeTurn)
        {
            CurrentNativeTurn = null;
            OtherInput = false;
        }
        Cursor = seq;
        return null;
    }
    #endregion

    #region Follow protocol
    public async Task<(eWorkbenchCommandState State, string Error)?> ObserveFollowAsync(JsonElement Value)
    {
        switch (Value.DesktopText("type"))
        {
            case "snapshot":
            {
                if (Revision != -1) throw new InvalidDataException("DSH follow 重复发送开场快照");
                var EventList = DshWorkbenchHistory.PageEvents(Value);
                foreach (var Event in EventList)
                {
                    var Completion = await ObserveFollowEventAsync(Event);
                    if (Completion is not null) return Completion;
                }
                if (ReadNumber(Value, "cursor") != Cursor) throw new InvalidDataException("DSH follow 快照缺少持久事件");
                var Baseline = Value.DesktopField("assistantStream");
                Revision = ReadNumber(Baseline, "revision");
                var Active = Baseline.DesktopField("activeAttempt");
                var Opening = Active.ValueKind == JsonValueKind.Object ? ReadAttempt(Active) : null;
                if (ActiveAttempt is { } Previous && Previous.Id != Opening?.Id)
                {
                    if (!Previous.Persisted) await MarkAttemptFailedAsync(Previous);
                    ActiveAttempt = null;
                }
                if (Opening is not null) await ReadBaselineAsync(ActiveAttempt ?? Opening, Active);
                break;
            }
            case "event" when Revision >= 0:
                return await ObserveFollowEventAsync(Value.GetProperty("event"));
            case "assistant-stream" when Revision >= 0:
                await ObserveAssistantAsync(Value.GetProperty("frame"));
                break;
            default:
                throw new InvalidDataException("DSH follow 帧与开场协议不匹配");
        }
        return null;
    }

    private async Task<(eWorkbenchCommandState State, string Error)?> ObserveFollowEventAsync(JsonElement Event)
    {
        if (DshWorkbenchHistory.Sequence(Event) > Cursor + 1)
            throw new InvalidDataException("DSH follow 持久事件序列出现缺口 " + Cursor);
        return await ObserveDurableAsync(Event);
    }

    private async Task ReadBaselineAsync(AssistantAttempt Attempt, JsonElement Value)
    {
        ActiveAttempt = Attempt;
        int nextIndex = checked((int)ReadNumber(Value, "nextIndex"));
        if (nextIndex < Attempt.NextIndex) throw new InvalidDataException("DSH follow 重新连接后快照索引回退 " + Attempt.Id);
        int seen = Attempt.Persisted ? nextIndex : Attempt.NextIndex;
        int offset = 0;
        foreach (var Record in Value.GetProperty("stream").EnumerateArray())
        {
            string type = Record.DesktopText("type");
            int skip = Math.Max(0, seen - offset);
            if (type == "chunk")
            {
                if (skip == 0) await PublishChunkAsync(Attempt, Record.GetProperty("chunk"));
                offset++;
                continue;
            }
            switch (type)
            {
                case "text-chunks":
                case "reasoning-chunks":
                    var ValueList = Record.GetProperty("texts");
                    if (skip < ValueList.GetArrayLength())
                        await PublishTextAsync(Attempt, type == "reasoning-chunks", string.Concat(ValueList.EnumerateArray().Skip(skip).Select(Value => Value.StringValue())));
                    offset += ValueList.GetArrayLength();
                    break;
                case "tool-call-chunks":
                    var ArgumentList = Record.GetProperty("args");
                    if (skip < ArgumentList.GetArrayLength())
                        await PublishToolAsync(Attempt, Record.GetProperty("id").GetString()!, Record.DesktopText("name"),
                            string.Concat(ArgumentList.EnumerateArray().Skip(skip).Select(Value => Value.StringValue())), false);
                    offset += ArgumentList.GetArrayLength();
                    break;
                default:
                    throw new InvalidDataException("DSH follow 未知的快照分片 " + type);
            }
        }
        if (offset != nextIndex) throw new InvalidDataException("DSH follow 快照片段索引不连续");
        Attempt.NextIndex = nextIndex;
    }

    private async Task ObserveAssistantAsync(JsonElement Frame)
    {
        long revision = ReadNumber(Frame, "revision");
        if (revision <= Revision) return;
        if (revision != Revision + 1) throw new InvalidDataException("DSH follow assistant revision 出现缺口 " + Revision);
        Revision = revision;
        string type = Frame.DesktopText("type");
        if (type == "start")
        {
            ActiveAttempt = ReadAttempt(Frame);
            return;
        }
        var Attempt = ActiveAttempt ?? throw new InvalidDataException("DSH follow 缺少 assistant attempt 起始帧");
        if (Frame.DesktopText("attemptId") != Attempt.Id || ReadNumber(Frame, "index") != Attempt.NextIndex)
            throw new InvalidDataException("DSH follow attemptId 或片段索引不连续 " + Attempt.Id);

        switch (type)
        {
            case "chunk":
                Attempt.NextIndex++;
                if (!Attempt.Persisted) await PublishChunkAsync(Attempt, Frame.GetProperty("chunk"));
                break;
            case "end":
                var Outcome = Frame.GetProperty("outcome");
                if (Outcome.DesktopText("kind") == "abandoned") await MarkAttemptFailedAsync(Attempt);
                ActiveAttempt = null;
                break;
            default:
                throw new InvalidDataException("DSH follow 未知的 assistant 帧 " + type);
        }
    }

    private static AssistantAttempt ReadAttempt(JsonElement Value) => new(
        Value.GetProperty("attemptId").GetString()!, checked((int)ReadNumber(Value, "turn")), checked((int)ReadNumber(Value, "step")));

    private static long ReadNumber(JsonElement Value, string Name) =>
        Value.DesktopField(Name) is { ValueKind: JsonValueKind.Number } Number ? Number.GetInt64() :
            throw new InvalidDataException("DSH follow 缺少数字字段 " + Name);
    #endregion

    #region Streaming items
    private async Task PublishChunkAsync(AssistantAttempt Attempt, JsonElement Chunk)
    {
        if (NativeTurn != Attempt.Turn) return;
        switch (Chunk.DesktopText("type"))
        {
            case "text-delta":
                await PublishTextAsync(Attempt, false, Chunk.DesktopText("text"));
                break;
            case "reasoning-delta":
                await PublishTextAsync(Attempt, true, Chunk.DesktopText("text"));
                break;
            case "tool-call-delta":
                await PublishToolAsync(Attempt, Chunk.GetProperty("id").GetString()!, Chunk.DesktopText("name"), Chunk.DesktopText("argumentsDelta"), false);
                break;
            case "block-end":
                var Block = Chunk.DesktopField("block");
                if (Block.DesktopText("type") == "tool-call")
                    await PublishToolAsync(Attempt, Block.GetProperty("id").GetString()!, Block.DesktopText("name"), Block.DesktopField("arguments").DesktopDisplay(), true);
                break;
        }
    }

    private async Task PublishTextAsync(AssistantAttempt Attempt, bool Reasoning, string Delta)
    {
        if (NativeTurn != Attempt.Turn || Delta.Length == 0) return;
        string id = (Reasoning ? "dsh-reasoning-" : "dsh-assistant-") + Attempt.Turn + "-" + Attempt.Step;
        bool first = Attempt.ItemHashList.Add(id);
        var Previous = FindItem(id);
        string prefix = first ? "" : Previous?.Text ?? "";
        var eKind = Reasoning ? eWorkbenchItemKind.Reasoning : eWorkbenchItemKind.AssistantMessage;
        await PublishAsync(new(id, Request.SeatId, Id, eKind, eWorkbenchItemStatus.Streaming, prefix + Delta,
            null, null, Previous?.Seq ?? Cursor, DateTimeOffset.UtcNow), AppendText: true);
    }

    private async Task PublishToolAsync(AssistantAttempt Attempt, string CallId, string Name, string Arguments, bool Full)
    {
        if (NativeTurn != Attempt.Turn) return;
        string id = "dsh-tool-" + CallId;
        bool first = Attempt.ItemHashList.Add(id);
        string prefix = Full || first ? "" : FindItem(id)?.Tool?.InputJson ?? "";
        await PublishAsync(DshWorkbenchHistory.Tool(Request.SeatId, Id, Cursor, DateTimeOffset.UtcNow,
            CallId, Name, prefix + Arguments, null, false, ItemId => first ? null : FindItem(ItemId)));
    }

    private async Task MarkAttemptFailedAsync(AssistantAttempt Attempt)
    {
        foreach (string ItemId in Attempt.ItemHashList)
        {
            if (FindItem(ItemId) is { } Item && Item.Status is (eWorkbenchItemStatus.Streaming or eWorkbenchItemStatus.Running))
                await PublishAsync(Item with { Status = eWorkbenchItemStatus.Failed, UpdatedAt = DateTimeOffset.UtcNow });
        }
    }
    #endregion
}
