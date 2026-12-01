using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexInstanceManager;

public sealed record DshIntegrationStatus(bool SkillReady, bool PatchReady, bool PluginPresent, string SkillPath, string PatchPath, string PluginPath, string Detail);

public static class DshIntegrationInstaller
{
    public const string PluginRelativePath = "dsh-integration/miedeck-dsh-plugin.js";
    private const string BeginMarker = "# >>> miedeck:aimoremorework begin (managed by MieDeck)";
    private const string EndMarker = "# <<< miedeck:aimoremorework end";
    private static readonly Regex ManagedBlock = new("(?ms)^" + Regex.Escape(BeginMarker) + "\\r?\\n.*?^" + Regex.Escape(EndMarker) + "\\r?\\n?", RegexOptions.Compiled);

    public static string StateDirectory(string DshHome) => Path.Combine(DshHome, "miedeck-caller");

    public static string CallerKey(string DshHome) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagerPaths.Normalize(DshHome).ToUpperInvariant())))[..16];

    public static object Install(ManagerSettings Settings, string CliPath, string? SkillSource = null, string? PluginPath = null)
    {
        string DshHome = SkillDistribution.ResolveDshHome(null, Settings.Dsh.HomePath);
        if (!Directory.Exists(DshHome)) throw new DirectoryNotFoundException("未发现 DSH 数据目录 " + DshHome);
        CliPath = ManagerPaths.Normalize(CliPath);
        if (!File.Exists(CliPath)) throw new FileNotFoundException("CLI 不存在", CliPath);
        PluginPath = ManagerPaths.Normalize(PluginPath ?? Path.Combine(AppContext.BaseDirectory, PluginRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(PluginPath)) throw new FileNotFoundException("DSH 调用方上下文插件不存在", PluginPath);
        SkillSource ??= Path.Combine(AppContext.BaseDirectory, SkillNames.Collaboration);
        if (!File.Exists(Path.Combine(SkillSource, "SKILL.md"))) throw new FileNotFoundException("随附 Skill 缺少 SKILL.md", SkillSource);

        string SkillRoot = Path.Combine(DshHome, "skills");
        string SkillPath = Path.Combine(SkillRoot, SkillNames.Collaboration);
        bool skillReady = SkillReady(SkillSource, SkillPath, CliPath);
        string? skillBackup = null;
        if (!skillReady) skillBackup = AgentCliDeployment.InstallSkill(SkillRoot, CliPath, SkillSource);

        string PatchPath = Path.Combine(DshHome, "profiles", "desktop", "cordis.patch.yml");
        string Block = BuildBlock(DshHome, CliPath, PluginPath);
        var patch = InstallPatch(PatchPath, Block);
        return new
        {
            installed = true,
            instance_id = DshRelayRunner.InstanceId,
            dsh_home = DshHome,
            cli_path = CliPath,
            skill_path = SkillPath,
            skill_backup = skillBackup,
            patch_path = PatchPath,
            patch_backup = patch.Backup,
            plugin_path = PluginPath,
            caller_key = CallerKey(DshHome),
            changed = !skillReady || patch.Changed,
            reload = "DSH 桌面会监视 profile patch 并重载插件；如工具未出现请重启 DeepSeek Harness"
        };
    }

    public static DshIntegrationStatus Inspect(ManagerSettings Settings, string CliPath, string? PluginPath = null, string? SkillSource = null)
    {
        string DshHome = SkillDistribution.ResolveDshHome(null, Settings.Dsh.HomePath);
        string SkillPath = Path.Combine(DshHome, "skills", SkillNames.Collaboration);
        string PatchPath = Path.Combine(DshHome, "profiles", "desktop", "cordis.patch.yml");
        PluginPath = ManagerPaths.Normalize(PluginPath ?? Path.Combine(AppContext.BaseDirectory, PluginRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!Directory.Exists(DshHome)) return new(false, false, false, SkillPath, PatchPath, PluginPath, "未发现 DSH 数据目录");
        bool skill = File.Exists(Path.Combine(SkillPath, "SKILL.md")) && SkillReady(SkillSource ?? Path.Combine(AppContext.BaseDirectory, SkillNames.Collaboration), SkillPath, CliPath);
        bool plugin = File.Exists(PluginPath);
        bool patch = false;
        string detail = "";
        try
        {
            patch = File.Exists(PatchPath) && ManagedBlock.Match(File.ReadAllText(PatchPath)).Success &&
                File.ReadAllText(PatchPath).Contains("command: '" + YamlQuote(ManagerPaths.Normalize(CliPath)) + "'", StringComparison.Ordinal) &&
                File.ReadAllText(PatchPath).Contains("name: '" + YamlQuote(new Uri(PluginPath).AbsoluteUri) + "'", StringComparison.Ordinal);
            if (!patch) detail = "MCP 或调用方上下文插件未指向当前解压位置";
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { detail = Error.Message; }
        return new(skill, patch, plugin, SkillPath, PatchPath, PluginPath, detail);
    }

    private static bool SkillReady(string Source, string Destination, string CliPath)
    {
        try
        {
            if (!File.Exists(Path.Combine(Source, "SKILL.md")) || !File.Exists(Path.Combine(Destination, "SKILL.md"))) return false;
            string ConfigPath = Path.Combine(Destination, "config.json");
            if (!File.Exists(ConfigPath)) return false;
            using var Config = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (!Config.RootElement.TryGetProperty("cli_path", out var Value) || !ManagerPaths.Same(Value.GetString() ?? "", CliPath)) return false;
            foreach (string sourceFile in Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(Source, sourceFile);
                if (string.Equals(relative, "config.json", StringComparison.OrdinalIgnoreCase)) continue;
                string destinationFile = Path.Combine(Destination, relative);
                if (!File.Exists(destinationFile) || SettingsStore.FileHash(sourceFile) != SettingsStore.FileHash(destinationFile)) return false;
            }
            return true;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private static (bool Changed, string? Backup) InstallPatch(string PatchPath, string Block)
    {
        GlobalRules.EnsureWritablePath(PatchPath);
        Directory.CreateDirectory(Path.GetDirectoryName(PatchPath)!);
        string original = File.Exists(PatchPath) ? File.ReadAllText(PatchPath) : "# Your patch layer for this dsh profile, applied after every bundle layer:\n";
        if (ManagedBlock.Match(original).Success && ManagedBlock.Match(original).Value.Trim() == Block.Trim()) return (false, null);
        string newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        Block = Block.Replace("\n", newline);
        string updated;
        if (ManagedBlock.Match(original).Success) updated = ManagedBlock.Replace(original, Block, 1);
        else
        {
            updated = original.TrimEnd() + newline + newline + Block;
            if (!updated.EndsWith(newline, StringComparison.Ordinal)) updated += newline;
        }
        if (updated == original) return (false, null);
        string backup = Path.Combine(ManagerPaths.BackupRoot, "dsh-integration", "cordis.patch-" + Guid.NewGuid().ToString("N") + ".yml");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllText(backup, original, new UTF8Encoding(false));
        if (File.Exists(PatchPath) && File.ReadAllText(PatchPath) != original) throw new IOException("DSH profile patch 已变化 请重新安装");
        SettingsStore.AtomicWrite(PatchPath, new UTF8Encoding(false).GetBytes(updated));
        return (true, backup);
    }

    private static string BuildBlock(string DshHome, string CliPath, string PluginPath)
    {
        string stateDir = StateDirectory(DshHome);
        string key = CallerKey(DshHome);
        string pluginUrl = new Uri(PluginPath).AbsoluteUri;
        return BeginMarker + "\n" +
            "- insert:\n" +
            "    - id: miedeck-caller-context\n" +
            "      name: '" + YamlQuote(pluginUrl) + "'\n" +
            "      config:\n" +
            "        stateDir: '" + YamlQuote(stateDir) + "'\n" +
            "        callerKey: '" + YamlQuote(key) + "'\n" +
            "    - id: mcp-miedeck\n" +
            "      name: '@deepseek-ai/dsh-mcp-client'\n" +
            "      config:\n" +
            "        serverName: AIMoreMoreWork\n" +
            "        transport: stdio\n" +
            "        command: '" + YamlQuote(CliPath) + "'\n" +
            "        args:\n" +
            "          - mcp\n" +
            "          - --instance\n" +
            "          - dsh\n" +
            "        env:\n" +
            "          MIEDECK_DSH_CALLER_KEY: '" + YamlQuote(key) + "'\n" +
            "          MIEDECK_DSH_STATE_DIR: '" + YamlQuote(stateDir) + "'\n" +
            "        startupTimeoutMs: 10000\n" +
            "        failOnStartupError: false\n" +
            EndMarker + "\n";
    }

    private static string YamlQuote(string Value) => Value.Replace("'", "''");
}
