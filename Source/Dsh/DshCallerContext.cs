using System.Text.Json;

namespace CodexInstanceManager;

public static class DshCallerContext
{
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(2);

    public static string? ReadCurrentThread(ManagerSettings Settings, Func<string, string?> ReadEnvironment)
    {
        try
        {
            string dshHome = SkillDistribution.ResolveDshHome(null, Settings.Dsh.HomePath);
            string stateDir = ReadEnvironment("MIEDECK_DSH_STATE_DIR") is { Length: > 0 } configured ? configured : DshIntegrationInstaller.StateDirectory(dshHome);
            string key = ReadEnvironment("MIEDECK_DSH_CALLER_KEY") is { Length: > 0 } configuredKey ? configuredKey : DshIntegrationInstaller.CallerKey(dshHome);
            string path = Path.Combine(stateDir, key + ".current.json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (!root.TryGetProperty("thread_id", out var thread) || string.IsNullOrWhiteSpace(thread.GetString())) return null;
            if (!root.TryGetProperty("tool", out var tool) || !(tool.GetString() ?? "").StartsWith("mcp__" + RelayLimits.McpName + "__", StringComparison.Ordinal)) return null;
            if (!root.TryGetProperty("created_at", out var created) || created.ValueKind != JsonValueKind.Number || !created.TryGetInt64(out long milliseconds)) return null;
            var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            return age >= TimeSpan.Zero && age <= MaximumAge ? thread.GetString() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }
}
