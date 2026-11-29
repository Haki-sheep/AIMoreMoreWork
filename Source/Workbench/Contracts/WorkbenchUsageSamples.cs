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
}
