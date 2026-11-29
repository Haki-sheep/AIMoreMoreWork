using System.Globalization;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private const int MaxShortcutLength = 64;
    private static readonly string[] ShortcutModifierList = ["Ctrl", "Alt", "Shift", "Meta"];
    private static readonly Dictionary<string, string> ShortcutKeyDict = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = "Enter", ["Return"] = "Enter", ["Tab"] = "Tab", ["Backspace"] = "Backspace",
        ["Escape"] = "Escape", ["Esc"] = "Escape", ["Space"] = "Space", ["Spacebar"] = "Space",
        ["Delete"] = "Delete", ["Del"] = "Delete", ["Insert"] = "Insert", ["Ins"] = "Insert",
        ["Home"] = "Home", ["End"] = "End", ["PageUp"] = "PageUp", ["PageDown"] = "PageDown",
        ["ArrowUp"] = "ArrowUp", ["Up"] = "ArrowUp", ["ArrowDown"] = "ArrowDown", ["Down"] = "ArrowDown",
        ["ArrowLeft"] = "ArrowLeft", ["Left"] = "ArrowLeft", ["ArrowRight"] = "ArrowRight", ["Right"] = "ArrowRight",
        ["Pause"] = "Pause", ["PrintScreen"] = "PrintScreen", ["ContextMenu"] = "ContextMenu",
        ["CapsLock"] = "CapsLock", ["NumLock"] = "NumLock", ["ScrollLock"] = "ScrollLock"
    };

    private static Dictionary<string, string> ReadShortcutPatch(Dictionary<string, string> Current, JsonElement Patch)
    {
        if (Patch.ValueKind != JsonValueKind.Object) throw BadRequest("shortcuts 必须是对象");
        var ShortcutDict = new Dictionary<string, string>(Current, StringComparer.Ordinal);
        var ActionHashList = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Entry in Patch.EnumerateObject())
        {
            if (!WorkbenchPreferences.IsShortcutAction(Entry.Name)) throw BadRequest("未知快捷键动作 " + Entry.Name);
            if (!ActionHashList.Add(Entry.Name)) throw BadRequest("快捷键动作重复 " + Entry.Name);
            if (Entry.Value.ValueKind != JsonValueKind.String || NormalizeShortcut(Entry.Value.GetString()!) is not { } Shortcut)
                throw BadRequest("快捷键格式无效 " + Entry.Name);
            ShortcutDict[Entry.Name] = Shortcut;
        }
        var BindingDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var Entry in ShortcutDict)
        {
            if (Entry.Value.Length == 0) continue;
            if (BindingDict.TryGetValue(Entry.Value, out string? otherAction))
                throw BadRequest($"快捷键 {Entry.Value} 已同时绑定 {otherAction} 与 {Entry.Key}");
            BindingDict.Add(Entry.Value, Entry.Key);
        }
        return ShortcutDict;
    }

    private static string? NormalizeShortcut(string Value)
    {
        if (Value.Length > MaxShortcutLength || Value.Any(char.IsControl)) return null;
        string compact = string.Concat(Value.Where(Character => !char.IsWhiteSpace(Character)));
        if (compact.Length == 0 || compact == "+") return compact;
        string[] PartList = compact.EndsWith("++", StringComparison.Ordinal)
            ? [.. compact[..^2].Split('+'), "+"]
            : compact.Split('+');
        if (PartList.Length > ShortcutModifierList.Length + 1 || NormalizeShortcutKey(PartList[^1]) is not { } Key) return null;
        var ModifierHashList = new HashSet<string>(StringComparer.Ordinal);
        foreach (string Part in PartList.AsSpan(0, PartList.Length - 1))
        {
            string? modifier = Part.ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => "Ctrl",
                "ALT" or "OPTION" => "Alt",
                "SHIFT" => "Shift",
                "META" or "CMD" or "COMMAND" or "WIN" or "WINDOWS" => "Meta",
                _ => null
            };
            if (modifier is null || !ModifierHashList.Add(modifier)) return null;
        }
        return string.Join("+", ShortcutModifierList.Where(ModifierHashList.Contains).Append(Key));
    }

    private static string? NormalizeShortcutKey(string Value)
    {
        if (Value.Length == 1 && Value[0] is >= '!' and <= '~') return Value.ToUpperInvariant();
        if (ShortcutKeyDict.TryGetValue(Value, out string? key)) return key;
        if (Value.Length is 2 or 3 && Value[0] is 'F' or 'f' && Value[1] != '0' &&
            int.TryParse(Value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int functionKey) && functionKey is >= 1 and <= 24)
            return "F" + functionKey.ToString(CultureInfo.InvariantCulture);
        return null;
    }
}
