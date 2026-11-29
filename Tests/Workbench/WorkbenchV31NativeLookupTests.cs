using System.Reflection;
using System.Text;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;
using Microsoft.Data.Sqlite;

internal static partial class WorkbenchTests
{
    private static async Task TestV31CliNativeLookupAsync(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "v31-native-cli")).FullName;
        string claudeRoot = Path.Combine(root, "claude");
        string cursorRoot = Path.Combine(root, "cursor");
        string nativeCursorRoot = Path.Combine(root, "cursor-native");
        var NativePermissionReader = typeof(CursorWorkbenchProvider).Assembly
            .GetType("CodexInstanceManager.Workbench.CursorWorkbenchNativePermissions", true)!
            .GetMethod("VerifyRelaySessionPermissionAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        using var Claude = new ClaudeRelayRunner(claudeRoot);
        using var Cursor = new CursorRelayRunner(cursorRoot, new FakeCursorCliForM1(Guid.NewGuid().ToString("D")),
            Path.Combine(root, "cursor-outbox"), LogError: Error => Console.Error.WriteLine(Error.Message), AutoOpenLog: () => false,
            VerifyWorkbenchPermission: VerifyCursorAsync);
        var Relay = new RelayStore(Path.Combine(root, "relay"));
        using var Coordinator = new RelayCoordinator(Relay, new StubRelayBridge(), Cursor: Cursor, Claude: Claude);
        var Host = new InstanceProfile { Id = "primary", HomePath = root, IsPrimary = true };
        var Settings = new ManagerSettings { InstanceList = [Host] };
        using var Store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
        var Now = DateTimeOffset.UtcNow;
        Store.SaveWorkspace(new("native-cli-ws", "项目", root, false, null, Now, Now));
        var CliStoreDict = new Dictionary<eWorkbenchProviderKind, RelayCliSessionStore>
        {
            [eWorkbenchProviderKind.Claude] = new(Path.Combine(claudeRoot, "sessions"), "Claude Code"),
            [eWorkbenchProviderKind.Cursor] = new(Path.Combine(cursorRoot, "sessions"))
        };
        var NativeDict = new Dictionary<(eWorkbenchProviderKind Provider, string Id), RelayCliSession>();
        var ProbeList = new List<(eWorkbenchProviderKind Provider, string Id, string Cwd, string Thinking)>();
        async Task<RelayCliSession?> ProbeAsync(ManagerSettings SettingsValue, eWorkbenchProviderKind Provider, RelayCliSession Registered,
            string Thinking, CancellationToken Cancellation)
        {
            Cancellation.ThrowIfCancellationRequested();
            ProbeList.Add((Provider, Registered.Id, Registered.Cwd, Thinking));
            var Native = NativeDict.GetValueOrDefault((Provider, Registered.Id));
            if (Provider == eWorkbenchProviderKind.Cursor && Native is not null && ManagerPaths.Same(Native.Cwd, Registered.Cwd))
                await VerifyCursorAsync(Native.Id, Native.Cwd, Cancellation);
            return Native;
        }
        var Constructor = typeof(AgentManagementService).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(Candidate => Candidate.GetParameters().Length == 7);
        var Service = (AgentManagementService)Constructor.Invoke(
        [
            Relay, Coordinator, new V31Catalog(root), Environment.ProcessPath!,
            (Func<ManagerSettings>)(() => Settings),
            (Func<ManagerSettings, eWorkbenchProviderKind, RelayCliSession, string, CancellationToken, Task<RelayCliSession?>>)ProbeAsync,
            (Func<eWorkbenchProviderKind, RelayCliSessionStore>)(Provider => CliStoreDict[Provider])
        ]);
        foreach (var eProvider in new[] { eWorkbenchProviderKind.Claude, eWorkbenchProviderKind.Cursor })
        {
            string instance = eProvider == eWorkbenchProviderKind.Claude ? ClaudeRelayRunner.InstanceId : CursorRelayRunner.InstanceId;
            string oldId = Guid.NewGuid().ToString("D");
            string nativeId = Guid.NewGuid().ToString("D");
            string mismatchId = Guid.NewGuid().ToString("D");
            string collisionId = Guid.NewGuid().ToString("D");
            var Registry = CliStoreDict[eProvider];
            Registry.Save(new(oldId, "同名执行", root, "old-model", Environment.ProcessPath!) { LastTaskId = "old-task" });
            SaveWorkbenchSeat(nativeId, "同名执行", "high");
            SaveWorkbenchSeat(mismatchId, "错目录", "");
            SaveWorkbenchSeat(collisionId, oldId, "");
            NativeDict[(eProvider, nativeId)] = new(nativeId, "同名执行", root, "native-variant", Environment.ProcessPath!);
            NativeDict[(eProvider, mismatchId)] = new(mismatchId, "错目录", Root, "native-variant", Environment.ProcessPath!);
            NativeDict[(eProvider, collisionId)] = new(collisionId, oldId, root, "native-variant", Environment.ProcessPath!);
            if (eProvider == eWorkbenchProviderKind.Cursor) WriteCursorPermission(nativeId, false);

            int probeCount = ProbeList.Count;
            Check((await ListAsync(instance, oldId)).Single().Id == oldId && ProbeList.Count == probeCount,
                $"V3.1 review {instance} exact old Relay ID bypasses Workbench name probes");
            Check(Registry.List(nativeId, 0).Count == 0 &&
                (await ListAsync(instance, "同名执行")).Single().Id == nativeId &&
                Registry.Get(nativeId).Model == "native-variant" &&
                ProbeList.Any(Item => Item == (eProvider, nativeId, root, "high")),
                $"V3.1 review {instance} verifies native ID/cwd and enrolls the Workbench seat over an old same-title Relay session");
            if (eProvider == eWorkbenchProviderKind.Cursor)
                Check(await RejectCursorNameAsync("错目录") && Registry.List(mismatchId, 0).Count == 0,
                    "V3.1 review Cursor rejects a Workbench native session reporting a different directory");
            else
                Check((await ListAsync(instance, "错目录")).Count == 0 && Registry.List(mismatchId, 0).Count == 0,
                    "V3.1 review Claude never registers a native session reporting a different directory");
            Check((await ListAsync(instance, oldId)).Single() is { Id: var Id, LastTaskId: "old-task" } && Id == oldId,
                $"V3.1 review {instance} retains exact old Relay registration metadata");

            if (eProvider == eWorkbenchProviderKind.Cursor)
            {
                string marker = Path.Combine(cursorRoot, "workbench-origin", nativeId + ".json");
                using var Origin = JsonDocument.Parse(File.ReadAllText(marker));
                Check(Origin.RootElement.GetProperty("source").GetString() == "workbench" &&
                    Origin.RootElement.GetProperty("sessionId").GetString() == nativeId, "V3.1 review Cursor import persists its Workbench source");
                WriteCursorPermission(nativeId, true);
                Check(await RejectFullAsync(async () => { await ListAsync(instance, "同名执行"); }) &&
                    await RejectFullAsync(async () => { await ListAsync(instance, nativeId); }),
                    "V3.1 review title lookup and imported exact ID both recheck and reject newly persisted Full");
                Check(await RejectFullAsync(() => DispatchAsync(instance, "同名执行", "full-title")) &&
                    await RejectFullAsync(() => DispatchAsync(instance, nativeId, "full-exact")) && Relay.Count() == 0,
                    "V3.1 review both title and exact ID dispatch reject Full before creating a task");
                Store.DeleteGroup(nativeId);
                using (var Reopened = new CursorRelayRunner(cursorRoot, VerifyWorkbenchPermission: VerifyCursorAsync))
                    Check(await RejectFullAsync(() => Reopened.PrepareAsync(new RelayTask
                    {
                        Channel = new RelayChannel { WorkerThreadId = nativeId, WorkingDirectory = root, CursorCliPath = Environment.ProcessPath! }
                    }, CancellationToken.None)), "V3.1 review runner recovery after reopening uses the durable source marker and rejects Full");

                string unavailableId = Guid.NewGuid().ToString("D");
                string legacyId = Guid.NewGuid().ToString("D");
                const string SharedTitle = "无 ACP 列表的同名会话";
                Registry.Save(new(legacyId, SharedTitle, root, "old-model", Environment.ProcessPath!));
                SaveWorkbenchSeat(unavailableId, SharedTitle, "");
                Check(await RejectCursorNameAsync(SharedTitle) && Registry.List(unavailableId, 0).Count == 0 &&
                    ProbeList.Any(Item => Item.Id == unavailableId), "V3.1 review missing Cursor session/list and native proof never falls back to an older same-title Relay entry");
                Check((await ListAsync(instance, legacyId)).Single().Id == legacyId,
                    "V3.1 review explicit legacy Cursor ID remains available without session/list");
                async Task<bool> RejectDispatchAsync()
                {
                    try
                    {
                        await Service.ExecuteAsync(new(Host.Id, "native-lookup-caller", "agent_start", JsonSerializer.SerializeToElement(new
                        {
                            instance, session = SharedTitle, request_id = "unverified-cursor", title = "核验",
                            instructions = "读取", acceptance = "完成", workspace = new { access = "read_only" }
                        })), CancellationToken.None);
                    }
                    catch (InvalidOperationException Error) when (Error.Message.Contains("精确 session ID", StringComparison.Ordinal)) { return true; }
                    return false;
                }
                Check(await RejectDispatchAsync() && Relay.Count() == 0,
                    "V3.1 review unverified Cursor name fails before creating or sending a Relay dispatch");
                await ConfirmLegacyQueryAsync(legacyId, "旧联调纳管", eWorkbenchSeatOwner.External);
                string relaySeatId = Guid.NewGuid().ToString("D");
                await ConfirmLegacyQueryAsync(relaySeatId, "旧联调持有", eWorkbenchSeatOwner.Relay);
                var Started = await Service.ExecuteAsync(new(Host.Id, "native-lookup-caller", "agent_start", JsonSerializer.SerializeToElement(new
                {
                    instance, session = legacyId, request_id = "explicit-old-cursor", title = "精确 ID",
                    instructions = "读取", acceptance = "完成", workspace = new { access = "read_only" }
                })), CancellationToken.None);
                Check(JsonSerializer.SerializeToElement(Started).GetProperty("thread_id").GetString() == legacyId,
                    "V3.1 review explicit legacy Cursor ID still dispatches to exactly that Relay session");
                using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (Cursor.IsRunning(legacyId)) await Task.Delay(20, Deadline.Token);

                async Task ConfirmLegacyQueryAsync(string Id, string Title, eWorkbenchSeatOwner Owner)
                {
                    var Legacy = new RelayCliSession(Id, Title, root, "old-model", Environment.ProcessPath!);
                    Registry.Save(Legacy);
                    SaveWorkbenchSeat(Id, Title, "", Owner);
                    NativeDict[(eProvider, Id)] = Legacy;
                    WriteCursorPermission(Id, false);
                    Check((await ListAsync(instance, Title)).Single().Id == Id &&
                        !File.Exists(Path.Combine(cursorRoot, "workbench-origin", Id + ".json")),
                        $"V3.1 review Cursor title lookup preserves provenance for a preexisting {Owner} session");
                    WriteCursorPermission(Id, true);
                    Check((await ListAsync(instance, Id)).Single().Id == Id,
                        $"V3.1 review Cursor legacy {Owner} exact ID still resolves after native Full is restored");
                }
            }

            async Task<bool> RejectCursorNameAsync(string Title)
            {
                try { await ListAsync(instance, Title); }
                catch (InvalidOperationException Error) when (Error.Message.Contains("精确 session ID", StringComparison.Ordinal)) { return true; }
                return false;
            }

            void SaveWorkbenchSeat(string Id, string Title, string Thinking, eWorkbenchSeatOwner Owner = eWorkbenchSeatOwner.Workbench)
            {
                Store.SaveGroup(new(Id, "native-cli-ws", eWorkbenchGroupKind.Single, Title, null, false, Now, Now));
                Store.SaveSeat(new(Id, Id, "native-cli-ws", eProvider, instance, Id, Title, "base-model", Thinking,
                    Owner, null, false, 0, Now, Now));
            }
        }

        async Task<List<RelayCliSession>> ListAsync(string Instance, string Selector) =>
            (List<RelayCliSession>)await Service.ExecuteAsync(new(Host.Id, "native-lookup-caller", "agent_sessions",
                JsonSerializer.SerializeToElement(new { instance = Instance, session = Selector })), CancellationToken.None);

        Task<object> DispatchAsync(string Instance, string Selector, string RequestId) =>
            Service.ExecuteAsync(new(Host.Id, "native-lookup-caller", "agent_start", JsonSerializer.SerializeToElement(new
            {
                instance = Instance, session = Selector, request_id = RequestId, title = "权限核验",
                instructions = "读取", acceptance = "完成", workspace = new { access = "read_only" }
            })), CancellationToken.None);

        async Task VerifyCursorAsync(string Id, string Cwd, CancellationToken Cancellation)
        {
            if (!await (Task<bool>)NativePermissionReader.Invoke(null, [Id, Cwd, nativeCursorRoot, false, Cancellation])!)
                throw new InvalidOperationException("测试夹具缺少原生权限");
        }

        static async Task<bool> RejectFullAsync(Func<Task> Action)
        {
            try { await Action(); }
            catch (InvalidOperationException Error) when (Error.Message.Contains("完全访问权限", StringComparison.Ordinal)) { return true; }
            return false;
        }

        void WriteCursorPermission(string Id, bool Full)
        {
            string directory = Path.Combine(nativeCursorRoot, "chats", "workspace-key", Id);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "meta.json"), JsonSerializer.Serialize(new { cwd = root, hasConversation = true }));
            using var Database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "store.db"), Pooling = false
            }.ToString());
            Database.Open();
            using var Command = Database.CreateCommand();
            Command.CommandText = """
                CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT OR REPLACE INTO meta (key, value) VALUES ('0', $value);
                """;
            Command.Parameters.AddWithValue("$value", Convert.ToHexString(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { agentId = Id, isRunEverything = Full }))));
            Command.ExecuteNonQuery();
        }
    }
}
