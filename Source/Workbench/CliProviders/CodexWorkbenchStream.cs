using System.Text;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class CodexWorkbenchStream(JsonRpcStdioClient Rpc, CliWorkbenchTurn Turn, CliWorkbenchTurns Turns, CodexWorkbenchUserInputs UserInputs)
{
    private sealed class ToolOutput
    {
        private const int MaxChars = 128 * 1024;
        private const string TruncatedSuffix = "\n[输出已截断]";
        private readonly StringBuilder Buffer = new();
        private bool truncated;

        public void Append(string Fragment)
        {
            if (truncated) return;
            int available = MaxChars - TruncatedSuffix.Length - Buffer.Length;
            int count = Math.Min(available, Fragment.Length);
            if (count < Fragment.Length)
            {
                truncated = true;
                if (count > 0 && char.IsHighSurrogate(Fragment[count - 1])) count--;
            }
            Buffer.Append(Fragment, 0, count);
        }

        public string Snapshot() => Buffer.ToString() + (truncated ? TruncatedSuffix : "");

        public static string Bound(string Value)
        {
            if (Value.Length <= MaxChars) return Value;
            var Output = new ToolOutput();
            Output.Append(Value);
            return Output.Snapshot();
        }
    }

    private readonly Dictionary<string, WorkbenchTranscriptItem> ToolItemDict = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolOutput> ToolOutputDict = new(StringComparer.Ordinal);

    #region Frames
    public async Task<eWorkbenchCommandState?> ReadAsync(JsonRpcStdioClient.Message Message)
    {
        var Data = Message.Params;
        var RemoteTurn = Data.Field("turn");
        string turnId = CliWorkbenchJson.Or(Data.Text("turnId"), RemoteTurn.Text("id"));
        if (turnId.Length > 0 && turnId != Turn.Id)
        {
            if (Message.Id.ValueKind != JsonValueKind.Undefined)
                await Rpc.RejectAsync(Message.Id, -32601, "No matching active workbench turn", Turn.Token).ConfigureAwait(false);
            return null;
        }
        if (Message.Id.ValueKind != JsonValueKind.Undefined)
        {
            if (Message.Method == "item/tool/requestUserInput")
                await UserInputs.OpenAsync(Turn, Rpc, Message).ConfigureAwait(false);
            else await RespondToRequestAsync(Message).ConfigureAwait(false);
            return null;
        }
        switch (Message.Method)
        {
            case "thread/tokenUsage/updated" when Data.Text("threadId") == Turn.SessionId:
                var Tokens = Data.Field("tokenUsage");
                var Last = Tokens.Field("last");
                if (WorkbenchUsageSamples.FromCounts(WorkbenchUsageSamples.Count(Last, "totalTokens"),
                    WorkbenchUsageSamples.Count(Tokens, "modelContextWindow")) is { } Usage)
                {
                    var DetailList = new List<WorkbenchContextDetail>();
                    WorkbenchUsageSamples.AddCounts(DetailList, "最近一次请求", Last, ("inputTokens", "输入"),
                        ("cachedInputTokens", "其中：缓存输入"), ("outputTokens", "输出"), ("reasoningOutputTokens", "其中：推理输出"));
                    await Turn.ContextAsync(Usage with { Details = DetailList }).ConfigureAwait(false);
                }
                break;
            case "turn/plan/updated":
                await Turn.PlanAsync(Data.Field("plan"), "step").ConfigureAwait(false);
                break;
            case "serverRequest/resolved":
                await UserInputs.CloseAsync(Turn, Data.Field("requestId")).ConfigureAwait(false);
                break;
            case "item/agentMessage/delta":
            case "item/plan/delta":
                await Turn.DeltaAsync(WorkbenchEventTypes.TextDelta, Data.RequiredText("itemId"), Data.Text("delta")).ConfigureAwait(false);
                break;
            case "item/reasoning/summaryTextDelta":
            case "item/reasoning/textDelta":
                await Turn.DeltaAsync(WorkbenchEventTypes.ReasoningDelta, Data.RequiredText("itemId"), Data.Text("delta")).ConfigureAwait(false);
                break;
            case "item/started":
            case "item/completed":
                await PublishItemAsync(Data.Field("item"), Message.Method == "item/completed").ConfigureAwait(false);
                break;
            case "item/commandExecution/outputDelta":
            case "item/fileChange/outputDelta":
            case "item/mcpToolCall/progress":
                await PublishToolOutputAsync(Data, Message.Method).ConfigureAwait(false);
                break;
            case "turn/completed":
            case "turn/failed":
                foreach (var Item in RemoteTurn.Field("items").Elements())
                    await PublishItemAsync(Item, true).ConfigureAwait(false);
                if (Message.Method == "turn/failed" || RemoteTurn.Text("status") == "failed")
                {
                    string error = CliWorkbenchJson.Or(RemoteTurn.Field("error").Text("message"), Data.Field("error").Text("message"));
                    throw new IOException(CliWorkbenchJson.Or(error, "Codex 轮次失败 " + Turn.Id));
                }
                return RemoteTurn.Text("status") is "interrupted" or "cancelled"
                    ? eWorkbenchCommandState.Cancelled : eWorkbenchCommandState.Completed;
            case "error":
                await Turn.EmitAsync(WorkbenchEventTypes.Error, "", new
                {
                    message = CliWorkbenchJson.Or(Data.Field("error").Text("message"), Data.Text("message")),
                    willRetry = Data.Flag("willRetry")
                }).ConfigureAwait(false);
                break;
        }
        return null;
    }

    private async Task RespondToRequestAsync(JsonRpcStdioClient.Message Message)
    {
        var Data = Message.Params;
        string? title = Message.Method switch
        {
            "item/commandExecution/requestApproval" => "执行命令",
            "item/fileChange/requestApproval" => "修改文件",
            "item/permissions/requestApproval" => "授予权限",
            _ => null
        };
        if (title is null)
        {
            await Rpc.RejectAsync(Message.Id, -32601, "Unsupported Codex client request " + Message.Method, Turn.Token).ConfigureAwait(false);
            return;
        }
        var Permissions = Data.Field("permissions");
        string approvalId = Turn.Id + ":approval:" + Message.Id.Raw();
        string description = Data.Text("reason");
        if (Permissions.ValueKind == JsonValueKind.Object) description = (description + "\n" + Permissions.Raw()).Trim();
        var Approval = new WorkbenchApprovalDetail(approvalId, Message.Method, title, description,
            Data.Text("command"), CliWorkbenchJson.Or(Data.Text("grantRoot"), Data.Text("cwd")), false, null);
        try
        {
            await Turns.HandleApprovalAsync(Turn, Approval, eDecision =>
            {
                bool approved = eDecision == eWorkbenchApprovalDecision.Approve;
                object Result = Message.Method == "item/permissions/requestApproval"
                    ? new { permissions = approved ? (object)Permissions : new { }, scope = "turn" }
                    : new { decision = approved ? "accept" : "decline" };
                return Rpc.RespondAsync(Message.Id, Result, Turn.Token);
            }, Turn.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Turn.Token.IsCancellationRequested)
        {
            if (Rpc.IsHealthy)
            {
                object Result = Message.Method == "item/permissions/requestApproval" ? new { permissions = new { }, scope = "turn" } : new { decision = "cancel" };
                await Rpc.RespondAsync(Message.Id, Result, CancellationToken.None).ConfigureAwait(false);
            }
            throw;
        }
    }
    #endregion

    #region Tool output
    private async Task PublishItemAsync(JsonElement Item, bool Completed)
    {
        var Value = ReadItem(Item, Turn.Request.SeatId, Turn.Id, Completed, DateTimeOffset.UtcNow);
        if (Value is null || Value.Kind == eWorkbenchItemKind.UserMessage) return;
        if (Value.Tool is { } Tool)
        {
            if (Completed && ToolOutputDict.Remove(Value.ItemId, out var Output) && Tool.OutputText.Length == 0)
                Tool = Tool with { OutputText = Output.Snapshot() };
            if (Tool.OutputText.Length == 0 && ToolItemDict.GetValueOrDefault(Value.ItemId)?.Tool is { } Previous)
                Tool = Tool with { OutputText = Previous.OutputText };
            Value = Value with { Tool = Tool };
            ToolItemDict[Value.ItemId] = Value;
        }
        if (Value.Text.Length > 0 || Value.Tool is not null || !Completed && Value.Phase is not null)
            await Turn.ItemAsync(Value.ItemId, Value.Kind, Value.Status, Value.Text, Value.Tool, Phase: Value.Phase).ConfigureAwait(false);
    }

    private async Task PublishToolOutputAsync(JsonElement Data, string Method)
    {
        string itemId = Data.RequiredText("itemId");
        string fragment = CliWorkbenchJson.Or(Data.Text("delta"), Data.Text("message"));
        if (fragment.Length == 0) return;
        var Item = ToolItemDict.GetValueOrDefault(itemId);
        if (Item is null)
        {
            string name = Method.Split('/')[1];
            Item = new(itemId, Turn.Request.SeatId, Turn.Id, eWorkbenchItemKind.ToolCall, eWorkbenchItemStatus.Running, name,
                new(itemId, name, "", "", false), null, 0, DateTimeOffset.UtcNow);
        }
        var Tool = Item.Tool!;
        if (!ToolOutputDict.TryGetValue(itemId, out var Output))
        {
            Output = new ToolOutput();
            Output.Append(Tool.OutputText);
            ToolOutputDict.Add(itemId, Output);
        }
        Output.Append(fragment);
        ToolItemDict[itemId] = Item;
        await Turn.EmitAsync(WorkbenchEventTypes.ToolUpdate, itemId, new
        {
            Tool.CallId,
            Tool.Name,
            Tool.InputJson,
            outputDelta = fragment,
            outputText = fragment,
            Tool.IsError,
            Item.Status,
            Item.Text
        }).ConfigureAwait(false);
    }

    public async Task FlushToolOutputsAsync()
    {
        foreach (var Entry in ToolOutputDict)
        {
            var Item = ToolItemDict[Entry.Key];
            var Tool = Item.Tool! with { OutputText = Entry.Value.Snapshot() };
            await Turn.ItemAsync(Item.ItemId, Item.Kind, Item.Status, Item.Text, Tool).ConfigureAwait(false);
        }
        ToolOutputDict.Clear();
    }
    #endregion

    #region Item mapping
    public static WorkbenchTranscriptItem? ReadItem(JsonElement Item, string SeatId, string TurnId, bool Completed, DateTimeOffset Timestamp)
    {
        string type = Item.Text("type");
        var eKind = type switch
        {
            "userMessage" => eWorkbenchItemKind.UserMessage,
            "agentMessage" or "plan" => eWorkbenchItemKind.AssistantMessage,
            "reasoning" => eWorkbenchItemKind.Reasoning,
            "commandExecution" or "fileChange" or "mcpToolCall" or "dynamicToolCall" or "collabAgentToolCall" or "functionCallOutput" or
                "webSearch" or "imageView" or "imageGeneration" => eWorkbenchItemKind.ToolCall,
            _ => eWorkbenchItemKind.SystemNotice
        };
        string id = Item.Text("id");
        if (eKind == eWorkbenchItemKind.SystemNotice || id.Length == 0) return null;
        var eStatus = eWorkbenchItemStatus.Completed;
        WorkbenchToolDetail? Tool = null;
        string text;
        switch (eKind)
        {
            case eWorkbenchItemKind.UserMessage:
                text = JoinText(Item.Field("content").Elements().Where(Part => Part.Text("type") == "text").Select(Part => Part.Text("text")));
                break;
            case eWorkbenchItemKind.Reasoning:
                text = CliWorkbenchJson.Or(JoinText(Item.Field("summary").Elements().Select(Part => Part.AsText())),
                    JoinText(Item.Field("content").Elements().Select(Part => Part.AsText())));
                if (!Completed) eStatus = eWorkbenchItemStatus.Streaming;
                break;
            case eWorkbenchItemKind.ToolCall:
                eStatus = Item.Text("status") switch
                {
                    "failed" => eWorkbenchItemStatus.Failed,
                    "declined" or "denied" or "interrupted" or "cancelled" or "canceled" => eWorkbenchItemStatus.Cancelled,
                    "pending" => eWorkbenchItemStatus.Pending,
                    "inProgress" => eWorkbenchItemStatus.Running,
                    "completed" => eWorkbenchItemStatus.Completed,
                    _ => Completed ? eWorkbenchItemStatus.Completed : eWorkbenchItemStatus.Running
                };
                var ExitValue = Item.Field("exitCode");
                int? exitCode = ExitValue.ValueKind == JsonValueKind.Number && ExitValue.TryGetInt32(out int code) ? code : null;
                bool isError = eStatus != eWorkbenchItemStatus.Cancelled && (eStatus == eWorkbenchItemStatus.Failed || Item.Has("error") ||
                    exitCode is not null and not 0 || Item.Field("success").ValueKind == JsonValueKind.False ||
                    Item.Field("result").Flag("isError"));
                if (isError) eStatus = eWorkbenchItemStatus.Failed;
                string name = CliWorkbenchJson.Or(Item.Text("tool"), CliWorkbenchJson.Or(Item.Text("name"), type));
                if (type == "collabAgentToolCall")
                {
                    name = name switch
                    {
                        "spawnAgent" => "spawn_agent",
                        "sendInput" => "send_input",
                        "resumeAgent" => "resume_agent",
                        "closeAgent" => "close_agent",
                        _ => name
                    };
                    var States = Item.Field("agentsStates");
                    string Report = States.ValueKind == JsonValueKind.Object
                        ? JoinText(States.EnumerateObject().Select(Agent => Agent.Value.Text("message"))) : "";
                    string Prompt = Item.Text("prompt");
                    Tool = new(id, name, Item.GetRawText(), ToolOutput.Bound(Report), isError);
                    text = CliWorkbenchJson.Or(Prompt, name);
                    break;
                }
                string input = type switch
                {
                    "commandExecution" => JsonSerializer.Serialize(new { command = Item.Text("command"), cwd = Item.Text("cwd"), exitCode }, WorkbenchWireJson.Options),
                    "fileChange" => Item.Field("changes").Raw(),
                    "webSearch" => JsonSerializer.Serialize(new { query = Item.Text("query") }),
                    "imageView" => JsonSerializer.Serialize(new { path = Item.Text("path") }),
                    _ => Item.Field("arguments").Raw()
                };
                string output = type == "imageGeneration" ? CliWorkbenchJson.Or(Item.Text("savedPath"), Item.Field("error").Display())
                    : CliWorkbenchJson.Or(Item.Text("aggregatedOutput"), CliWorkbenchJson.Or(Item.Field("result").Display(),
                    CliWorkbenchJson.Or(Item.Field("error").Display(), CliWorkbenchJson.Or(Item.Field("contentItems").Display(), Item.Field("output").Display()))));
                Tool = new(id, name, input, ToolOutput.Bound(output), isError);
                text = type == "commandExecution" ? CliWorkbenchJson.Or(Item.Text("command"), name) : name;
                break;
            default:
                text = Item.Text("text");
                if (!Completed) eStatus = eWorkbenchItemStatus.Streaming;
                break;
        }
        string? phase = type == "plan" ? "commentary" : type == "agentMessage" ? Item.Text("phase") switch
        {
            "commentary" => "commentary",
            "final_answer" => "final",
            _ => null
        } : null;
        return new(id, SeatId, TurnId, eKind, eStatus, text, Tool, null, 0, Timestamp, Phase: phase);
    }

    private static string JoinText(IEnumerable<string> PartList) => string.Join("\n", PartList.Where(Part => Part.Length > 0));
    #endregion
}
