using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal static class WorkbenchUsageSamples
{
    public static long? Count(JsonElement Data, string Field)
    {
        var Value = Data.Field(Field);
        return Value.ValueKind == JsonValueKind.Number && Value.TryGetInt64(out long count) && count >= 0 ? count : null;
    }

    public static WorkbenchContextUsage? FromCounts(long? used, long? capacity)
    {
        if (used is null) return null;
        return capacity is > 0 ? new(used, capacity, 100d * used.Value / capacity.Value) : new(used, null, null);
    }

    public static long? PromptTokens(JsonElement Usage, string input, string cacheRead, string cacheWrite)
    {
        if (Count(Usage, input) is not long tokens) return null;
        foreach (string field in new[] { cacheRead, cacheWrite })
        {
            if (!Usage.Has(field)) continue;
            if (Count(Usage, field) is not long cache || cache > long.MaxValue - tokens) return null;
            tokens += cache;
        }
        return tokens;
    }

    public static WorkbenchContextUsage? ReportedWindow(JsonElement Window)
    {
        var Percentage = Window.Field("used_percentage");
        return Percentage.ValueKind == JsonValueKind.Number && Percentage.TryGetDouble(out double percentage) &&
            double.IsFinite(percentage) && percentage >= 0 ? new(null, null, percentage) : null;
    }

    public static void AddCounts(List<WorkbenchContextDetail> Details, string Group, JsonElement Data,
        params (string Key, string Label)[] Fields)
    {
        foreach (var Field in Fields)
            if (Count(Data, Field.Key) is long tokens) Details.Add(new(Group, Field.Label, tokens));
    }

    public static WorkbenchContextUsage? ClaudeReport(JsonElement Data)
    {
        var Usage = FromCounts(Count(Data, "totalTokens"), Count(Data, "rawMaxTokens") ?? Count(Data, "maxTokens"));
        if (Usage is null) return null;
        var DetailList = new List<WorkbenchContextDetail>();
        AddEntries("占用分类", Data.Field("categories"), "name");
        AddCounts(DetailList, "消息明细", Data.Field("messageBreakdown"), ("userMessageTokens", "用户消息"),
            ("assistantMessageTokens", "助手消息"), ("toolCallTokens", "工具调用"), ("toolResultTokens", "工具结果"),
            ("attachmentTokens", "附件"), ("redirectedContextTokens", "重定向上下文"), ("unattributedTokens", "未归类"));
        AddEntries("MCP 工具", Data.Field("mcpTools"), "name");
        AddEntries("系统工具", Data.Field("systemTools"), "name");
        AddEntries("系统提示", Data.Field("systemPromptSections"), "name");
        AddEntries("记忆文件", Data.Field("memoryFiles"), "path");
        AddEntries("技能", Data.Field("skills").Field("skillFrontmatter"), "name");
        AddEntries("智能体", Data.Field("agents"), "agentType");
        return Usage with { Details = DetailList };

        void AddEntries(string group, JsonElement Entries, string key)
        {
            foreach (var Entry in Entries.Elements())
            {
                string label = Entry.Text(key);
                if (label.Length == 0 || Count(Entry, "tokens") is not long tokens) continue;
                if (group == "MCP 工具" && Entry.Text("serverName") is { Length: > 0 } server) label = server + " · " + label;
                DetailList.Add(new(group, label, tokens));
            }
        }
    }
}
