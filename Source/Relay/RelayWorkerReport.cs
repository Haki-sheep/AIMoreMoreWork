using System.Text.Json;

namespace CodexInstanceManager;

public sealed record RelayReviewReport(bool Passed, string Feedback);

public sealed record RelayWorkerReport(string Outcome, string Summary, List<string> Artifacts)
{
    private const string OpenTag = "<mm-report>";
    private const string CloseTag = "</mm-report>";
    private const string Fence = "```";

    public const string FinalReplyInstruction = """
        最终回复末尾附 <mm-report>{"outcome":"completed|needs_decision|failed","summary":"实际结果与验证","artifacts":["产物绝对路径"]}</mm-report>
        无产物填 [] 审核时另加 "review":{"passed":true,"feedback":"审核结论"} passed 按实际填写 true 或 false
        """;

    public RelayReviewReport? Review { get; init; }

    internal JsonElement ToArguments(string taskId)
    {
        var PayloadDict = new Dictionary<string, object>
        {
            ["task_id"] = taskId, ["outcome"] = Outcome, ["summary"] = Summary, ["artifacts"] = Artifacts
        };
        if (Review is not null) PayloadDict["review"] = new { passed = Review.Passed, feedback = Review.Feedback };
        return JsonSerializer.SerializeToElement(PayloadDict);
    }

    public static RelayWorkerReport Parse(string Text, string Agent)
    {
        string Reply = Text.Trim();
        int close = Reply.LastIndexOf(CloseTag, StringComparison.Ordinal);
        bool hasEnvelope = close > 0 && Reply.LastIndexOf(OpenTag, close - 1, StringComparison.Ordinal) >= 0;
        using var Document = (Reply.StartsWith('{') ? TryObject(Reply.AsMemory()) : null)
            ?? (hasEnvelope ? ReadEnvelope(Reply, close, out _) : ReadTailObject(Reply) ?? ReadFence(Reply))
            ?? throw new InvalidDataException(Agent + " 最终回复缺少可解析的回报 JSON");
        var Data = Document.RootElement;
        string? outcome = ReadText(Data, "outcome");
        string? summary = ReadText(Data, "summary");
        if (outcome is not ("completed" or "failed" or "needs_decision") ||
            string.IsNullOrWhiteSpace(summary) || summary.Length > RelayLimits.MaxTextLength ||
            !TryProperty(Data, "artifacts", out var ArtifactsValue) || ArtifactsValue.ValueKind != JsonValueKind.Array ||
            ArtifactsValue.GetArrayLength() > 20)
            throw new InvalidDataException(Agent + " 回复不符合 outcome summary artifacts 契约");

        var ArtifactList = new List<string>();
        foreach (var Value in ArtifactsValue.EnumerateArray())
        {
            string? path = Value.ValueKind == JsonValueKind.String ? Value.GetString() : null;
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || !Path.IsPathFullyQualified(path))
                throw new InvalidDataException(Agent + " 回复的 artifacts 必须为绝对路径");
            ArtifactList.Add(path);
        }
        return new(outcome, summary, ArtifactList) { Review = ReadReview(Data) };
    }

    public static RelayReviewReport? ReadReview(JsonElement Data)
    {
        if (!TryProperty(Data, "review", out var Review) || Review.ValueKind == JsonValueKind.Null) return null;
        if (Review.ValueKind != JsonValueKind.Object || !TryProperty(Review, "passed", out var Passed) ||
            Passed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("review 必须包含 passed 布尔值和 feedback 字符串");
        string? feedback = ReadText(Review, "feedback");
        if (feedback is null || feedback.Length > RelayLimits.MaxTextLength)
            throw new InvalidDataException("review.feedback 必须是有效长度的字符串");
        return new(Passed.GetBoolean(), feedback);
    }

    internal static string DisplayText(string Text)
    {
        string Reply = Text.TrimEnd();
        if (!Reply.EndsWith(CloseTag, StringComparison.Ordinal)) return Text;
        using var Document = ReadEnvelope(Reply, Reply.Length - CloseTag.Length, out int open);
        if (Document is null || ReadText(Document.RootElement, "summary") is not string summary) return Text;
        string Body = Reply[..open].TrimEnd();
        return Body.Length == 0 ? summary : Body;
    }

    private static JsonDocument? ReadEnvelope(string Text, int Close, out int Open)
    {
        Open = Close > 0 ? Text.LastIndexOf(OpenTag, Close - 1, StringComparison.Ordinal) : -1;
        while (Open >= 0)
        {
            var Data = TryObject(Text.AsMemory(Open + OpenTag.Length, Close - Open - OpenTag.Length));
            if (Data is not null) return Data;
            Open = Open > 0 ? Text.LastIndexOf(OpenTag, Open - 1, StringComparison.Ordinal) : -1;
        }
        return null;
    }

    private static JsonDocument? ReadTailObject(string Text)
    {
        if (!Text.EndsWith('}')) return null;
        int start = Text.LastIndexOf('{');
        while (start >= 0)
        {
            var Data = TryObject(Text.AsMemory(start));
            if (Data is not null) return Data;
            start = start > 0 ? Text.LastIndexOf('{', start - 1) : -1;
        }
        return null;
    }

    private static JsonDocument? ReadFence(string Text)
    {
        int close = Text.LastIndexOf(Fence, StringComparison.Ordinal);
        if (close <= 0) return null;
        int open = Text.LastIndexOf(Fence, close - 1, StringComparison.Ordinal);
        if (open < 0) return null;
        int start = open + Fence.Length;
        if (Text.AsSpan(start, close - start).StartsWith("json", StringComparison.OrdinalIgnoreCase)) start += "json".Length;
        return TryObject(Text.AsMemory(start, close - start));
    }

    private static JsonDocument? TryObject(ReadOnlyMemory<char> Value)
    {
        if (!Value.Span.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        try { return JsonDocument.Parse(Value); }
        catch (JsonException) { return null; }
    }

    private static string? ReadText(JsonElement Data, string Name) =>
        TryProperty(Data, Name, out var Value) && Value.ValueKind == JsonValueKind.String ? Value.GetString() : null;

    private static bool TryProperty(JsonElement Data, string Name, out JsonElement Value)
    {
        if (Data.TryGetProperty(Name, out Value)) return true;
        foreach (var Property in Data.EnumerateObject())
        {
            if (!string.Equals(Property.Name, Name, StringComparison.OrdinalIgnoreCase)) continue;
            Value = Property.Value;
            return true;
        }
        return false;
    }

    public static string BuildPrompt(RelayTask Item, string Agent) => $"""
        [AIMoreMoreWork {Agent}] {Item.Id} {Item.Title}
        执行 {Item.Instructions}
        验收 {Item.Acceptance}
        目录 {Item.Channel.WorkingDirectory}
        工作区 {Item.Workspace.Access}
        {string.Join("\n", Item.Workspace.WritePathList)}
        遵守工程规则与写入范围 只读任务禁止写入 禁止委派或调用联调回调 CLI
        恢复时核对历史与产物后接续 管理器保存并回传
        {FinalReplyInstruction}
        """;
}
