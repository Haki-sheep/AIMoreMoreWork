using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal static class CliWorkbenchJson
{
    public static JsonElement Field(this JsonElement Data, string Name)
        => Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(Name, out var Value) ? Value : default;

    public static JsonElement CloneIfDefined(this JsonElement Data)
        => Data.ValueKind == JsonValueKind.Undefined ? default : Data.Clone();

    public static string Text(this JsonElement Data, string Name) => Data.Field(Name).AsText();
    public static string AsText(this JsonElement Data) => Data.ValueKind == JsonValueKind.String ? Data.GetString()! : "";
    public static bool Flag(this JsonElement Data, string Name) => Data.Field(Name).ValueKind == JsonValueKind.True;
    public static bool Has(this JsonElement Data, string Name) => Data.Field(Name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    public static string Raw(this JsonElement Data) => Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "" : Data.GetRawText();
    public static string Display(this JsonElement Data) => Data.ValueKind == JsonValueKind.String ? Data.AsText() : Data.Raw();
    public static IEnumerable<JsonElement> Elements(this JsonElement Data)
        => Data.ValueKind == JsonValueKind.Array ? Data.EnumerateArray() : Enumerable.Empty<JsonElement>();

    public static string RequiredText(this JsonElement Data, string Name)
    {
        string value = Data.Text(Name);
        return value.Length > 0 ? value : throw new InvalidDataException("CLI 响应缺少字段 " + Name);
    }

    public static DateTimeOffset Timestamp(this JsonElement Data, DateTimeOffset Default)
    {
        if (Data.ValueKind == JsonValueKind.String && Data.TryGetDateTimeOffset(out var Parsed)) return Parsed;
        if (Data.ValueKind == JsonValueKind.Number && Data.TryGetInt64(out long value))
            return value > 100_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);
        return Default;
    }

    public static string Or(string Value, string Alternative) => Value.Length == 0 ? Alternative : Value;
    public static string? Optional(string Value) => Value.Length == 0 ? null : Value;
    public static bool MatchesCwd(string Cwd, string? Filter)
        => string.IsNullOrWhiteSpace(Filter) || Path.IsPathFullyQualified(Cwd) &&
            AgentCatalog.NormalizePath(Cwd) == AgentCatalog.NormalizePath(Filter);

    public static void RequireInstance(string Id, string Expected)
    {
        if (!string.Equals(Id, Expected, StringComparison.Ordinal))
            throw new ArgumentException("未知工作台实例 " + Id, nameof(Id));
    }

    public static string RequireSession(WorkbenchSeatSession Seat)
        => Seat.ExternalSessionId is { Length: > 0 } Id ? Id : throw new InvalidOperationException("工作台席位缺少外部会话 ID " + Seat.Id);
}
