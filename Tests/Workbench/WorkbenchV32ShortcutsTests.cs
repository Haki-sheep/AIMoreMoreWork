using System.Net;
using System.Net.Http;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;
using Microsoft.Data.Sqlite;

internal static partial class WorkbenchTests
{
    private static async Task TestV32ShortcutPreferencesAsync(string Root, Action<bool, string> Check)
    {
        const string PreferencePath = "api/v1/preferences";
        string dbPath = Path.Combine(Root, "v32-shortcuts.sqlite");
        var DefaultDict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["toggleSidebar"] = "Ctrl+B", ["toggleInspector"] = "Ctrl+L", ["toggleTerminal"] = "Ctrl+`",
            ["newSession"] = "Ctrl+N", ["focusSearch"] = "Ctrl+K", ["openSettings"] = "Ctrl+,", ["renameSeat"] = "F2"
        };
        var ExpectedDict = new Dictionary<string, string>(DefaultDict, StringComparer.Ordinal);
        using (var Store = new WorkbenchSessionStore(dbPath))
        using (var Gateway = CreateGateway(Store))
        {
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            Check(HasShortcuts(await GetJsonAsync(Http, PreferencePath), DefaultDict) &&
                HasShortcuts((await GetJsonAsync(Http, "api/v1/bootstrap")).GetProperty("preferences"), DefaultDict),
                "V3.2 GET preferences and bootstrap expose all seven authority defaults");

            ExpectedDict["toggleSidebar"] = "Ctrl+Shift+B";
            ExpectedDict["toggleInspector"] = "";
            ExpectedDict["toggleTerminal"] = "Ctrl++";
            ExpectedDict["renameSeat"] = "F24";
            var Updated = await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath, new
            {
                shortcuts = new { toggleSidebar = " shift + control + b ", toggleInspector = "", toggleTerminal = "ctrl + +", renameSeat = "f24" }
            }, HttpStatusCode.OK);
            Check(HasShortcuts(Updated, ExpectedDict), "V3.2 normalizes casing, whitespace, modifier order and the plus key while merging a partial patch");

            var Conflict = await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath,
                new { theme = "light", shortcuts = new { focusSearch = "SHIFT+CTRL+b" } }, HttpStatusCode.BadRequest);
            string conflictMessage = Conflict.GetProperty("message").GetString()!;
            Check(conflictMessage.Contains("toggleSidebar", StringComparison.Ordinal) && conflictMessage.Contains("focusSearch", StringComparison.Ordinal),
                "V3.2 normalized conflicts identify both bound actions");
            var Unknown = await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath,
                new { shortcuts = new { toggleEverything = "Ctrl+Y" } }, HttpStatusCode.BadRequest);
            Check(Unknown.GetProperty("message").GetString()!.Contains("toggleEverything", StringComparison.Ordinal),
                "V3.2 an unknown action returns an explicit 400 response");
            foreach (var Value in new object?[] { null, new { toggleSidebar = 7 }, new { toggleSidebar = "Ctrl+Unknown" },
                new { toggleSidebar = "Ctrl+Ctrl+B" }, new { toggleSidebar = "Ctrl+" }, new { toggleSidebar = "Ctrl+\u0001B" },
                new { toggleSidebar = new string('B', 65) } })
                await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath, new { shortcuts = Value }, HttpStatusCode.BadRequest);
            var AfterFailures = await GetJsonAsync(Http, PreferencePath);
            Check(HasShortcuts(AfterFailures, ExpectedDict) && AfterFailures.GetProperty("theme").GetString() == "dark",
                "V3.2 invalid patches leave the original shortcuts and other preferences intact");

            ExpectedDict["newSession"] = "Ctrl+K";
            ExpectedDict["focusSearch"] = "Ctrl+N";
            ExpectedDict["openSettings"] = "";
            var FullUpdate = await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath, new { shortcuts = ExpectedDict }, HttpStatusCode.OK);
            Check(HasShortcuts(FullUpdate, ExpectedDict), "V3.2 a full map can swap bindings and disable multiple shortcuts atomically");
            var OtherPreferences = await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath,
                new { theme = "light", sidebarWidth = 350, defaultPermissionMode = "ask", followUpMode = "queue" }, HttpStatusCode.OK);
            Check(HasShortcuts(OtherPreferences, ExpectedDict) && OtherPreferences.GetProperty("sidebarWidth").GetInt32() == 350,
                "V3.2 updating other preferences preserves shortcuts");
            await SendReviewJsonAsync(Http, HttpMethod.Put, PreferencePath + "/theme", new { theme = "dark" }, HttpStatusCode.OK);
        }

        using (var Reopened = new WorkbenchSessionStore(dbPath))
        using (var Gateway = CreateGateway(Reopened))
        {
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            var Preferences = await GetJsonAsync(Http, PreferencePath);
            Check(HasShortcuts(Preferences, ExpectedDict) &&
                HasShortcuts((await GetJsonAsync(Http, "api/v1/bootstrap")).GetProperty("preferences"), ExpectedDict) &&
                Preferences.GetProperty("theme").GetString() == "dark" && Preferences.GetProperty("followUpMode").GetString() == "queue",
                "V3.2 custom and disabled bindings survive restart and appear in both read paths");
        }

        string legacyPath = Path.Combine(Root, "v32-partial-shortcuts.sqlite");
        using var LegacyStore = new WorkbenchSessionStore(legacyPath);
        using (var Database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyPath, Pooling = false }.ToString()))
        {
            Database.Open();
            using var Insert = Database.CreateCommand();
            Insert.CommandText = "INSERT INTO workbench_preferences(key,value) VALUES('ui.shortcuts',$value)";
            Insert.Parameters.AddWithValue("$value", """{"toggleSidebar":"Ctrl+J","toggleInspector":""}""");
            Insert.ExecuteNonQuery();
        }
        var UpgradedDict = new Dictionary<string, string>(DefaultDict, StringComparer.Ordinal)
        {
            ["toggleSidebar"] = "Ctrl+J", ["toggleInspector"] = ""
        };
        using var LegacyGateway = CreateGateway(LegacyStore);
        await LegacyGateway.StartAsync(CancellationToken.None);
        using var LegacyHttp = ReviewHttp(LegacyGateway);
        Check(HasShortcuts(await GetJsonAsync(LegacyHttp, PreferencePath), UpgradedDict),
            "V3.2 older partial databases fill absent defaults while preserving edited and disabled values");
        var Partial = await SendReviewJsonAsync(LegacyHttp, HttpMethod.Put, PreferencePath,
            new { shortcuts = new { renameSeat = "Alt+F2" } }, HttpStatusCode.OK);
        UpgradedDict["renameSeat"] = "Alt+F2";
        Check(HasShortcuts(Partial, UpgradedDict), "V3.2 partial updates after default backfill preserve original user bindings");

        static bool HasShortcuts(JsonElement Preferences, Dictionary<string, string> Expected)
        {
            var Actual = Preferences.GetProperty("shortcuts").Deserialize<Dictionary<string, string>>()!;
            return Actual.Count == Expected.Count && Expected.All(Entry => Actual.TryGetValue(Entry.Key, out string? value) && value == Entry.Value);
        }

        static WorkbenchGatewayServer CreateGateway(WorkbenchSessionStore Store) =>
            new(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(), [], () => new ManagerSettings());
    }
}
