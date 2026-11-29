using System.Reflection;
using System.Text;
using System.Text.Json;
using CodexInstanceManager.Workbench;
using Microsoft.Data.Sqlite;

internal static partial class WorkbenchTests
{
    private static void TestV3CliPermissions(Action<bool, string> Check)
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
        var ClaudeMapping = typeof(ClaudeWorkbenchProvider).GetMethod("PermissionArgument", Flags)!;
        var CursorType = typeof(CursorWorkbenchProvider).Assembly.GetType("CodexInstanceManager.Workbench.CursorWorkbenchEndpoint", true)!;
        var CursorMapping = CursorType.GetMethod("AcpArguments", Flags)!;

        Check((string)ClaudeMapping.Invoke(null, [eWorkbenchPermissionMode.Ask])! == "manual" &&
              (string)ClaudeMapping.Invoke(null, [eWorkbenchPermissionMode.Auto])! == "auto" &&
              (string)ClaudeMapping.Invoke(null, [eWorkbenchPermissionMode.Full])! == "bypassPermissions",
            "V3 Claude maps the three workbench modes to native arguments");
        Check(((string[])CursorMapping.Invoke(null, [eWorkbenchPermissionMode.Ask])!).SequenceEqual(["--sandbox", "enabled", "acp"]) &&
              ((string[])CursorMapping.Invoke(null, [eWorkbenchPermissionMode.Auto])!).SequenceEqual(["acp"]) &&
              ((string[])CursorMapping.Invoke(null, [eWorkbenchPermissionMode.Full])!).SequenceEqual(["--force", "--sandbox", "disabled", "acp"]),
            "V3 Cursor ACP maps protected, native default and force launch arguments");
        var ClaudeDescriptionDict = (Dictionary<eWorkbenchPermissionMode, string>)
            typeof(ClaudeWorkbenchProvider).GetMethod("DescribePermissionModes", Flags)!.Invoke(null, null)!;
        var CursorDescriptionDict = (Dictionary<eWorkbenchPermissionMode, string>)
            typeof(CursorWorkbenchProvider).GetMethod("DescribePermissionModes", Flags)!.Invoke(null, null)!;
        Check(ClaudeDescriptionDict.Count == 3 && ClaudeDescriptionDict[eWorkbenchPermissionMode.Auto].Contains("模型、网关和组织策略") &&
              CursorDescriptionDict.Count == 3 && CursorDescriptionDict[eWorkbenchPermissionMode.Auto].Contains("原生白名单") &&
              CursorDescriptionDict[eWorkbenchPermissionMode.Full].Contains("随该原生会话保留"),
            "V3 provider permission descriptions state native availability and Cursor session persistence");

        var BuildResponse = typeof(ClaudeWorkbenchProvider).GetMethod("ToolPermissionResponse", Flags)!;
        var Input = JsonSerializer.SerializeToElement(new { command = "echo fixture" });
        using var Approved = JsonDocument.Parse((string)BuildResponse.Invoke(null, ["fixture", Input, eWorkbenchApprovalDecision.Approve])!);
        var Frame = Approved.RootElement.GetProperty("response");
        Check(Approved.RootElement.GetProperty("type").GetString() == "control_response" &&
              Frame.GetProperty("subtype").GetString() == "success" &&
              Frame.GetProperty("request_id").GetString() == "fixture" &&
              Frame.GetProperty("response").GetProperty("behavior").GetString() == "allow" &&
              Frame.GetProperty("response").GetProperty("updatedInput").GetProperty("command").GetString() == "echo fixture" &&
              !Frame.GetProperty("response").TryGetProperty("updatedPermissions", out _),
            "V3 Claude approval preserves input and only grants the current invocation");
        using var Denied = JsonDocument.Parse((string)BuildResponse.Invoke(null, ["fixture", Input, eWorkbenchApprovalDecision.Reject])!);
        var Denial = Denied.RootElement.GetProperty("response").GetProperty("response");
        Check(Denial.GetProperty("behavior").GetString() == "deny" && !Denial.TryGetProperty("updatedInput", out _),
            "V3 Claude denial grants no input or permission modifications");
    }

    private static async Task TestV3CursorNativePermissionsAsync(string Root, Action<bool, string> Check)
    {
        string configRoot = Path.Combine(Root, "cursor-native-permissions");
        var NativePermissions = typeof(CursorWorkbenchProvider).Assembly
            .GetType("CodexInstanceManager.Workbench.CursorWorkbenchNativePermissions", true)!;
        var Reader = NativePermissions.GetMethod("HasPersistedFullPermissionAsync", BindingFlags.Static | BindingFlags.NonPublic,
                null, [typeof(string), typeof(string), typeof(CancellationToken)], null)!;
        var PrintReader = NativePermissions.GetMethod("ReadPrintSessionPermissionAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        string elevatedId = Guid.NewGuid().ToString("D");
        string protectedId = Guid.NewGuid().ToString("D");
        string legacyId = Guid.NewGuid().ToString("D");
        string malformedId = Guid.NewGuid().ToString("D");
        string unmaterializedId = Guid.NewGuid().ToString("D");

        using (var Active = CreateFixture(elevatedId, """{"mode":"default","isRunEverything":true}"""))
        {
            string activePath = StorePath(elevatedId);
            string activeWalPath = activePath + "-wal";
            var DatabaseTimestamp = File.GetLastWriteTimeUtc(activePath);
            var WalTimestamp = File.GetLastWriteTimeUtc(activeWalPath);
            Check(File.Exists(activeWalPath) && await ReadAsync(elevatedId),
                "V3 Cursor observes Full from a committed active native SQLite WAL");
            Check(File.GetLastWriteTimeUtc(activePath) == DatabaseTimestamp && File.GetLastWriteTimeUtc(activeWalPath) == WalTimestamp &&
                  File.Exists(activePath + "-shm"), "V3 Cursor preserves native SQLite files during an active session read");
        }
        using (CreateFixture(protectedId, """{"mode":"default","isRunEverything":false}""")) { }
        using (CreateFixture(legacyId, """{"mode":"auto-run"}""")) { }
        using (CreateFixture(malformedId, """{"mode":"default","isRunEverything":"false"}""")) { }

        Check(await ReadAsync(elevatedId) && !await ReadAsync(protectedId) && await ReadAsync(legacyId),
            "V3 Cursor distinguishes elevated, protected and legacy force records");
        Check(!File.Exists(StorePath(protectedId) + "-wal") && !File.Exists(StorePath(protectedId) + "-shm"),
            "V3 Cursor does not create SQLite sidecars in a closed native session");
        Check(!await ReadAsync(unmaterializedId) && !Directory.Exists(Path.GetDirectoryName(StorePath(unmaterializedId))),
            "V3 Cursor tolerates an unmaterialized session without creating files");
        Check(await InvalidAsync(malformedId) && await InvalidAsync("../outside"),
            "V3 Cursor fails closed on a malformed native record or unsafe session ID");

        string printId = Guid.NewGuid().ToString("D");
        string printFullId = Guid.NewGuid().ToString("D");
        string printWrongId = Guid.NewGuid().ToString("D");
        string printPath = CreatePrintFixture(printId, printId, false);
        CreatePrintFixture(printFullId, printFullId, true);
        CreatePrintFixture(printWrongId, Guid.NewGuid().ToString("D"), false);
        Check(await ReadPrintAsync(printId, Root) == false && await ReadPrintAsync(printFullId, Root) == true,
            "V3.1 review Cursor proves local print session ID and cwd and distinguishes restricted from full permissions");
        Check(await ReadPrintAsync(printId, configRoot) is null && await ReadPrintAsync(unmaterializedId, Root) is null &&
            !File.Exists(printPath + "-wal") && !File.Exists(printPath + "-shm"),
            "V3.1 review Cursor print fallback rejects the wrong cwd and leaves native SQLite unchanged");
        bool mismatchFailed = false;
        try { await ReadPrintAsync(printWrongId, Root); }
        catch (InvalidDataException) { mismatchFailed = true; }
        Check(mismatchFailed, "V3.1 review Cursor rejects a native print database whose internal session ID differs from the exact directory");

        string StorePath(string Id) => Path.Combine(configRoot, "acp-sessions", Id, "store.db");
        Task<bool> ReadAsync(string Id) => (Task<bool>)Reader.Invoke(null, [Id, configRoot, CancellationToken.None])!;
        Task<bool?> ReadPrintAsync(string Id, string Cwd) => (Task<bool?>)PrintReader.Invoke(null, [Id, Cwd, configRoot, CancellationToken.None])!;

        string CreatePrintFixture(string Id, string AgentId, bool Full)
        {
            string directory = Path.Combine(configRoot, "chats", "workspace-key", Id);
            string path = Path.Combine(directory, "store.db");
            string metadata = JsonSerializer.Serialize(new { agentId = AgentId, isRunEverything = Full });
            using var Fixture = CreateFixture(Id, metadata, path);
            File.WriteAllText(Path.Combine(directory, "meta.json"), JsonSerializer.Serialize(new { cwd = Root, hasConversation = true }));
            return path;
        }

        async Task<bool> InvalidAsync(string Id)
        {
            try { await ReadAsync(Id); }
            catch (InvalidDataException) { return true; }
            return false;
        }

        SqliteConnection CreateFixture(string Id, string Metadata, string? PathValue = null)
        {
            string path = PathValue ?? StorePath(Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var Connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            Connection.Open();
            using var Command = Connection.CreateCommand();
            Command.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                PRAGMA journal_mode = WAL;
                INSERT INTO meta (key, value) VALUES ('0', $value);
                """;
            Command.Parameters.AddWithValue("$value", Convert.ToHexString(Encoding.UTF8.GetBytes(Metadata)));
            Command.ExecuteNonQuery();
            return Connection;
        }
    }
}
