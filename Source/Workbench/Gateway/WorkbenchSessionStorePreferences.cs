using System.Globalization;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchSessionStore
{
    public WorkbenchPreferences ReadPreferences()
    {
        var PreferenceDict = Read("SELECT key,value FROM workbench_preferences", Reader => (Key: Reader.GetString(0), Value: Reader.GetString(1)), [])
            .ToDictionary(Entry => Entry.Key, Entry => Entry.Value, StringComparer.Ordinal);
        var Defaults = new WorkbenchPreferences();
        if (PreferenceDict.TryGetValue("ui.shortcuts", out string? shortcuts))
        {
            var SavedShortcutDict = JsonSerializer.Deserialize<Dictionary<string, string>>(shortcuts, WorkbenchWireJson.Options)
                ?? throw new InvalidDataException("快捷键偏好必须是 JSON 对象");
            foreach (var Entry in SavedShortcutDict) Defaults.Shortcuts[Entry.Key] = Entry.Value;
        }
        return new(
            PreferenceDict.GetValueOrDefault("ui.theme", Defaults.Theme),
            PreferenceDict.TryGetValue("ui.defaultPermissionMode", out string? mode) ? Enum.Parse<eWorkbenchPermissionMode>(mode, true) : Defaults.DefaultPermissionMode,
            ReadFlag("ui.collapseStepsByDefault", Defaults.CollapseStepsByDefault),
            ReadFlag("ui.typewriterStreaming", Defaults.TypewriterStreaming),
            ReadNumber("ui.sidebarWidth", Defaults.SidebarWidth),
            ReadNumber("ui.inspectorWidth", Defaults.InspectorWidth),
            PreferenceDict.TryGetValue("ui.followUpMode", out string? followUp) ? Enum.Parse<eWorkbenchFollowUpMode>(followUp, true) : Defaults.FollowUpMode,
            PreferenceDict.GetValueOrDefault("ui.fontFamily", Defaults.FontFamily),
            PreferenceDict.GetValueOrDefault("ui.monoFontFamily", Defaults.MonoFontFamily),
            ReadNumber("ui.fontSize", Defaults.FontSize))
        {
            Shortcuts = Defaults.Shortcuts
        };

        bool ReadFlag(string Key, bool Default) => PreferenceDict.TryGetValue(Key, out string? value) ? bool.Parse(value) : Default;
        int ReadNumber(string Key, int Default) => PreferenceDict.TryGetValue(Key, out string? value)
            ? int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture) : Default;
    }

    internal WorkbenchPreferences UpdatePreferences(Func<WorkbenchPreferences, WorkbenchPreferences> Update) => InTransaction(() =>
    {
        var Preferences = Update(ReadPreferences());
        Execute("""
            INSERT INTO workbench_preferences(key,value) VALUES
                ('ui.theme',$theme), ('ui.defaultPermissionMode',$permission), ('ui.collapseStepsByDefault',$collapse),
                ('ui.typewriterStreaming',$typewriter), ('ui.sidebarWidth',$sidebar), ('ui.inspectorWidth',$inspector),
                ('ui.followUpMode',$followUp), ('ui.fontFamily',$fontFamily), ('ui.monoFontFamily',$monoFontFamily),
                ('ui.fontSize',$fontSize), ('ui.shortcuts',$shortcuts)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """,
            ("$theme", Preferences.Theme), ("$permission", Preferences.DefaultPermissionMode.ToString().ToLowerInvariant()),
            ("$collapse", Preferences.CollapseStepsByDefault.ToString()), ("$typewriter", Preferences.TypewriterStreaming.ToString()),
            ("$sidebar", Preferences.SidebarWidth.ToString(CultureInfo.InvariantCulture)),
            ("$inspector", Preferences.InspectorWidth.ToString(CultureInfo.InvariantCulture)),
            ("$followUp", Preferences.FollowUpMode.ToString().ToLowerInvariant()),
            ("$fontFamily", Preferences.FontFamily),
            ("$monoFontFamily", Preferences.MonoFontFamily),
            ("$fontSize", Preferences.FontSize.ToString(CultureInfo.InvariantCulture)),
            ("$shortcuts", JsonSerializer.Serialize(Preferences.Shortcuts, WorkbenchWireJson.Options)));
        return Preferences;
    });
}
