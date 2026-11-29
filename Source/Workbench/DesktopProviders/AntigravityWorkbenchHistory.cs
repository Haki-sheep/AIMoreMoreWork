using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal static class AntigravityWorkbenchHistory
{
    private const string TypePrefix = "CORTEX_STEP_TYPE_";

    public static bool IsUserInput(JsonElement Step) => Step.DesktopField("userInput").ValueKind == JsonValueKind.Object;
    public static string RequestId(JsonElement Step) => Step.DesktopField("userInput").DesktopText("clientMessageId");
    public static string TurnId(JsonElement Step, int Index) => DesktopWorkbenchJson.FirstText(RequestId(Step), "antigravity-turn-" + Index);
    public static string ItemId(int Index) => "antigravity-step-" + Index;

    public static List<WorkbenchTranscriptItem> Project(string SeatId, List<JsonElement> StepList)
    {
        var ItemList = new List<WorkbenchTranscriptItem>();
        string turnId = "antigravity-turn-0";
        for (int index = 0; index < StepList.Count; index++)
        {
            var Step = StepList[index];
            if (IsUserInput(Step)) turnId = TurnId(Step, index);
            ItemList.AddRange(Items(Step, index, SeatId, turnId));
        }
        return ItemList;
    }

    public static eWorkbenchItemStatus Status(JsonElement Step) => Step.DesktopText("status") switch
    {
        "CORTEX_STEP_STATUS_WAITING" or "CORTEX_STEP_STATUS_PENDING" or "CORTEX_STEP_STATUS_QUEUED" => eWorkbenchItemStatus.Pending,
        "CORTEX_STEP_STATUS_RUNNING" or "CORTEX_STEP_STATUS_GENERATING" => eWorkbenchItemStatus.Running,
        "CORTEX_STEP_STATUS_ERROR" or "CORTEX_STEP_STATUS_FAILED" => eWorkbenchItemStatus.Failed,
        "CORTEX_STEP_STATUS_CANCELED" or "CORTEX_STEP_STATUS_CANCELLED" => eWorkbenchItemStatus.Cancelled,
        _ => eWorkbenchItemStatus.Completed
    };

    public static string Failure(JsonElement Step)
    {
        var Error = Step.DesktopField("errorMessage").DesktopField("error");
        if (Error.ValueKind == JsonValueKind.Undefined) Error = Step.DesktopField("error");
        string detail = DesktopWorkbenchJson.FirstText(
            Error.DesktopText("shortError"), Error.DesktopText("userErrorMessage"), Error.DesktopText("message"), Error.StringValue());
        return detail.Length == 0 && (Status(Step) == eWorkbenchItemStatus.Failed || Step.DesktopField("errorMessage").ValueKind == JsonValueKind.Object)
            ? "Antigravity 步骤执行失败 " + Step.DesktopText("type") : detail;
    }

    public static IEnumerable<WorkbenchTranscriptItem> Items(JsonElement Step, int Index, string SeatId, string TurnId)
    {
        var Metadata = Step.DesktopField("metadata");
        var Timestamp = DesktopWorkbenchJson.ReadTimestamp(Metadata.DesktopField("completedAt"),
            DesktopWorkbenchJson.ReadTimestamp(Metadata.DesktopField("createdAt"), DateTimeOffset.MinValue));
        var eStatus = Status(Step);
        string id = ItemId(Index);
        WorkbenchTranscriptItem Item(eWorkbenchItemKind Kind, string Text, WorkbenchToolDetail? Tool = null, string Suffix = "") =>
            new(id + Suffix, SeatId, TurnId, Kind, eStatus, Text, Tool, null, Index + 1L, Timestamp);

        var Input = Step.DesktopField("userInput");
        if (Input.ValueKind == JsonValueKind.Object)
        {
            string text = string.Join("\n", Input.DesktopField("items").ArrayItems().Select(ItemText).Where(Value => Value.Length != 0));
            yield return Item(eWorkbenchItemKind.UserMessage, DesktopWorkbenchJson.FirstText(text, ItemText(Input.DesktopField("userResponse")), Input.DesktopText("text")));
            yield break;
        }

        var Planner = Step.DesktopField("plannerResponse");
        var Notification = Step.DesktopField("notifyUser");
        if (Planner.ValueKind == JsonValueKind.Object || Notification.ValueKind == JsonValueKind.Object)
        {
            if (eStatus == eWorkbenchItemStatus.Running) eStatus = eWorkbenchItemStatus.Streaming;
            string reasoning = ItemText(Planner.DesktopField("thinking"));
            if (reasoning.Length != 0) yield return Item(eWorkbenchItemKind.Reasoning, reasoning, Suffix: "-reasoning");
            string text = DesktopWorkbenchJson.FirstText(ItemText(Planner.DesktopField("response")), ItemText(Notification.DesktopField("notificationContent")));
            if (text.Length != 0) yield return Item(eWorkbenchItemKind.AssistantMessage, RelayWorkerReport.DisplayText(text));
            yield break;
        }

        string failure = Failure(Step);
        if (Step.DesktopField("errorMessage").ValueKind == JsonValueKind.Object)
        {
            eStatus = eWorkbenchItemStatus.Failed;
            yield return Item(eWorkbenchItemKind.SystemNotice, failure);
            yield break;
        }

        var SystemMessage = Step.DesktopField("systemMessage");
        if (SystemMessage.ValueKind == JsonValueKind.Object)
        {
            string message = ItemText(SystemMessage.DesktopField("message"));
            if (message.Length != 0) yield return NormalizeSystemNotice(Item(eWorkbenchItemKind.SystemNotice, message));
            yield break;
        }

        string type = Step.DesktopText("type");
        if (!type.StartsWith(TypePrefix, StringComparison.Ordinal)) yield break;
        string name = ToPayloadName(type[TypePrefix.Length..]);
        var Payload = Step.DesktopField(name);
        if (Payload.ValueKind != JsonValueKind.Object) yield break;
        var (Arguments, Output, HasError) = ToolContent(name, Payload);
        if (HasError && eStatus != eWorkbenchItemStatus.Cancelled) eStatus = eWorkbenchItemStatus.Failed;
        var Tool = new WorkbenchToolDetail(id, name, Arguments, DesktopWorkbenchJson.FirstText(Output, failure),
            eStatus == eWorkbenchItemStatus.Failed);
        yield return Item(eWorkbenchItemKind.ToolCall, name, Tool);
    }

    public static WorkbenchTranscriptItem NormalizeSystemNotice(WorkbenchTranscriptItem Item)
    {
        if (Item.Kind != eWorkbenchItemKind.SystemNotice || Item.Status == eWorkbenchItemStatus.Failed) return Item;
        var Text = Item.Text.AsSpan().TrimStart();
        if (Text.StartsWith("[Message] timestamp=", StringComparison.OrdinalIgnoreCase) ||
            Text.StartsWith("<SYSTEM_MESSAGE>", StringComparison.OrdinalIgnoreCase) ||
            Text.StartsWith("Reminder:", StringComparison.OrdinalIgnoreCase))
            return Item with { Kind = eWorkbenchItemKind.Reasoning };
        return Item;
    }

    private static (string Arguments, string Output, bool Error) ToolContent(string Name, JsonElement Payload)
    {
        if (Name == "invokeSubagent")
        {
            var AgentList = Payload.DesktopField("subagents").Elements().Select(Agent => new
            {
                typeName = Agent.DesktopText("typeName"), role = Agent.DesktopText("role"), initialPrompt = Agent.DesktopText("initialPrompt")
            }).ToList();
            var ResultList = Payload.DesktopField("results").Elements().Select(Result => new
            {
                conversationId = Result.DesktopText("conversationId"),
                summary = ReadFirstSubagentResult(Result)
            }).ToList();
            string arguments = JsonSerializer.Serialize(new
            {
                subagents = AgentList, results = ResultList, subagentName = Payload.DesktopText("subagentName"),
                role = Payload.DesktopText("role"), prompt = Payload.DesktopText("prompt"),
                conversationId = Payload.DesktopText("conversationId")
            }, WorkbenchWireJson.Options);
            return (arguments, ReadFirstSubagentResult(Payload), false);
        }
        if (Name == "runCommand")
        {
            string command = DesktopWorkbenchJson.FirstText(Payload.DesktopText("commandLine"), Payload.DesktopText("proposedCommandLine"));
            var ExitValue = Payload.DesktopField("exitCode");
            int? exitCode = ExitValue.ValueKind == JsonValueKind.Number && ExitValue.TryGetInt32(out int code) ? code : null;
            string input = JsonSerializer.Serialize(new { commandLine = command, cwd = Payload.DesktopText("cwd"), exitCode }, WorkbenchWireJson.Options);
            return (input, Payload.DesktopField("combinedOutput").DesktopDisplay(), exitCode is not null and not 0);
        }
        if (Name == "codeAction")
            return (Payload.DesktopField("actionSpec").DesktopDisplay(), Payload.DesktopField("actionResult").DesktopDisplay(), false);
        if (Name == "viewFile")
        {
            string input = JsonSerializer.Serialize(new
            {
                absolutePathUri = Payload.DesktopText("absolutePathUri"),
                startLine = Payload.DesktopField("startLine").DesktopDisplay(),
                endLine = Payload.DesktopField("endLine").DesktopDisplay()
            });
            return (input, DesktopWorkbenchJson.FirstText(Payload.DesktopText("content"),
                Payload.DesktopField("lineRangeBytes").ValueKind == JsonValueKind.Undefined ? "" : "文件范围已读取"), false);
        }

        return (DesktopWorkbenchJson.FirstText(Payload.DesktopField("arguments").DesktopDisplay(),
                Payload.DesktopField("input").DesktopDisplay(), Payload.GetRawText()),
            DesktopWorkbenchJson.FirstText(Payload.DesktopField("output").DesktopDisplay(),
                Payload.DesktopField("result").DesktopDisplay(), Payload.DesktopField("combinedOutput").DesktopDisplay()), false);
    }

    private static string ReadFirstSubagentResult(JsonElement Payload) =>
        DesktopWorkbenchJson.FirstText(Payload.DesktopField("summary").DesktopDisplay(),
            Payload.DesktopField("output").DesktopDisplay(), Payload.DesktopField("result").DesktopDisplay(),
            Payload.DesktopField("response").DesktopDisplay(), Payload.DesktopField("message").DesktopDisplay());

    private static string ItemText(JsonElement Value) =>
        DesktopWorkbenchJson.FirstText(Value.StringValue(), Value.DesktopText("text"), Value.DesktopText("content"),
            Value.DesktopField("text").DesktopText("text"), Value.DesktopField("content").DesktopText("text"));

    private static string ToPayloadName(string Value)
    {
        var PartList = Value.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
        return PartList.Length == 0 ? "" : PartList[0] + string.Concat(PartList.Skip(1).Select(Part => char.ToUpperInvariant(Part[0]) + Part[1..]));
    }
}
