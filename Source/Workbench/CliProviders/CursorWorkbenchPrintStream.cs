using System.Text;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class CursorWorkbenchPrintStream(CliWorkbenchTurn Turn)
{
    private readonly StringBuilder Text = new();
    private readonly Dictionary<string, WorkbenchToolDetail> ToolDict = new(StringComparer.Ordinal);
    private string ItemId => Turn.Id + ":assistant";
    public JsonElement Result { get; private set; }

    public async Task ReadAsync(string Line)
    {
        using var Document = JsonDocument.Parse(Line);
        var Data = Document.RootElement;
        string sessionId = Data.Text("session_id");
        if (sessionId.Length > 0 && !string.Equals(sessionId, Turn.SessionId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Cursor stream-json 返回了不同会话 " + sessionId);
        switch (Data.Text("type"))
        {
            case "assistant" when Data.Has("timestamp_ms") && !Data.Has("model_call_id"):
                foreach (var Part in Data.Field("message").Field("content").Elements())
                {
                    if (Part.Text("type") != "text") continue;
                    string fragment = Part.Text("text");
                    Text.Append(fragment);
                    await Turn.DeltaAsync(WorkbenchEventTypes.TextDelta, ItemId, fragment).ConfigureAwait(false);
                }
                break;
            case "tool_call":
                await ReadToolAsync(Data).ConfigureAwait(false);
                break;
            case "result":
                Result = Data.Clone();
                break;
        }
    }

    public async Task CompleteAsync()
    {
        string text = CliWorkbenchJson.Or(Result.Text("result"), Text.ToString());
        if (Text.Length == 0) await Turn.DeltaAsync(WorkbenchEventTypes.TextDelta, ItemId, text).ConfigureAwait(false);
        if (text.Length > 0) await Turn.ItemAsync(ItemId, eWorkbenchItemKind.AssistantMessage, eWorkbenchItemStatus.Completed, text).ConfigureAwait(false);
    }

    private async Task ReadToolAsync(JsonElement Data)
    {
        string callId = Data.RequiredText("call_id");
        var Call = Data.Field("tool_call");
        var Entry = Call.ValueKind == JsonValueKind.Object ? Call.EnumerateObject().FirstOrDefault() : default;
        var Previous = ToolDict.GetValueOrDefault(callId);
        string name = Entry.Value.ValueKind == JsonValueKind.Undefined ? Previous?.Name ?? callId : Entry.Name;
        string input = CliWorkbenchJson.Or(Entry.Value.Field("args").Raw(), Previous?.InputJson ?? "");
        var Result = Entry.Value.Field("result");
        bool error = Result.Has("error") || Result.Has("failure") || Data.Text("subtype") == "failed";
        var Tool = new WorkbenchToolDetail(callId, name, input, Result.Display(), error);
        ToolDict[callId] = Tool;
        var eStatus = error ? eWorkbenchItemStatus.Failed : Data.Text("subtype") == "completed" ? eWorkbenchItemStatus.Completed : eWorkbenchItemStatus.Running;
        await Turn.ItemAsync(callId, eWorkbenchItemKind.ToolCall, eStatus, name, Tool).ConfigureAwait(false);
    }
}
