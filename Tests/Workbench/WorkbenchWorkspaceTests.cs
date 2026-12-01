using System.Net;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestWorkspacePathsAsync(string Root, Action<bool, string> Check)
    {
        string Fixture = Directory.CreateDirectory(Path.Combine(Root, "workspace-paths")).FullName;
        string Home = Directory.CreateDirectory(Path.Combine(Fixture, "codex")).FullName;
        string Primary = Directory.CreateDirectory(Path.Combine(Fixture, "primary")).FullName;
        string Secondary = Directory.CreateDirectory(Path.Combine(Fixture, "secondary")).FullName;
        string Offline = Path.Combine(Fixture, "offline");
        string StatePath = Path.Combine(Home, ".codex-global-state.json");
        var Source = new Dictionary<string, object>
        {
            ["project-order"] = new[] { "a", "b" },
            ["local-projects"] = new
            {
                b = new { name = "离线项目", rootPaths = new[] { Offline, Secondary } },
                a = new { name = "多目录项目", rootPaths = new[] { Primary, Secondary, Secondary.ToUpperInvariant() + Path.DirectorySeparatorChar } }
            }
        };
        string OriginalState = JsonSerializer.Serialize(Source);
        File.WriteAllText(StatePath, OriginalState);

        var Profile = new InstanceProfile { Id = "primary", IsPrimary = true, HomePath = Home };
        var Settings = new ManagerSettings { InstanceList = [Profile] };
        var Relay = new RelayStore(Path.Combine(Fixture, "relay"));
        Relay.Save(new RelayTask
        {
            RequestKey = "old-chat", CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), State = eRelayState.Accepted,
            Channel = new() { WorkerInstance = Profile, WorkerThreadId = "old-native", CreateTitle = "历史聊天", WorkingDirectory = Primary, WorkerSessionCreated = true }
        });
        using var Store = new WorkbenchSessionStore(Path.Combine(Fixture, "workbench.sqlite"));
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(),
            [new FakeWorkbenchProvider(Primary, Secondary, AutoApprove: true)], () => Settings, Port: 0, Relay: Relay);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var Imported = await PostJsonAsync(Http, "api/v1/workspaces/import", new { instanceId = Profile.Id });
        var Projects = Imported.GetProperty("workspaces").EnumerateArray().ToList();
        Check(Projects.Count == 2 && Projects[0].GetProperty("name").GetString() == "多目录项目", "workspace import preserves native project order and name");
        Check(Projects[0].GetProperty("rootPaths").EnumerateArray().Select(Item => Item.GetString()).SequenceEqual(new[] { Primary, Secondary }),
            "workspace import deduplicates root paths and preserves primary");
        Check(Projects[1].GetProperty("rootPath").GetString() == Offline && Projects[1].GetProperty("rootPaths").GetArrayLength() == 2,
            "workspace import keeps offline roots and shared secondary paths");
        var Repeated = await PostJsonAsync(Http, "api/v1/workspaces/import", new { instanceId = Profile.Id });
        Check(Repeated.GetProperty("workspaces").GetArrayLength() == 0 && Repeated.GetProperty("skipped").GetInt32() == 2,
            "workspace import is idempotent by primary path");
        var Bootstrap = await GetJsonAsync(Http, "api/v1/bootstrap");
        Check(Bootstrap.GetProperty("groups").GetArrayLength() == 0 && Bootstrap.GetProperty("seats").GetArrayLength() == 0 &&
            File.ReadAllText(StatePath) == OriginalState, "workspace import and subsequent bootstrap do not restore source chats or write native state");

        string workspaceId = Projects[0].GetProperty("id").GetString()!;
        var LegacySeat = await PostJsonAsync(Http, "api/v1/groups", new { workspaceId, provider = "codex", instanceId = "primary", deferNativeSession = true });
        string legacySeatId = LegacySeat.GetProperty("seat").GetProperty("id").GetString()!;
        Store.SaveSeat(Store.FindSeat(legacySeatId)! with { WorkingDirectory = null });
        var Selected = await PostJsonAsync(Http, "api/v1/groups", new { workspaceId, provider = "codex", instanceId = "primary", rootPath = Secondary, externalSessionId = "ext-other-project" });
        Check(Selected.GetProperty("seat").GetProperty("workingDirectory").GetString() == Secondary, "attached chat uses the explicitly selected project folder");
        var Edited = await SendReviewJsonAsync(Http, HttpMethod.Patch, $"api/v1/workspaces/{workspaceId}",
            new { name = "编辑后项目", rootPaths = new[] { Secondary }, pinned = true }, HttpStatusCode.OK);
        Check(Edited.GetProperty("name").GetString() == "编辑后项目" && Edited.GetProperty("pinned").GetBoolean() &&
            Edited.GetProperty("rootPath").GetString() == Secondary, "workspace edit persists the name, primary path and pin");
        Check(Store.FindSeat(legacySeatId)!.WorkingDirectory == Primary, "legacy chat retains its working directory after the project primary path changes");
        var AfterEdit = await PostJsonAsync(Http, "api/v1/workspaces/import", new { instanceId = Profile.Id });
        Check(AfterEdit.GetProperty("workspaces").GetArrayLength() == 0, "changing an imported project's primary path does not create a duplicate on resync");
    }
}
