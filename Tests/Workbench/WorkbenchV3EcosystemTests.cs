using System.Net;
using System.Net.Http;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestV3EcosystemAsync(string Root, Action<bool, string> Check)
    {
        string fixture = Directory.CreateDirectory(Path.Combine(Root, "v3-ecosystem")).FullName;
        string userRoot = Directory.CreateDirectory(Path.Combine(fixture, "user")).FullName;
        string primary = Directory.CreateDirectory(Path.Combine(userRoot, "codex-primary")).FullName;
        string secondary = Directory.CreateDirectory(Path.Combine(userRoot, "codex-secondary")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(fixture, "library-skills")).FullName;
        string backup = Path.Combine(fixture, "backups");
        string rule = Path.Combine(fixture, "library-rules.md");
        File.WriteAllText(rule, "# fixture rules");
        WriteSkill(source, "portable-fixture", "Test Skill");
        WriteSkill(source, "excluded-fixture", "Excluded Skill");
        WriteSkill(Path.Combine(primary, "skills"), "primary-fixture", "Primary Skill");
        WriteSkill(Path.Combine(secondary, "skills"), "portable-fixture", "Old Skill");
        File.WriteAllText(Path.Combine(secondary, "AGENTS.md"), "# old fixture rules");
        File.WriteAllText(Path.Combine(primary, "config.toml"), """
            [mcp_servers.local-fixture]
            enabled = false
            command = "node"
            args = ["--token", "private-arg-value"]
            [mcp_servers.local-fixture.env]
            API_KEY = "private-codex-env"
            [mcp_servers.remote-fixture]
            url = "https://private-profile:private-password@example.com:8443/private-path?token=private-query#private-fragment"
            """);
        File.WriteAllText(Path.Combine(userRoot, ".claude.json"), """
            {"mcpServers":{"claude-fixture":{"command":"npx","args":["private-claude-argument"],"env":{"SECRET":"private-claude-env"}}}}
            """);
        string cursor = Directory.CreateDirectory(Path.Combine(userRoot, ".cursor")).FullName;
        File.WriteAllText(Path.Combine(cursor, "mcp.json"), """
            {"mcpServers":{"cursor-fixture":{"url":"https://example.net/private-cursor-path","enabled":true,"headers":{"Authorization":"private-cursor-header"}}}}
            """);
        string antigravity = Directory.CreateDirectory(Path.Combine(userRoot, ".gemini", "antigravity")).FullName;
        File.WriteAllText(Path.Combine(antigravity, "mcp_config.json"), """
            {"mcpServers":{"antigravity-fixture":{"command":"uvx","disabled":true,"env":{"TOKEN":"private-antigravity-env"}}}}
            """);
        string defaultDsh = Directory.CreateDirectory(Path.Combine(userRoot, ".dsh")).FullName;
        string dsh = Directory.CreateDirectory(Path.Combine(userRoot, "registered-dsh")).FullName;
        WriteSkill(Path.Combine(defaultDsh, "skills"), "portable-fixture", "Default DSH Skill");
        File.WriteAllText(Path.Combine(defaultDsh, "AGENTS.md"), "# default DSH rules");
        File.WriteAllText(Path.Combine(dsh, "AGENTS.md"), "# registered DSH rules");
        File.WriteAllText(Path.Combine(dsh, "mcp.json"), """{"mcpServers":{"bad":private-malformed-data}}""");
        Directory.CreateDirectory(Path.Combine(userRoot, ".agents"));

        var Settings = new ManagerSettings
        {
            Library = new() { SkillSource = source, RuleSource = rule, ExcludedNameList = ["excluded-fixture"] },
            Dsh = new() { HomePath = dsh },
            InstanceList =
            [
                new() { Id = "primary", Name = "主夹具", HomePath = primary, IsPrimary = true },
                new() { Id = "secondary", Name = "副夹具", HomePath = secondary },
                new() { Id = "missing", Name = "缺失目录夹具", HomePath = Path.Combine(userRoot, "missing") }
            ]
        };
        string? openedPath = null;
        using var Store = new WorkbenchSessionStore(Path.Combine(fixture, "workbench.sqlite"));
        using var Provider = new ReviewProvider(fixture);
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => Settings)
        {
            EcosystemHost = new(userRoot, backup, () => [], PathValue => openedPath = PathValue)
        };
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        using var PublicHttp = new HttpClient { BaseAddress = Gateway.BaseUri };
        using var Unauthorized = await PublicHttp.GetAsync("api/v1/settings/ecosystem");
        Check(Unauthorized.StatusCode == HttpStatusCode.Unauthorized, "V3 ecosystem requires authentication");
        using var UnauthorizedOpen = await PublicHttp.PostAsync("api/v1/settings/agents/primary/open-data", null);
        Check(UnauthorizedOpen.StatusCode == HttpStatusCode.Unauthorized && openedPath is null, "V3 ecosystem denies unauthenticated directory opening");

        var RuleSection = await GetJsonAsync(Http, "api/v1/settings/ecosystem/rules");
        var SkillSection = await GetJsonAsync(Http, "api/v1/settings/ecosystem/skills");
        var McpSection = await GetJsonAsync(Http, "api/v1/settings/ecosystem/mcp");
        Check(Provider.ProbeCount == 0 && RuleSection.GetProperty("ruleSource").GetString() == rule &&
            SkillSection.GetProperty("skillSource").GetString() == source && McpSection.GetArrayLength() == 5,
            "Rule, Skill and MCP sections read their own inventory without probing agents");

        var Document = await GetJsonAsync(Http, "api/v1/settings/ecosystem");
        var AgentList = Document.GetProperty("agents").EnumerateArray().ToList();
        Check(AgentList.Count == 9 && AgentList.Select(Item => Item.GetProperty("provider").GetString()).Distinct().Count() == 7,
            "V3 ecosystem lists seven providers with every configured Codex instance");
        var Primary = AgentList.Single(Item => Item.GetProperty("id").GetString() == "primary");
        var AgentSection = await GetJsonAsync(Http, "api/v1/settings/ecosystem/agents");
        Check(AgentSection.GetArrayLength() == AgentList.Count, "Agent settings section returns the same agent inventory as the aggregate route");
        var Dsh = AgentList.Single(Item => Item.GetProperty("provider").GetString() == "dsh");
        Check(Primary.GetProperty("homePath").GetString() == primary && Primary.GetProperty("defaultModel").GetString() == "gpt-6.2-sol" &&
            Primary.GetProperty("canOpenDataDirectory").GetBoolean() && Primary.GetProperty("configStatus").GetString() == "available" &&
            Dsh.GetProperty("configStatus").GetString() == "invalid", "V3 ecosystem projects live target and per-agent config checks");
        var Skills = Document.GetProperty("skills");
        Check(Skills.GetProperty("skillSource").GetString() == source && Skills.GetProperty("ruleSource").GetString() == rule &&
            Skills.GetProperty("items").EnumerateArray().Any(Item => Item.GetProperty("name").GetString() == "excluded-fixture" &&
                Item.GetProperty("excluded").GetBoolean()) &&
            Skills.GetProperty("primaryItems")[0].GetProperty("name").GetString() == "primary-fixture" &&
            Skills.GetProperty("targets").EnumerateArray().Any(Item => Item.GetProperty("target").GetString() == "shared" &&
                Item.GetProperty("available").GetBoolean()), "V3 ecosystem lists authoritative sources, exclusions and shared targets");
        var TargetList = Skills.GetProperty("targets").EnumerateArray().ToList();
        Check(Dsh.GetProperty("homePath").GetString() == dsh &&
            TargetList.Single(Item => Item.GetProperty("target").GetString() == "dsh").GetProperty("path").GetString() == Path.Combine(dsh, "skills") &&
            TargetList.Single(Item => Item.GetProperty("target").GetString() == "DeepSeek Harness").GetProperty("path").GetString() == Path.Combine(dsh, "AGENTS.md"),
            "V3 ecosystem discovers DSH and both library targets under its registered home");
        var McpList = Document.GetProperty("mcp").EnumerateArray().ToList();
        var Local = McpList.Single(Item => Item.GetProperty("name").GetString() == "local-fixture");
        var Remote = McpList.Single(Item => Item.GetProperty("name").GetString() == "remote-fixture");
        Check(McpList.Count == 5 && !Local.GetProperty("enabled").GetBoolean() && Local.GetProperty("agent").GetString() == "primary" &&
            Local.GetProperty("command").GetString() == "node" && Local.GetProperty("argsSummary").GetString()!.Contains('2') &&
            Local.GetProperty("env").GetProperty("API_KEY").GetString() == "***" &&
            Remote.GetProperty("url").GetString() == "https://example.com:8443" &&
            !Document.GetRawText().Contains("private-", StringComparison.Ordinal),
            "V3 ecosystem masks raw args, environment values, headers and all URL credential components");

        await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/agents/unknown/open-data", new { path = primary }, HttpStatusCode.NotFound);
        await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/agents/missing/open-data", new { path = primary }, HttpStatusCode.NotFound);
        Check(openedPath is null, "V3 ecosystem never opens data directories supplied in place of an unknown or missing agent");
        var Opened = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/agents/primary/open-data", new { path = secondary }, HttpStatusCode.OK);
        Check(openedPath == primary && Opened.GetProperty("path").GetString() == primary, "V3 ecosystem opens only the configured agent directory");
        var OpenedDsh = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/agents/dsh/open-data", new { path = defaultDsh }, HttpStatusCode.OK);
        Check(openedPath == dsh && OpenedDsh.GetProperty("path").GetString() == dsh, "V3 ecosystem opens the registered DSH home");

        await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/skills/sync", new { source = "arbitrary", scope = "codex" }, HttpStatusCode.BadRequest);
        await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/skills/sync", new { source = "library", scope = "all", includeRules = "false" }, HttpStatusCode.BadRequest);
        Check(File.ReadAllText(Path.Combine(secondary, "AGENTS.md")) == "# old fixture rules", "V3 ecosystem validates skill sync options before writing");
        byte[] OldCodexRuleList = File.ReadAllBytes(Path.Combine(secondary, "AGENTS.md"));
        byte[] OldDshRuleList = File.ReadAllBytes(Path.Combine(dsh, "AGENTS.md"));
        Settings.Library.RuleSource = Path.Combine(fixture, "missing-rule.md");
        var SkillSync = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/skills/sync",
            new { source = "library", scope = "all" }, HttpStatusCode.OK);
        var DshSkill = SkillSync.GetProperty("targets").EnumerateArray().Single(Item => Item.GetProperty("target").GetString() == "dsh");
        Check(SkillSync.GetProperty("succeeded").GetBoolean() && !SkillSync.GetProperty("includedRules").GetBoolean() &&
            SkillSync.GetProperty("targets").EnumerateArray().All(Item => Item.GetProperty("kind").GetString() == "skill") &&
            File.ReadAllText(Path.Combine(secondary, "skills", "portable-fixture", "SKILL.md")).Contains("Test Skill", StringComparison.Ordinal) &&
            File.ReadAllBytes(Path.Combine(secondary, "AGENTS.md")).SequenceEqual(OldCodexRuleList) &&
            File.ReadAllBytes(Path.Combine(dsh, "AGENTS.md")).SequenceEqual(OldDshRuleList),
            "V3 default sync applies skills without reading a missing rule source or modifying existing rules");
        Check(DshSkill.GetProperty("status").GetString() == "applied" && DshSkill.GetProperty("path").GetString() == Path.Combine(dsh, "skills") &&
            File.ReadAllText(Path.Combine(dsh, "skills", "portable-fixture", "SKILL.md")).Contains("Test Skill", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(defaultDsh, "skills", "portable-fixture", "SKILL.md")).Contains("Default DSH Skill", StringComparison.Ordinal),
            "V3 skill-only sync only writes the registered DSH home");
        var ExplicitSkillSync = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/skills/sync",
            new { source = "library", scope = "all", includeRules = false }, HttpStatusCode.OK);
        Check(ExplicitSkillSync.GetProperty("succeeded").GetBoolean() && !ExplicitSkillSync.GetProperty("includedRules").GetBoolean() &&
            File.ReadAllBytes(Path.Combine(secondary, "AGENTS.md")).SequenceEqual(OldCodexRuleList) &&
            File.ReadAllBytes(Path.Combine(dsh, "AGENTS.md")).SequenceEqual(OldDshRuleList),
            "V3 explicit skill-only sync also leaves rule files untouched");

        Settings.Library.RuleSource = rule;
        WriteSkill(source, "portable-fixture", "Updated Test Skill");
        var Sync = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/skills/sync",
            new { source = "library", scope = "all", includeRules = true }, HttpStatusCode.OK);
        var AppliedList = Sync.GetProperty("targets").EnumerateArray()
            .Where(Item => Item.GetProperty("status").GetString() == "applied").ToList();
        var DshRule = AppliedList.Single(Item => Item.GetProperty("path").GetString() == Path.Combine(dsh, "AGENTS.md"));
        Check(Sync.GetProperty("succeeded").GetBoolean() && Sync.GetProperty("includedRules").GetBoolean() && AppliedList.Count >= 2 &&
            AppliedList.All(Item => Item.TryGetProperty("backupPath", out var Saved) && ManagerPaths.IsUnder(Saved.GetString()!, backup) && Directory.Exists(Saved.GetString())) &&
            File.ReadAllText(Path.Combine(secondary, "AGENTS.md")).Contains("fixture rules", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(secondary, "skills", "portable-fixture", "SKILL.md")).Contains("Updated Test Skill", StringComparison.Ordinal) &&
            !Directory.Exists(Path.Combine(secondary, "skills", "excluded-fixture")), "V3 ecosystem runs authoritative preflight, backup and sync inside the fixture");
        Check(File.ReadAllText(Path.Combine(dsh, "AGENTS.md")) == "# fixture rules" &&
            File.ReadAllText(Path.Combine(dsh, "skills", "portable-fixture", "SKILL.md")).Contains("Updated Test Skill", StringComparison.Ordinal) &&
            File.ReadAllBytes(Path.Combine(DshRule.GetProperty("backupPath").GetString()!, "0.md")).SequenceEqual(OldDshRuleList) &&
            File.ReadAllText(Path.Combine(defaultDsh, "AGENTS.md")) == "# default DSH rules" &&
            File.ReadAllText(Path.Combine(defaultDsh, "skills", "portable-fixture", "SKILL.md")).Contains("Default DSH Skill", StringComparison.Ordinal),
            "V3 opt-in sync updates skills and rules with backup only in the registered DSH home");

        static void WriteSkill(string SkillRoot, string Name, string Description)
        {
            string directory = Directory.CreateDirectory(Path.Combine(SkillRoot, Name)).FullName;
            File.WriteAllText(Path.Combine(directory, "SKILL.md"), $"---\nname: {Name}\ndescription: {Description}\n---\n");
        }
    }
}
