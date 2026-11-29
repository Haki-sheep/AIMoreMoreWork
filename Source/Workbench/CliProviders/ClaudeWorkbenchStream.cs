using System.Text;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class ClaudeWorkbenchStream(CliWorkbenchTurn Turn)
{
    private sealed record PartialBlock(string ItemId, eWorkbenchItemKind Kind, StringBuilder Text)
    {
        public bool MatchedSnapshot { get; set; }
    }
    private readonly Dictionary<int, PartialBlock> BlockDict = new();
    private readonly Dictionary<string, WorkbenchToolDetail> ToolDict = new(StringComparer.Ordinal);
    private readonly HashSet<string> SnapshotHashList = new(StringComparer.Ordinal);
    private string messageId = "";
    private int blockCount;
    private string usageModel = "";
    private long? lastInputTokens;
    private readonly List<WorkbenchContextDetail> LastDetailList = new();

    public JsonElement Result { get; private set; }

    public async Task ReadAsync(string Line)
    {
        using var Document = JsonDocument.Parse(Line);
        var Data = Document.RootElement;
        string sessionId = Data.Text("session_id");
        if (sessionId.Length > 0 && !string.Equals(sessionId, Turn.SessionId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Claude Code 返回了不同会话 " + sessionId);
        bool parentSession = Data.Text("parent_tool_use_id").Length == 0;
        if (parentSession && WorkbenchUsageSamples.ReportedWindow(Data.Field("context_window")) is { } Window)
            await Turn.ContextAsync(Window).ConfigureAwait(false);
        switch (Data.Text("type"))
        {
            case "stream_event":
                await ReadPartialAsync(Data.Field("event")).ConfigureAwait(false);
                break;
            case "assistant":
                if (parentSession)
                {
                    var Message = Data.Field("message");
                    usageModel = Message.Text("model");
                    lastInputTokens = WorkbenchUsageSamples.PromptTokens(Message.Field("usage"), "input_tokens",
                        "cache_read_input_tokens", "cache_creation_input_tokens");
                    LastDetailList.Clear();
                    WorkbenchUsageSamples.AddCounts(LastDetailList, "最近一次请求", Message.Field("usage"),
                        ("input_tokens", "未缓存输入"), ("cache_read_input_tokens", "缓存读取"),
                        ("cache_creation_input_tokens", "缓存写入"), ("output_tokens", "输出"));
                }
                await ReadAssistantAsync(Data).ConfigureAwait(false);
                break;
            case "user":
                foreach (var Block in Data.Field("message").Field("content").Elements())
                {
                    if (Block.Text("type") != "tool_result") continue;
                    string callId = Block.RequiredText("tool_use_id");
                    var Tool = ToolDict.GetValueOrDefault(callId) ?? new WorkbenchToolDetail(callId, callId, "", "", false);
                    Tool = ClaudeWorkbenchProvider.ReadResult(Tool, Block);
                    ToolDict[callId] = Tool;
                    await Turn.ItemAsync(callId, eWorkbenchItemKind.ToolCall, Tool.IsError ? eWorkbenchItemStatus.Failed : eWorkbenchItemStatus.Completed, Tool.Name, Tool).ConfigureAwait(false);
                }
                break;
            case "result":
                if (parentSession && usageModel.Length > 0 && lastInputTokens is not null)
                {
                    var Model = Data.Field("modelUsage").Field(usageModel);
                    var Usage = WorkbenchUsageSamples.FromCounts(lastInputTokens, WorkbenchUsageSamples.Count(Model, "contextWindow"));
                    if (Usage is not null && (Usage.WindowTokens is not null || !Data.Has("context_window")))
                        await Turn.ContextAsync(Usage with { Details = LastDetailList.ToList() }).ConfigureAwait(false);
                }
                Result = Data.Clone();
                break;
        }
    }

    private async Task ReadPartialAsync(JsonElement Event)
    {
        string type = Event.Text("type");
        if (type == "message_start")
        {
            messageId = Event.Field("message").RequiredText("id");
            BlockDict.Clear();
            return;
        }
        var Index = Event.Field("index");
        if (Index.ValueKind != JsonValueKind.Number || !Index.TryGetInt32(out int index)) return;
        var Content = Event.Field("content_block");
        var Delta = Event.Field("delta");
        string kind = type == "content_block_start" ? Content.Text("type") : Delta.Text("type");
        if (kind is "text" or "thinking" or "text_delta" or "thinking_delta")
        {
            bool reasoning = kind is "thinking" or "thinking_delta";
            var eKind = reasoning ? eWorkbenchItemKind.Reasoning : eWorkbenchItemKind.AssistantMessage;
            if (!BlockDict.TryGetValue(index, out var Block))
            {
                Block = new(messageId.Length == 0 ? Turn.Id + ":block:" + blockCount++ : messageId + ":" + index, eKind, new());
                BlockDict.Add(index, Block);
            }
            string fragment = (type == "content_block_start" ? Content : Delta).Text(reasoning ? "thinking" : "text");
            Block.Text.Append(fragment);
            await Turn.DeltaAsync(reasoning ? WorkbenchEventTypes.ReasoningDelta : WorkbenchEventTypes.TextDelta, Block.ItemId, fragment).ConfigureAwait(false);
        }
        else if (type == "content_block_stop" && BlockDict.TryGetValue(index, out var Done))
        {
            await Turn.ItemAsync(Done.ItemId, Done.Kind, eWorkbenchItemStatus.Completed, Done.Text.ToString()).ConfigureAwait(false);
        }
    }

    private async Task ReadAssistantAsync(JsonElement Data)
    {
        var Message = Data.Field("message");
        string snapshotId = Data.Text("uuid");
        if (snapshotId.Length > 0 && !SnapshotHashList.Add(snapshotId)) return;
        bool matchesMessage = Message.Text("id") == messageId || messageId.Length == 0;
        foreach (var Content in Message.Field("content").Elements())
        {
            switch (Content.Text("type"))
            {
                case "tool_use":
                    var Tool = ClaudeWorkbenchProvider.ReadCall(Content);
                    if (!ToolDict.TryAdd(Tool.CallId, Tool)) break;
                    await Turn.ItemAsync(Tool.CallId, eWorkbenchItemKind.ToolCall, eWorkbenchItemStatus.Running, Tool.Name, Tool).ConfigureAwait(false);
                    break;
                case "text":
                case "thinking":
                    bool reasoning = Content.Text("type") == "thinking";
                    string value = Content.Text(reasoning ? "thinking" : "text");
                    var eKind = reasoning ? eWorkbenchItemKind.Reasoning : eWorkbenchItemKind.AssistantMessage;
                    var Partial = matchesMessage ? BlockDict.Values.FirstOrDefault(Block => !Block.MatchedSnapshot && Block.Kind == eKind &&
                        value.StartsWith(Block.Text.ToString(), StringComparison.Ordinal)) : null;
                    string itemId = Partial?.ItemId ?? Turn.Id + ":snapshot:" + blockCount++;
                    string delta = Partial is null ? value : value[Partial.Text.Length..];
                    if (Partial is not null) Partial.MatchedSnapshot = true;
                    await Turn.DeltaAsync(reasoning ? WorkbenchEventTypes.ReasoningDelta : WorkbenchEventTypes.TextDelta, itemId, delta).ConfigureAwait(false);
                    await Turn.ItemAsync(itemId, eKind, eWorkbenchItemStatus.Completed, value).ConfigureAwait(false);
                    break;
            }
        }
    }
}
