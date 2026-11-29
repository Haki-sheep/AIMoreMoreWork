using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    #region Fonts

    private static async Task TestFontPreferencesAsync(string Root, Action<bool, string> Check)
    {
        string fixture = Directory.CreateDirectory(Path.Combine(Root, "font-preferences")).FullName;
        string database = Path.Combine(fixture, "workbench.sqlite");
        using (var LegacyStore = new WorkbenchSessionStore(database))
            LegacyStore.SaveTheme("light");

        using (var Store = new WorkbenchSessionStore(database))
        using (var Gateway = CreateFontGateway(Store))
        {
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            var Defaults = await GetJsonAsync(Http, "api/v1/preferences");
            Check(HasFonts(Defaults, "", "", 14) && Defaults.GetProperty("theme").GetString() == "light",
                "legacy preference rows retain their values and receive default font settings");
            var FontList = (await GetJsonAsync(Http, "api/v1/settings/fonts")).GetProperty("fonts").EnumerateArray()
                .Select(Font => Font.GetString()).ToArray();
            Check(FontList.SequenceEqual(new[] { "Arial", "Consolas", "Zebra" }),
                "installed font route trims, filters invalid and vertical names, deduplicates, and sorts");
            using var PublicHttp = new HttpClient { BaseAddress = Gateway.BaseUri };
            using var Unauthorized = await PublicHttp.GetAsync("api/v1/settings/fonts");
            Check(Unauthorized.StatusCode == HttpStatusCode.Unauthorized, "installed fonts require authentication");

            var Saved = await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences",
                new { fontFamily = " 微软雅黑 ", monoFontFamily = " Consolas ", fontSize = 17 }, HttpStatusCode.OK);
            Check(HasFonts(Saved, "微软雅黑", "Consolas", 17), "font preferences trim and save both families and size");
            foreach (var Patch in new object[]
            {
                new { fontFamily = "Arial;}" }, new { fontFamily = "@SimSun" }, new { monoFontFamily = "Consolas\t" },
                new { monoFontFamily = new string('a', 101) }, new { fontFamily = 7 },
                new { fontSize = 11 }, new { fontSize = 21 }, new { fontSize = 13.5 }
            })
                await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", Patch, HttpStatusCode.BadRequest);
            var Theme = await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { theme = "dark" }, HttpStatusCode.OK);
            Check(HasFonts(Theme, "微软雅黑", "Consolas", 17), "invalid font changes and unrelated preference patches leave font values intact");
        }

        using var ReopenedStore = new WorkbenchSessionStore(database);
        using var ReopenedGateway = CreateFontGateway(ReopenedStore);
        await ReopenedGateway.StartAsync(CancellationToken.None);
        using var ReopenedHttp = ReviewHttp(ReopenedGateway);
        var Preferences = await GetJsonAsync(ReopenedHttp, "api/v1/preferences");
        var Bootstrap = await GetJsonAsync(ReopenedHttp, "api/v1/bootstrap");
        Check(HasFonts(Preferences, "微软雅黑", "Consolas", 17) &&
            HasFonts(Bootstrap.GetProperty("preferences"), "微软雅黑", "Consolas", 17), "stored fonts survive reopening and bootstrap");
        var Cleared = await SendReviewJsonAsync(ReopenedHttp, HttpMethod.Put, "api/v1/preferences",
            new { fontFamily = "", monoFontFamily = "", fontSize = 20 }, HttpStatusCode.OK);
        Check(HasFonts(Cleared, "", "", 20), "font preferences can return to system families and accept the upper size boundary");

        WorkbenchGatewayServer CreateFontGateway(WorkbenchSessionStore Store) =>
            new(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(), [], () => new())
            {
                EcosystemHost = new(fixture, ListFonts: () =>
                    ["Zebra", " Arial ", "arial", "Consolas", "@Vertical", "invalid;{}", "Control\t", "", new string('x', 101)])
            };

        static bool HasFonts(JsonElement Preferences, string Family, string MonoFamily, int FontSize) =>
            Preferences.GetProperty("fontFamily").GetString() == Family &&
            Preferences.GetProperty("monoFontFamily").GetString() == MonoFamily &&
            Preferences.GetProperty("fontSize").GetInt32() == FontSize;
    }

    #endregion

    #region Rules

    private static async Task TestRuleSettingsAsync(string Root, Action<bool, string> Check)
    {
        const string EcosystemUrl = "api/v1/settings/ecosystem";
        const string SourceUrl = "api/v1/settings/rules/source";
        const string SyncUrl = "api/v1/settings/rules/sync";
        const string OpenUrl = "api/v1/settings/rules/open";
        const string CursorHeader = "---\ndescription: 全局编码与协作规范\nalwaysApply: true\n---\n\n";
        const string CodexAgent = "Codex · 主夹具";
        string fixture = Directory.CreateDirectory(Path.Combine(Root, "rule-settings")).FullName;
        string userRoot = Directory.CreateDirectory(Path.Combine(fixture, "user")).FullName;
        string codexHome = Directory.CreateDirectory(Path.Combine(userRoot, "codex")).FullName;
        string cursorHome = Directory.CreateDirectory(Path.Combine(userRoot, ".cursor", "rules")).FullName;
        string claudeHome = Directory.CreateDirectory(Path.Combine(userRoot, ".claude")).FullName;
        Directory.CreateDirectory(Path.Combine(userRoot, ".workbuddy"));
        string source = Path.Combine(codexHome, "AGENTS.md");
        string cursor = Path.Combine(cursorHome, "AI-global-rules.mdc");
        string claude = Path.Combine(claudeHome, "CLAUDE.md");
        string backupRoot = Path.Combine(fixture, "backups");
        string oldBody = "# 原规则\n";
        string newBody = "# 新规则\n\n保留正文与末尾换行\n";
        File.WriteAllText(source, oldBody);
        File.WriteAllText(cursor, CursorHeader + oldBody);
        var Settings = new ManagerSettings
        {
            InstanceList = [new() { Id = "primary", Name = "主夹具", HomePath = codexHome, IsPrimary = true }],
            Library = new() { RuleSource = source, SkillSource = Path.Combine(fixture, "skill-source") }
        };
        var OpenedList = new List<string>();
        using var Store = new WorkbenchSessionStore(Path.Combine(fixture, "workbench.sqlite"));
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [], () => Settings)
        {
            EcosystemHost = new(userRoot, backupRoot, OpenRulePath: OpenedList.Add)
        };
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var Rules = (await GetJsonAsync(Http, EcosystemUrl)).GetProperty("rules");
        Check(Rules.GetProperty("ruleSource").GetString() == source && Rules.GetProperty("exists").GetBoolean() &&
            Rules.GetProperty("content").GetString() == oldBody && Rules.GetProperty("sizeBytes").GetInt64() == Encoding.UTF8.GetByteCount(oldBody) &&
            Rules.GetProperty("updatedAt").TryGetDateTimeOffset(out _), "ecosystem returns rule source content, byte size and modification time");
        Check(RuleTarget(Rules, CodexAgent).GetProperty("isSource").GetBoolean() &&
            RuleTarget(Rules, CodexAgent).GetProperty("inSync").GetBoolean() &&
            RuleTarget(Rules, "Cursor").GetProperty("inSync").GetBoolean() &&
            !RuleTarget(Rules, "Claude Code").GetProperty("exists").GetBoolean() &&
            !RuleTarget(Rules, "WorkBuddy").GetProperty("inSync").GetBoolean(), "inventory distinguishes source, rendered MDC match, missing and manual targets");

        using var PublicHttp = new HttpClient { BaseAddress = Gateway.BaseUri };
        await SendReviewJsonAsync(PublicHttp, HttpMethod.Put, SourceUrl, new { content = "anonymous" }, HttpStatusCode.Unauthorized);
        foreach (var Invalid in new object[] { new { content = " \n\t" }, new { content = 123 }, new { wrong = "missing" } })
            await SendReviewJsonAsync(Http, HttpMethod.Put, SourceUrl, Invalid, HttpStatusCode.BadRequest);
        string exactLimit = new string('规', 349_525) + "x";
        await SendReviewJsonAsync(Http, HttpMethod.Put, SourceUrl, new { content = exactLimit + "x" }, HttpStatusCode.BadRequest);
        Check(File.ReadAllText(source) == oldBody, "invalid, oversized and anonymous writes leave the source intact");
        var Limit = await SendReviewJsonAsync(Http, HttpMethod.Put, SourceUrl, new { content = exactLimit }, HttpStatusCode.OK);
        Check(Limit.GetProperty("sizeBytes").GetInt64() == 1024 * 1024 && File.ReadAllText(source) == exactLimit,
            "source accepts exactly 1 MiB of UTF-8 even when JSON escaping expands the request");
        var Saved = await SendReviewJsonAsync(Http, HttpMethod.Put, SourceUrl, new { content = newBody }, HttpStatusCode.OK);
        Check(File.ReadAllText(source) == newBody && Saved.GetProperty("content").GetString() == newBody &&
            !RuleTarget(Saved, "Cursor").GetProperty("inSync").GetBoolean() && File.ReadAllText(cursor) == CursorHeader + oldBody,
            "saving preserves Markdown and refreshes sync status independently of target writes");

        var Preview = await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl,
            new { agents = new[] { "cursor", "Claude Code", CodexAgent, "WorkBuddy" }, dryRun = true }, HttpStatusCode.OK);
        Check(Preview.GetProperty("dryRun").GetBoolean() && Preview.GetProperty("succeeded").GetBoolean() &&
            !Preview.TryGetProperty("backupPath", out _) && !Directory.Exists(backupRoot) &&
            !File.Exists(claude) && File.ReadAllText(cursor) == CursorHeader + oldBody &&
            RuleStatus(Preview, "Cursor") == "updated" && RuleStatus(Preview, "Claude Code") == "created" &&
            RuleStatus(Preview, CodexAgent) == "source" && RuleStatus(Preview, "WorkBuddy") == "skipped",
            "dry run predicts changes and reports source or manual targets without writing");
        await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl, new { agents = Array.Empty<string>() }, HttpStatusCode.BadRequest);
        await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl, new { agents = new[] { "Cursor", "unknown-agent" } }, HttpStatusCode.BadRequest);
        await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl, new { dryRun = "true" }, HttpStatusCode.BadRequest);
        Check(File.ReadAllText(cursor) == CursorHeader + oldBody && !Directory.Exists(backupRoot), "invalid sync selection is rejected before changing files");

        var Selected = await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl, new { agents = new[] { "Cursor" } }, HttpStatusCode.OK);
        string backup = Selected.GetProperty("backupPath").GetString()!;
        Check(Selected.GetProperty("targets").GetArrayLength() == 1 && RuleStatus(Selected, "Cursor") == "updated" &&
            ManagerPaths.IsUnder(backup, backupRoot) && File.ReadAllText(Path.Combine(backup, "0.md")) == CursorHeader + oldBody &&
            File.Exists(Path.Combine(backup, "manifest.json")) && File.ReadAllText(cursor) == CursorHeader + newBody && !File.Exists(claude),
            "selected sync renders MDC and backs up the old file without touching unselected agents");
        var All = await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl, new { }, HttpStatusCode.OK);
        Check(!All.GetProperty("dryRun").GetBoolean() && RuleStatus(All, "Cursor") == "unchanged" &&
            RuleStatus(All, "Claude Code") == "created" && File.ReadAllText(claude) == newBody && File.ReadAllText(source) == newBody &&
            All.GetProperty("targets").EnumerateArray().All(Item => Item.GetProperty("status").GetString() is "unchanged" or "created"),
            "default sync selects eligible non-source targets and creates missing Markdown");
        var Inventory = (await GetJsonAsync(Http, EcosystemUrl)).GetProperty("rules");
        Check(RuleTarget(Inventory, "Cursor").GetProperty("inSync").GetBoolean() &&
            RuleTarget(Inventory, "Claude Code").GetProperty("inSync").GetBoolean(), "inventory confirms both target formats in sync");

        var FileResult = await SendReviewJsonAsync(Http, HttpMethod.Post, OpenUrl, new { kind = "file", path = cursor }, HttpStatusCode.OK);
        var FolderResult = await SendReviewJsonAsync(Http, HttpMethod.Post, OpenUrl, new { kind = "folder" }, HttpStatusCode.OK);
        Check(FileResult.GetProperty("kind").GetString() == "file" && FileResult.GetProperty("path").GetString() == source &&
            FolderResult.GetProperty("kind").GetString() == "folder" && FolderResult.GetProperty("path").GetString() == codexHome &&
            OpenedList.SequenceEqual(new[] { source, codexHome }), "opening uses the configured source or its parent only");
        await SendReviewJsonAsync(Http, HttpMethod.Post, OpenUrl, new { kind = "other" }, HttpStatusCode.BadRequest);
        Settings.Library.RuleSource = Path.Combine(fixture, "missing", "rule.md");
        await SendReviewJsonAsync(Http, HttpMethod.Post, OpenUrl, new { kind = "file" }, HttpStatusCode.NotFound);
        await SendReviewJsonAsync(Http, HttpMethod.Post, OpenUrl, new { kind = "folder" }, HttpStatusCode.NotFound);
        await SendReviewJsonAsync(Http, HttpMethod.Post, SyncUrl, new { }, HttpStatusCode.Conflict);
        Settings.Library.RuleSource = @"\\localhost\never-accessed\rules.md";
        await SendReviewJsonAsync(Http, HttpMethod.Put, SourceUrl, new { content = newBody }, HttpStatusCode.Conflict);
        await SendReviewJsonAsync(Http, HttpMethod.Post, OpenUrl, new { kind = "file" }, HttpStatusCode.Conflict);
        Check(OpenedList.Count == 2, "invalid, missing and network paths never reach the open callback");

        await CheckRuleLinkRejectionAsync(Settings, Http, OpenedList, Check);

        static JsonElement RuleTarget(JsonElement Rules, string Agent) =>
            Rules.GetProperty("targets").EnumerateArray().Single(Item => Item.GetProperty("agent").GetString() == Agent);

        static string? RuleStatus(JsonElement Result, string Agent) => RuleTarget(Result, Agent).GetProperty("status").GetString();
    }

    private static async Task CheckRuleLinkRejectionAsync(ManagerSettings Settings, HttpClient Http, List<string> OpenedList,
        Action<bool, string> Check)
    {
        string[] ProfileFolderList =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        ];
        string? junction = ProfileFolderList.Select(Folder => Path.Combine(Folder, "Application Data")).FirstOrDefault(PathValue =>
            Directory.Exists(PathValue) && (File.GetAttributes(PathValue) & FileAttributes.ReparsePoint) != 0);
        if (junction is null)
        {
            Console.WriteLine("[wb] Rule link check skipped: Windows compatibility junction unavailable");
            return;
        }

        int openCount = OpenedList.Count;
        Settings.Library.RuleSource = Path.Combine(junction, "mm-rule-test-" + Guid.NewGuid().ToString("N") + ".md");
        var Save = await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/settings/rules/source",
            new { content = "must be rejected" }, HttpStatusCode.Conflict);
        var Open = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/rules/open",
            new { kind = "folder" }, HttpStatusCode.Conflict);
        var Sync = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/settings/rules/sync",
            new { dryRun = true }, HttpStatusCode.Conflict);
        var Rules = (await GetJsonAsync(Http, "api/v1/settings/ecosystem")).GetProperty("rules");
        Check(Save.GetProperty("code").GetString() == "rule_source_write_failed" &&
            Open.GetProperty("code").GetString() == "rule_open_failed" &&
            Sync.GetProperty("code").GetString() == "rule_sync_preflight_failed" &&
            Rules.GetProperty("issues").EnumerateArray().Any(Issue => Issue.GetString()!.Contains("链接", StringComparison.Ordinal)) &&
            Rules.GetProperty("content").GetString() == "" &&
            OpenedList.Count == openCount && !File.Exists(Settings.Library.RuleSource), "existing Windows junction is blocked before write or open");
    }

    #endregion
}
