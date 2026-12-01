using System.Diagnostics;
using System.Drawing.Text;
using System.Net;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace CodexInstanceManager.Workbench;

public sealed record WorkbenchEcosystemHost(string UserRoot, string? BackupRoot = null,
    Func<List<RunningInstance>>? ListRunning = null, Action<string>? OpenDirectory = null,
    Func<List<string>>? ListFonts = null, Action<string>? OpenRulePath = null);

public sealed partial class WorkbenchGatewayServer
{
    private const long MaxMcpConfigBytes = 8 * 1024 * 1024;
    private static readonly SemaphoreSlim EcosystemSyncGate = new(1, 1);

    public WorkbenchEcosystemHost? EcosystemHost { private get; init; }

    private sealed record EcosystemProfile(string Id, string Name, eWorkbenchProviderKind Provider, string? HomePath,
        string AvatarUrl, string[] ConfigPathList);

    #region Routes

    private async Task ServeEcosystemAsync(HttpListenerContext Context, string[] PartList, CancellationToken Cancellation)
    {
        string method = Context.Request.HttpMethod;
        switch (PartList)
        {
            case ["settings", "opencode"] when method == "GET":
            case ["settings", "opencode", "connection"] when method == "GET":
                var ConnectionStatus = await RequireOpenCodeProvider().ReadConnectionStatusAsync(Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, ConnectionStatus, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "opencode", "connect"] when method == "POST":
            case ["settings", "opencode", "connection"] when method == "POST":
                var ConnectBody = await ReadBodyAsync(Context.Request, Cancellation, Optional: true).ConfigureAwait(false);
                string? pairingLink = ConnectBody.ValueKind == JsonValueKind.Object ? OptionalText(ConnectBody, "pairingLink") : null;
                string? server = ConnectBody.ValueKind == JsonValueKind.Object ? OptionalText(ConnectBody, "server") : null;
                var ConnectedStatus = await RequireOpenCodeProvider().ConnectAsync(server, pairingLink, Cancellation).ConfigureAwait(false);
                await RefreshTargetsAfterLaunchAsync(Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, ConnectedStatus, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "devin"] when method == "GET":
                var DevinStatus = await RequireDevinProvider().ReadConnectionStatusAsync(Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, DevinStatus, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "devin", "login"] when method == "POST":
                var DevinProvider = RequireDevinProvider();
                var LoginStatus = await DevinProvider.LoginAsync(Cancellation).ConfigureAwait(false);
                _ = RefreshTargetsWhenDevinLoginSettlesAsync(DevinProvider);
                await WriteJsonAsync(Context.Response, 202, LoginStatus, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "devin", "login", "cancel"] when method == "POST":
                var CancelledDevinStatus = await RequireDevinProvider().CancelLoginAsync(Cancellation).ConfigureAwait(false);
                await RefreshTargetsAfterLaunchAsync(Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, CancelledDevinStatus, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "devin", "refresh"] when method == "POST":
                var RefreshedDevinStatus = await RequireDevinProvider().ReadConnectionStatusAsync(Cancellation, Refresh: true).ConfigureAwait(false);
                await RefreshTargetsAfterLaunchAsync(Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, RefreshedDevinStatus, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "ecosystem"] when method == "GET":
                var TargetList = await GetTargetsAsync(false, Cancellation).ConfigureAwait(false);
                var Settings = LoadSettings();
                var Ecosystem = await Task.Run(() => ReadEcosystem(Settings, TargetList, Cancellation), Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, Ecosystem, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "ecosystem", var Section] when method == "GET" && Section is "agents" or "mcp" or "rules" or "skills":
                var Inventory = await ReadEcosystemSectionAsync(Section, Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, Inventory, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "fonts"] when method == "GET":
                var FontList = await Task.Run(ReadSystemFontList, Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, new WorkbenchSystemFontsResponse(FontList), Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "rules", "source"] when method == "PUT":
                var RuleSource = await ReadBodyAsync(Context.Request, Cancellation, MaxBytes: MaxRuleRequestBytes,
                    SizeError: BadRequest("全局规则正文不能超过 1 MiB")).ConfigureAwait(false);
                var Rules = await SaveEcosystemRuleSourceAsync(RuleSource, Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, Rules, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "rules", "sync"] when method == "POST":
                var RuleSync = await ReadBodyAsync(Context.Request, Cancellation, Optional: true).ConfigureAwait(false);
                var RuleResult = await SyncEcosystemRulesAsync(RuleSync, Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, RuleResult, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "rules", "open"] when method == "POST":
                var RuleOpen = await ReadBodyAsync(Context.Request, Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, OpenEcosystemRule(RuleOpen), Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "skills", "sync"] when method == "POST":
                var Body = await ReadBodyAsync(Context.Request, Cancellation, Optional: true).ConfigureAwait(false);
                string source = OptionalText(Body, "source") ?? "primary";
                string scope = OptionalText(Body, "scope") ?? "all";
                bool includeRules = Flag(Body, "includeRules", false);
                if (source is not ("primary" or "library")) throw BadRequest("source 必须为 primary 或 library");
                if (scope is not ("codex" or "all")) throw BadRequest("scope 必须为 codex 或 all");
                var Result = await SyncEcosystemAsync(source, scope, includeRules, Cancellation).ConfigureAwait(false);
                await WriteJsonAsync(Context.Response, 200, Result, Cancellation).ConfigureAwait(false);
                return;
            case ["settings", "agents", var AgentId, "open-data"] when method == "POST":
                await WriteJsonAsync(Context.Response, 200, OpenAgentDataDirectory(AgentId), Cancellation).ConfigureAwait(false);
                return;
            default:
                throw NotFound("未知设置接口");
        }
    }

    private async Task RefreshTargetsWhenDevinLoginSettlesAsync(DevinWorkbenchProvider Provider)
    {
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(1500).ConfigureAwait(false);
                var status = await Provider.ReadConnectionStatusAsync(CancellationToken.None).ConfigureAwait(false);
                if (status.State == "loginPending") continue;
                if (status.State is "ready" or "envCredential" or "needsLogin")
                    await RefreshTargetsAfterLaunchAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or OperationCanceledException) { }
    }

    private async Task<WorkbenchSkillSyncResult> SyncEcosystemAsync(string Source, string Scope, bool IncludeRules, CancellationToken Cancellation)
    {
        await EcosystemSyncGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            var Settings = LoadSettings();
            var Result = await Task.Run(() => LibrarySyncAll.Sync(Settings, Source, Scope, EcosystemHost?.UserRoot,
                EcosystemHost?.BackupRoot, EcosystemHost?.ListRunning, IncludeRules,
                Scope == "all" ? ResolveEcosystemDshHome(Settings) : null), Cancellation).ConfigureAwait(false);
            return new(Result.SkillSource, Result.RuleSource, Result.Scope, Result.Succeeded, IncludeRules,
                Result.TargetList.Select(Target => new WorkbenchSkillSyncTargetResult(Target.Target, Target.Kind, Target.PathValue,
                    Target.Status, Target.BackupPath, Target.Detail)).ToList());
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            throw new ApiError(409, "skill_sync_preflight_failed", "技能库同步预检失败 " + Error.Message);
        }
        finally { EcosystemSyncGate.Release(); }
    }

    private WorkbenchEcosystemOpenDataResult OpenAgentDataDirectory(string AgentId)
    {
        var Settings = LoadSettings();
        var Profile = ReadEcosystemProfiles(Settings, ResolveEcosystemDshHome(Settings)).FirstOrDefault(Item => Item.Id == AgentId)
            ?? throw NotFound("未登记的 Agent");
        string? path = Profile.HomePath;
        if (path is null || !CanOpenAgentDataDirectory(path)) throw NotFound("Agent 本机数据目录不存在");
        if (EcosystemHost?.OpenDirectory is { } OpenDirectory) OpenDirectory(path);
        else
        {
            using var Folder = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
        }
        return new(AgentId, path);
    }

    #endregion

    #region Agent and library inventory

    private async Task<object> ReadEcosystemSectionAsync(string Section, CancellationToken Cancellation)
    {
        var Settings = LoadSettings();
        var TargetList = Section == "agents" ? await GetTargetsAsync(false, Cancellation).ConfigureAwait(false) : null;
        return await Task.Run<object>(() =>
        {
            string dshHome = ResolveEcosystemDshHome(Settings);
            if (Section == "agents") return ReadEcosystemAgentConfigs(Settings, dshHome, TargetList, Cancellation).Agents;
            if (Section == "mcp") return ReadEcosystemAgentConfigs(Settings, dshHome, null, Cancellation).Mcp;
            var RuleList = GlobalRules.Scan(Settings, EcosystemHost?.UserRoot, dshHome);
            string ruleSource = Settings.Library.RuleSource;
            if (Section == "rules") return ReadEcosystemRules(ruleSource, RuleList);
            var Source = ReadEcosystemRules(ruleSource, [], MetadataOnly: true);
            return ReadEcosystemSkills(Settings, dshHome, RuleList, Source);
        }, Cancellation).ConfigureAwait(false);
    }

    private WorkbenchEcosystemResponse ReadEcosystem(ManagerSettings Settings, IReadOnlyList<WorkbenchAgentTarget> TargetList,
        CancellationToken Cancellation)
    {
        string dshHome = ResolveEcosystemDshHome(Settings);
        var (Agents, Mcp) = ReadEcosystemAgentConfigs(Settings, dshHome, TargetList, Cancellation);
        var RuleList = GlobalRules.Scan(Settings, EcosystemHost?.UserRoot, dshHome);
        var Rules = ReadEcosystemRules(Settings.Library.RuleSource, RuleList);
        return new(Agents, ReadEcosystemSkills(Settings, dshHome, RuleList, Rules), Mcp, Rules);
    }

    private (List<WorkbenchEcosystemAgent> Agents, List<WorkbenchEcosystemMcpServer> Mcp) ReadEcosystemAgentConfigs(
        ManagerSettings Settings, string DshHome, IReadOnlyList<WorkbenchAgentTarget>? TargetList, CancellationToken Cancellation)
    {
        var AgentList = new List<WorkbenchEcosystemAgent>();
        var McpList = new List<WorkbenchEcosystemMcpServer>();
        foreach (var Profile in ReadEcosystemProfiles(Settings, DshHome))
        {
            Cancellation.ThrowIfCancellationRequested();
            var ConfigList = new List<WorkbenchEcosystemConfigFile>();
            var NameHashList = new HashSet<string>(StringComparer.Ordinal);
            foreach (string ConfigPath in Profile.ConfigPathList)
            {
                var (Status, ServerList) = ReadMcpConfig(Profile.Id, ConfigPath);
                ConfigList.Add(new(ConfigPath, Status));
                McpList.AddRange(ServerList.Where(Item => NameHashList.Add(Item.Name)));
            }
            if (TargetList is null) continue;
            string configStatus = ConfigList.Any(Item => Item.Status == "invalid") ? "invalid"
                : ConfigList.Any(Item => Item.Status == "available") ? "available" : "missing";
            var Target = TargetList.FirstOrDefault(Item => Item.Provider == Profile.Provider && Item.InstanceId == Profile.Id);
            AgentList.Add(new(Profile.Id, Target?.DisplayName ?? Profile.Name, Profile.Provider, Target?.AvatarUrl ?? Profile.AvatarUrl,
                Target?.Availability ?? eWorkbenchAvailability.Unavailable, Profile.HomePath, Target?.DefaultModel ?? "", Target?.Quota,
                Target?.StatusDetail ?? "当前没有可用的目标探测结果", Profile.HomePath is { } HomePath && CanOpenAgentDataDirectory(HomePath),
                configStatus, ConfigList));
        }
        return (AgentList, McpList);
    }

    private List<EcosystemProfile> ReadEcosystemProfiles(ManagerSettings Settings, string DshHome)
    {
        string? userRoot = EcosystemHost?.UserRoot;
        string home = userRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var ProfileList = new List<EcosystemProfile>();
        foreach (var Instance in Settings.InstanceList)
            Add(Instance, eWorkbenchProviderKind.Codex, "codex", Instance.HomePath, "config.toml");

        var Claude = RelaySessionIdentity.ResolveProfile(Settings, ClaudeRelayRunner.InstanceId);
        Add(Claude, eWorkbenchProviderKind.Claude, "claude", userRoot is null ? Claude.HomePath : Path.Combine(home, ".claude"),
            Path.Combine(home, ".claude.json"), "settings.json", "settings.local.json");
        var Cursor = RelaySessionIdentity.ResolveProfile(Settings, CursorRelayRunner.InstanceId);
        Add(Cursor, eWorkbenchProviderKind.Cursor, "grok", userRoot is null ? Cursor.HomePath : Path.Combine(home, ".cursor"), "mcp.json");
        var Antigravity = RelaySessionIdentity.ResolveProfile(Settings, AntigravityRelayRunner.InstanceId);
        Add(Antigravity, eWorkbenchProviderKind.Antigravity, "gemini",
            userRoot is null ? Antigravity.HomePath : Path.Combine(home, ".gemini", "antigravity"),
            "mcp_config.json", Path.Combine(home, ".gemini", "config", "mcp_config.json"), Path.Combine(home, ".gemini", "settings.json"));
        var Dsh = RelaySessionIdentity.ResolveProfile(Settings, DshRelayRunner.InstanceId);
        Add(Dsh, eWorkbenchProviderKind.Dsh, "deepseek", DshHome, "mcp.json", "mcp_config.json", "settings.json");
        ProfileList.Add(new(OpenCodeWorkbenchProvider.Instance, "OpenCode Desktop", eWorkbenchProviderKind.Opencode, null, "", []));
        ProfileList.Add(new(DevinWorkbenchProvider.Instance, "Devin Desktop", eWorkbenchProviderKind.Devin, null, "", []));
        return ProfileList;

        void Add(InstanceProfile Profile, eWorkbenchProviderKind Provider, string Avatar, string HomePath, params string[] RelativePathList)
        {
            string? localHome = LocalConfigPath(HomePath);
            string[] ConfigPathList = localHome is null ? [] : RelativePathList.Select(PathValue => Path.Combine(localHome, PathValue))
                .Where(PathValue => LocalConfigPath(PathValue) is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            ProfileList.Add(new(Profile.Id, Profile.Name, Provider, localHome, "/avatars/" + Avatar + ".png", ConfigPathList));
        }
    }

    private string ResolveEcosystemDshHome(ManagerSettings Settings)
    {
        string? userRoot = EcosystemHost?.UserRoot;
        if (userRoot is null && string.IsNullOrWhiteSpace(Settings.Dsh.HomePath) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DSH_HOME")))
        {
            try { return DshDiscovery.Resolve(Settings.Dsh).HomePath; }
            catch (Exception Error) when (Error is InvalidOperationException or IOException or System.Management.ManagementException or System.ComponentModel.Win32Exception) { }
        }
        return SkillDistribution.ResolveDshHome(userRoot, Settings.Dsh.HomePath);
    }

    private WorkbenchEcosystemSkills ReadEcosystemSkills(ManagerSettings Settings, string DshHome,
        List<RuleTarget> RuleList, WorkbenchEcosystemRules Rules)
    {
        string? userRoot = EcosystemHost?.UserRoot;
        var Issues = new List<string>();
        string? primaryHome = LocalConfigPath(Settings.InstanceList.FirstOrDefault(Item => Item.IsPrimary)?.HomePath);
        string? primarySkillSource = primaryHome is null ? null : Path.Combine(primaryHome, "skills");
        string skillSource = ManagerPaths.Normalize(Settings.Library.SkillSource);
        var ItemList = ReadSkillPackages(skillSource, Settings.Library.ExcludedNameList, Issues);
        var PrimaryItemList = primarySkillSource is null ? [] : ManagerPaths.Same(primarySkillSource, skillSource)
            ? ItemList : ReadSkillPackages(primarySkillSource, Settings.Library.ExcludedNameList, Issues);
        if (!Rules.Exists) Issues.AddRange(Rules.Issues.Take(1));

        var TargetList = new List<WorkbenchEcosystemSyncTarget>();
        foreach (var Profile in Settings.InstanceList)
        {
            string? home = LocalConfigPath(Profile.HomePath);
            if (home is not null) TargetList.Add(new("Codex · " + Profile.Name, "skill", Path.Combine(home, "skills"), Directory.Exists(home)));
        }
        var ExternalSkillList = SkillDistribution.Scan(userRoot, DshHome);
        bool usesShared = ExternalSkillList.Any(Item => Item.Available && Item.Agent is "cursor" or "dsh");
        TargetList.AddRange(ExternalSkillList.Select(Item => new WorkbenchEcosystemSyncTarget(Item.Agent, "skill", Item.PathValue,
            Item.Agent == "shared" ? usesShared && Directory.Exists(Path.GetDirectoryName(Item.PathValue)) : Item.Available)));
        TargetList.AddRange(RuleList.Where(Item => Item.Agent.StartsWith("Codex · ", StringComparison.Ordinal) ||
            Item.Agent is "Cursor" or "DeepSeek Harness" or "Claude Code" or "Antigravity / Gemini" or "Antigravity · 附加全局" ||
            usesShared && Item.Agent == "共享 Agents").Select(Item => new WorkbenchEcosystemSyncTarget(Item.Agent, "rule", Item.PathValue, Item.Available)));
        return new(skillSource, Rules.RuleSource, primarySkillSource, ItemList, PrimaryItemList, TargetList, Issues);
    }

    private static List<WorkbenchEcosystemSkill> ReadSkillPackages(string Root, List<string> ExcludedNameList, List<string> Issues)
    {
        try
        {
            return SkillMirror.Scan(Root).Select(Item => new WorkbenchEcosystemSkill(Item.Name, Item.Description, Item.DirectoryPath,
                ExcludedNameList.Contains(Item.Name, StringComparer.OrdinalIgnoreCase))).ToList();
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Issues.Add(Error.Message);
            return [];
        }
    }

    private static string? LocalConfigPath(string? PathValue)
    {
        if (string.IsNullOrWhiteSpace(PathValue)) return null;
        string expanded = Environment.ExpandEnvironmentVariables(PathValue);
        if (!Path.IsPathFullyQualified(expanded) || expanded.StartsWith(@"\\", StringComparison.Ordinal) ||
            expanded.StartsWith("//", StringComparison.Ordinal)) return null;
        string path = ManagerPaths.Normalize(expanded);
        return OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network ? null : path;
    }

    private static bool CanOpenAgentDataDirectory(string PathValue)
    {
        try
        {
            var FolderList = new Stack<DirectoryInfo>();
            for (DirectoryInfo? Folder = new(PathValue); Folder is not null; Folder = Folder.Parent) FolderList.Push(Folder);
            foreach (var Folder in FolderList)
            {
                if (!Folder.Exists) return false;
                if ((Folder.Attributes & FileAttributes.ReparsePoint) != 0 &&
                    (Folder.ResolveLinkTarget(true) is not DirectoryInfo Target || LocalConfigPath(Target.FullName) is null)) return false;
            }
            return true;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { return false; }
    }

    #endregion

    #region MCP metadata

    private static (string Status, List<WorkbenchEcosystemMcpServer> Servers) ReadMcpConfig(string Agent, string PathValue)
    {
        try
        {
            var FileInfo = new FileInfo(PathValue);
            if (!FileInfo.Exists) return ("missing", []);
            if (FileInfo.Length > MaxMcpConfigBytes) return ("invalid", []);
            if (FileInfo.Extension.Equals(".toml", StringComparison.OrdinalIgnoreCase))
            {
                var Config = Toml.ToModel(File.ReadAllText(PathValue));
                return ("available", ReadTomlServers(Agent, Config));
            }
            using var Document = JsonDocument.Parse(File.ReadAllBytes(PathValue), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return Document.RootElement.ValueKind == JsonValueKind.Object
                ? ("available", ReadJsonServers(Agent, Document.RootElement)) : ("invalid", []);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException or TomlException or ArgumentException)
        {
            return ("invalid", []);
        }
    }

    private static List<WorkbenchEcosystemMcpServer> ReadTomlServers(string Agent, TomlTable Config)
    {
        var ServerList = new List<WorkbenchEcosystemMcpServer>();
        if (!Config.TryGetValue("mcp_servers", out var Table) || Table is not TomlTable ServerTable) return ServerList;
        foreach (var Entry in ServerTable)
        {
            if (Entry.Value is not TomlTable Server) continue;
            string? command = Server.TryGetValue("command", out var Command) ? Command as string : null;
            string? url = Server.TryGetValue("url", out var Url) ? Url as string : null;
            int argumentCount = Server.TryGetValue("args", out var Args) && Args is TomlArray ArgList ? ArgList.Count : 0;
            bool enabled = !Server.TryGetValue("enabled", out var Enabled) || Enabled is not false;
            var Env = Server.TryGetValue("env", out var EnvironmentMap) && EnvironmentMap is TomlTable EnvTable ? MaskMcpEnv(EnvTable.Keys) : null;
            ServerList.Add(new(Agent, Entry.Key, ReadSafeMcpCommand(command), ReadSafeMcpUrl(url), enabled, SummarizeMcpArgs(argumentCount), Env));
        }
        return ServerList;
    }

    private static List<WorkbenchEcosystemMcpServer> ReadJsonServers(string Agent, JsonElement Config)
    {
        var ServerList = new List<WorkbenchEcosystemMcpServer>();
        var Table = Field(Config, "mcpServers");
        if (Table.ValueKind == JsonValueKind.Undefined) Table = Field(Config, "mcp_servers");
        if (Table.ValueKind != JsonValueKind.Object) return ServerList;
        foreach (var Entry in Table.EnumerateObject())
        {
            if (Entry.Value.ValueKind != JsonValueKind.Object) continue;
            var Args = Field(Entry.Value, "args");
            var EnvMap = Field(Entry.Value, "env");
            bool enabled = Field(Entry.Value, "enabled").ValueKind != JsonValueKind.False && Field(Entry.Value, "disabled").ValueKind != JsonValueKind.True;
            var Env = EnvMap.ValueKind == JsonValueKind.Object ? MaskMcpEnv(EnvMap.EnumerateObject().Select(Item => Item.Name)) : null;
            ServerList.Add(new(Agent, Entry.Name, ReadSafeMcpCommand(ReadMcpString(Entry.Value, "command")),
                ReadSafeMcpUrl(ReadMcpString(Entry.Value, "url") ?? ReadMcpString(Entry.Value, "serverUrl")), enabled,
                SummarizeMcpArgs(Args.ValueKind == JsonValueKind.Array ? Args.GetArrayLength() : 0), Env));
        }
        return ServerList;
    }

    private static string? ReadMcpString(JsonElement Server, string Key) =>
        Field(Server, Key) is { ValueKind: JsonValueKind.String } Value ? Value.GetString() : null;

    private static string? ReadSafeMcpCommand(string? Value)
    {
        if (string.IsNullOrWhiteSpace(Value)) return null;
        string command = Value.Trim();
        if (command.StartsWith('"') && command.EndsWith('"') && command.Length > 1) command = command[1..^1];
        if (command.Any(char.IsControl) || command.IndexOfAny(['"', '=', '|', ';', '&']) >= 0 ||
            command.Any(char.IsWhiteSpace) && (!Path.IsPathFullyQualified(command) || command.Contains(" -", StringComparison.Ordinal))) return "***";
        string name = Path.GetFileName(command.Replace('\\', '/'));
        if (name.Length is 0 or > 120 || name.Any(Character => !char.IsLetterOrDigit(Character) && Character is not ('.' or '_' or '-')))
            return "***";
        if (name.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("github_pat_", StringComparison.OrdinalIgnoreCase)) return "***";
        return name;
    }

    private static string? ReadSafeMcpUrl(string? Value)
    {
        if (string.IsNullOrWhiteSpace(Value)) return null;
        if (!Uri.TryCreate(Value, UriKind.Absolute, out var Url) || Url.Scheme is not ("https" or "http") || Url.Host.Length == 0)
            return "***";
        return Url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }

    private static string SummarizeMcpArgs(int Count) => Count == 0 ? "" : "共 " + Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 个参数";

    private static Dictionary<string, string> MaskMcpEnv(IEnumerable<string> NameList) => NameList
        .Where(Name => Name.Length is > 0 and <= 120 && (char.IsAsciiLetter(Name[0]) || Name[0] == '_') &&
            Name.All(Character => char.IsAsciiLetterOrDigit(Character) || Character == '_'))
        .Distinct(StringComparer.Ordinal).ToDictionary(Name => Name, _ => "***", StringComparer.Ordinal);

    private List<string> ReadSystemFontList()
    {
        IEnumerable<string> RawList;
        if (EcosystemHost?.ListFonts is { } CustomListFonts)
        {
            RawList = CustomListFonts();
        }
        else
        {
            using var Collection = new InstalledFontCollection();
            RawList = Collection.Families.Select(Family => Family.Name).ToList();
        }
        return RawList
            .Select(Name => Name?.Trim(' ') ?? "")
            .Where(IsValidFontFamilyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Name => Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    #endregion
}
