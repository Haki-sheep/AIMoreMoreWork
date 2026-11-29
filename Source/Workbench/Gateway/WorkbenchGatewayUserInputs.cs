using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private const string QuestionCloseTag = "</miedeck-questions>";

    private async Task AnswerUserInputAsync(string SeatId, string ItemId, JsonElement Body, CancellationToken Cancellation)
    {
        var Answers = Field(Body, "answers");
        bool dismiss = Flag(Body, "dismiss", false);
        if (dismiss ? Answers.ValueKind != JsonValueKind.Undefined : Answers.ValueKind != JsonValueKind.Object)
            throw BadRequest("请选择跳过或按问题 ID 提交答案");
        WorkbenchSeatSession Seat;
        WorkbenchUserInput Input;
        Task? FinishingTurn = null;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            var Item = FindItem(SeatId, ItemId);
            if (Item is not { Status: eWorkbenchItemStatus.Pending, UserInput: { } Pending }) throw UserInputClosed();
            var Turn = TurnDict.GetValueOrDefault(SeatId);
            if (!Pending.FollowUp && (Turn is null || Turn.Token.IsCancellationRequested || Turn.NativeTurnId != Item.TurnId))
                throw UserInputClosed();
            if (dismiss)
            {
                if (!Pending.FollowUp) throw BadRequest("请回答提问或停止当前轮次");
                var EventList = new List<WorkbenchEventEnvelope>();
                Atomic(() =>
                {
                    RecordItem(Item with { Status = eWorkbenchItemStatus.Cancelled }, WorkbenchEventTypes.ItemUpsert, EventList);
                    return true;
                });
                PublishEvents(EventList);
                return;
            }
            Input = Pending;
            if (Pending.FollowUp && Turn is { Finishing: true } && Turn.TurnId == Item.TurnId) FinishingTurn = Turn.Completion;
        }

        var QuestionDict = Input.Questions.ToDictionary(Question => Question.Id, StringComparer.Ordinal);
        var AnswerDict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var Entry in Answers.EnumerateObject())
        {
            if (!QuestionDict.TryGetValue(Entry.Name, out var Question) || Entry.Value.ValueKind != JsonValueKind.String ||
                Entry.Value.GetString() is not { Length: <= 8192 } answer || string.IsNullOrWhiteSpace(answer) ||
                !AnswerDict.TryAdd(Entry.Name, answer)) throw BadRequest("存在无效的问题或答案");
            if (!Question.IsOther && Question.Options.Count > 0 && !Question.Options.Any(Option => Option.Label == answer))
                throw BadRequest("请从给定选项中选择答案");
        }
        if (AnswerDict.Count != QuestionDict.Count) throw BadRequest("请回答所有问题");
        if (Input.FollowUp)
        {
            if (FinishingTurn is not null) await FinishingTurn.WaitAsync(Cancellation).ConfigureAwait(false);
            var BodyWithAnswer = WorkbenchWireJson.ToElement(new
            {
                clientRequestId = "answer:" + ItemId,
                prompt = "对上一轮提问的回答：\n" + string.Join("\n", Input.Questions.Select(Question => $"{Question.Question}\n{AnswerDict[Question.Id]}"))
            });
            await QueueMessageAsync(SeatId, BodyWithAnswer, Cancellation, AnswerItemId: ItemId).ConfigureAwait(false);
            return;
        }
        if (!await RequireProvider(Seat.Provider).TryAnswerUserInputAsync(Seat, ItemId, AnswerDict, Cancellation).ConfigureAwait(false))
            throw UserInputClosed();
    }

    private WorkbenchTranscriptItem? FindPendingFollowUp(string SeatId) => Store is WorkbenchSessionStore Database
        ? Database.FindPendingFollowUp(SeatId)
        : Store.ListItems(SeatId).LastOrDefault(Item => Item.Status == eWorkbenchItemStatus.Pending && Item.UserInput is { FollowUp: true });

    private static string QuestionOpenTag(string Token) => "<miedeck-questions token=" + Token + ">";

    private static string FollowUpInstructions(string Token, string Prompt) =>
        (WorkbenchPlans.GuidanceFor(Prompt) is { } Guidance ? Guidance + "\n\n" : "") +
        "[MieDeck 交互约定] 仅当需要由用户作决定时，在回复末尾单独一行输出下列区块，勿使用代码围栏。" +
        "替换示例为实际的 1 至 3 个问题，用用户的语言。每题 ID 唯一，每个选项有 label 和 description。" +
        "可以用空 options 表示文字回答，isOther=true 允许自定义答案。不要请求密码或密钥。发出提问后等待用户回答。\n" +
        QuestionOpenTag(Token) + "\n" +
        "[{\"id\":\"decision\",\"header\":\"标题\",\"question\":\"要问的问题\",\"options\":[{\"label\":\"选项 A\",\"description\":\"说明\"},{\"label\":\"选项 B\",\"description\":\"说明\"}],\"isOther\":true}]\n" + QuestionCloseTag;

    private void RecordFollowUpQuestion(ActiveTurn Turn, string TurnId, List<WorkbenchEventEnvelope> EventList)
    {
        string seatId = Turn.Request.SeatId;
        var Reply = Store is WorkbenchSessionStore Database ? Database.FindLatestAssistantReply(seatId, TurnId)
            : Store.ListItems(seatId).LastOrDefault(Item => Item.TurnId == TurnId &&
                Item.Kind == eWorkbenchItemKind.AssistantMessage && Item.Phase != "commentary" && Item.Text.Length > 0);
        if (Reply is null) return;
        string tag = QuestionOpenTag(Turn.QuestionToken);
        string text = Reply.Text.TrimEnd();
        int start = text.LastIndexOf(tag, StringComparison.Ordinal);
        if (start < 0 || (start != 0 && text[start - 1] != '\n')) return;
        var QuestionList = ReadFollowUpQuestions(text.AsSpan(start + tag.Length).Trim());
        string visible = text[..start].TrimEnd();
        RecordItem(Reply with { Text = visible }, WorkbenchEventTypes.ItemUpsert, EventList);
        var Item = QuestionList is null
            ? new WorkbenchTranscriptItem("input:" + NewId(), seatId, TurnId, eWorkbenchItemKind.SystemNotice, eWorkbenchItemStatus.Failed,
                "Agent 的提问格式有误，可以请它重新提问", null, null, 0, DateTimeOffset.UtcNow)
            : new WorkbenchTranscriptItem("input:" + NewId(), seatId, TurnId, eWorkbenchItemKind.UserInput,
                eWorkbenchItemStatus.Pending, "", null, null, 0, DateTimeOffset.UtcNow, UserInput: new(QuestionList, FollowUp: true));
        RecordItem(Item, WorkbenchEventTypes.ItemUpsert, EventList);
    }

    private static List<WorkbenchUserInputQuestion>? ReadFollowUpQuestions(ReadOnlySpan<char> Content)
    {
        if (!Content.EndsWith(QuestionCloseTag, StringComparison.Ordinal) || Content.Length > 16_384) return null;
        List<WorkbenchUserInputQuestion>? QuestionList;
        try { QuestionList = JsonSerializer.Deserialize<List<WorkbenchUserInputQuestion>>(Content[..^QuestionCloseTag.Length].Trim(), WorkbenchWireJson.Options); }
        catch (JsonException) { return null; }
        if (QuestionList is not { Count: >= 1 and <= 3 } || QuestionList.Any(Question => Question is null ||
            string.IsNullOrWhiteSpace(Question.Id) || string.IsNullOrWhiteSpace(Question.Question) || Question.IsSecret ||
            Question.Options is null || Question.Options.Count > 6 || Question.Options.Any(Option => Option is null || string.IsNullOrWhiteSpace(Option.Label))) ||
            QuestionList.Select(Question => Question.Id).Distinct(StringComparer.Ordinal).Count() != QuestionList.Count) return null;
        return QuestionList;
    }

    private static ApiError UserInputClosed() => new(409, "user_input_closed", "该提问已提交或已结束");
}
