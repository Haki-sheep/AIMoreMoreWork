using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private WorkbenchPreferences ReadPreferences() => Store is WorkbenchSessionStore Database ? Database.ReadPreferences() : new();

    private WorkbenchPreferences UpdatePreferences(JsonElement Body)
    {
        if (Store is not WorkbenchSessionStore Database) throw new ApiError(503, "preferences_unavailable", "偏好存储不可用");
        return Database.UpdatePreferences(Previous =>
        {
            var Preferences = Previous;
            foreach (var Entry in Body.EnumerateObject())
            {
                Preferences = Entry.Name switch
                {
                    "theme" => Preferences with { Theme = ReadThemeValue(Entry.Value) },
                    "defaultPermissionMode" => Preferences with { DefaultPermissionMode = ReadPermissionMode(Entry.Value, Entry.Name) },
                    "collapseStepsByDefault" => Preferences with { CollapseStepsByDefault = ReadFlag(Entry) },
                    "typewriterStreaming" => Preferences with { TypewriterStreaming = ReadFlag(Entry) },
                    "sidebarWidth" => Preferences with { SidebarWidth = ReadIntRange(Entry, 200, 420) },
                    "inspectorWidth" => Preferences with { InspectorWidth = ReadIntRange(Entry, 240, 560) },
                    "followUpMode" => Preferences with { FollowUpMode = ReadFollowUpMode(Entry.Value) },
                    "fontFamily" => Preferences with { FontFamily = ReadFontFamily(Entry) },
                    "monoFontFamily" => Preferences with { MonoFontFamily = ReadFontFamily(Entry) },
                    "fontSize" => Preferences with { FontSize = ReadIntRange(Entry, 12, 20) },
                    "shortcuts" => Preferences with { Shortcuts = ReadShortcutPatch(Preferences.Shortcuts, Entry.Value) },
                    _ => throw BadRequest("未知偏好 " + Entry.Name)
                };
            }
            return Preferences;
        });
    }

    private static string ReadThemeValue(JsonElement Value) =>
        Value.ValueKind == JsonValueKind.String && Value.GetString() is "dark" or "light" ? Value.GetString()!
            : throw BadRequest("主题只能为 dark 或 light");

    private static eWorkbenchPermissionMode ReadPermissionMode(JsonElement Value, string Name) =>
        (Value.ValueKind == JsonValueKind.String ? Value.GetString() : null) switch
        {
            "ask" => eWorkbenchPermissionMode.Ask,
            "auto" => eWorkbenchPermissionMode.Auto,
            "full" => eWorkbenchPermissionMode.Full,
            _ => throw BadRequest(Name + " 只能为 ask、auto 或 full")
        };

    private static bool ReadFlag(JsonProperty Entry) => Entry.Value.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? Entry.Value.GetBoolean() : throw BadRequest(Entry.Name + " 必须是布尔值");

    private static eWorkbenchFollowUpMode ReadFollowUpMode(JsonElement Value) =>
        (Value.ValueKind == JsonValueKind.String ? Value.GetString() : null) switch
        {
            "steer" => eWorkbenchFollowUpMode.Steer,
            "queue" => eWorkbenchFollowUpMode.Queue,
            _ => throw BadRequest("followUpMode 只能为 steer 或 queue")
        };

    private static int ReadIntRange(JsonProperty Entry, int Min, int Max) =>
        Entry.Value.ValueKind == JsonValueKind.Number && Entry.Value.TryGetInt32(out int value) && value >= Min && value <= Max
            ? value : throw BadRequest($"{Entry.Name} 必须是 {Min} 到 {Max} 的整数");

    private static string ReadFontFamily(JsonProperty Entry)
    {
        if (Entry.Value.ValueKind != JsonValueKind.String) throw BadRequest(Entry.Name + " 必须是字符串");
        string trimmed = Entry.Value.GetString()!.Trim(' ');
        if (trimmed.Length == 0) return "";
        if (!IsValidFontFamilyName(trimmed)) throw BadRequest(Entry.Name + " 包含不支持的字符或长度超限");
        return trimmed;
    }

    internal static bool IsValidFontFamilyName(string Name)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100 || Name.StartsWith('@')) return false;
        foreach (char c in Name)
        {
            if (char.IsControl(c) || c is '\u2028' or '\u2029' or ';' or '{' or '}' or '"' or '\'' or '\\' or '<' or '>') return false;
        }
        return true;
    }
}
