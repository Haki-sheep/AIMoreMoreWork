using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class CodexWorkbenchUserInputs
{
    private sealed record PendingInput(CliWorkbenchTurn Turn, JsonRpcStdioClient Rpc, JsonElement RequestId,
        WorkbenchTranscriptItem Item, SemaphoreSlim Gate);

    private readonly ConcurrentDictionary<string, PendingInput> PendingDict = new(StringComparer.Ordinal);

    public async Task OpenAsync(CliWorkbenchTurn Turn, JsonRpcStdioClient Rpc, JsonRpcStdioClient.Message Message)
    {
        List<WorkbenchUserInputQuestion> QuestionList;
        try
        {
            QuestionList = Message.Params.Field("questions").Elements().Select(Question => new WorkbenchUserInputQuestion(
                Question.RequiredText("id"), Question.Text("header"), Question.RequiredText("question"),
                Question.Field("options").Elements().Select(Option => new WorkbenchUserInputOption(
                    Option.RequiredText("label"), Option.Text("description"))).ToList(),
                Question.Flag("isOther"), Question.Flag("isSecret"))).ToList();
            if (QuestionList.Count == 0 || QuestionList.Select(Question => Question.Id).Distinct(StringComparer.Ordinal).Count() != QuestionList.Count)
                throw new InvalidDataException("提问为空或存在重复问题 ID");
        }
        catch (InvalidDataException Error)
        {
            await Rpc.RejectAsync(Message.Id, -32602, Error.Message, Turn.Token).ConfigureAwait(false);
            return;
        }

        string itemId = "input:" + Guid.NewGuid().ToString("N");
        var Item = new WorkbenchTranscriptItem(itemId, Turn.Request.SeatId, Turn.Id, eWorkbenchItemKind.UserInput,
            eWorkbenchItemStatus.Pending, "", null, null, 0, DateTimeOffset.UtcNow, UserInput: new(QuestionList));
        var Pending = new PendingInput(Turn, Rpc, Message.Id, Item, new(1, 1));
        PendingDict[itemId] = Pending;
        await PublishAsync(Pending, eWorkbenchItemStatus.Pending).ConfigureAwait(false);
    }

    public async Task<bool> TryAnswerAsync(string SeatId, string ItemId, IReadOnlyDictionary<string, string> AnswerDict, CancellationToken Cancellation)
    {
        if (!PendingDict.TryGetValue(ItemId, out var Pending) || Pending.Item.SeatId != SeatId) return false;
        await Pending.Gate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            if (!PendingDict.ContainsKey(ItemId) || Pending.Turn.Token.IsCancellationRequested) return false;
            var Answers = AnswerDict.ToDictionary(Entry => Entry.Key, Entry => new { answers = new[] { Entry.Value } }, StringComparer.Ordinal);
            try { await Pending.Rpc.RespondAsync(Pending.RequestId, new { answers = Answers }, Pending.Turn.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (Pending.Turn.Token.IsCancellationRequested) { return false; }
            try { await PublishAsync(Pending, eWorkbenchItemStatus.Completed).ConfigureAwait(false); }
            finally { PendingDict.TryRemove(ItemId, out _); }
            return true;
        }
        finally { Pending.Gate.Release(); }
    }

    public async Task CloseAsync(CliWorkbenchTurn Turn, JsonElement? RequestId = null)
    {
        string? requestKey = RequestId is { } Id ? RequestKey(Id) : null;
        foreach (var Pending in PendingDict.Values.Where(Entry => Entry.Turn == Turn &&
            (RequestId is null || requestKey is not null && RequestKey(Entry.RequestId) == requestKey)))
        {
            await Pending.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (PendingDict.TryRemove(Pending.Item.ItemId, out _))
                    await PublishAsync(Pending, eWorkbenchItemStatus.Cancelled).ConfigureAwait(false);
            }
            finally { Pending.Gate.Release(); }
        }
    }

    private static string? RequestKey(JsonElement Id) => Id.ValueKind switch
    {
        JsonValueKind.String => "s:" + Id.GetString(),
        JsonValueKind.Number when Id.TryGetInt64(out long value) => "n:" + value.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static Task PublishAsync(PendingInput Pending, eWorkbenchItemStatus Status) =>
        Pending.Turn.EmitAsync(WorkbenchEventTypes.ItemUpsert, Pending.Item.ItemId, Pending.Item with { Status = Status });
}
