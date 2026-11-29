using System.Net;
using System.Net.Http;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;
using Microsoft.Data.Sqlite;

internal static partial class WorkbenchTests
{
    private static async Task TestV3SeatPermissionsAsync(string Root, Action<bool, string> Check)
    {
        string database = Path.Combine(Root, "v3-seat-permissions.sqlite");
        const string WorkspaceId = "permission-workspace";
        const string LegacySeatId = "legacy-permission-seat";
        const string CursorSeatId = "cursor-permission-seat";
        const string CursorThreadId = "review-native-3";
        var Now = DateTimeOffset.UtcNow;
        string createdSeatId;
        using (var Seed = new WorkbenchSessionStore(database))
        {
            Seed.SaveWorkspace(new(WorkspaceId, "权限工作区", Root, false, null, Now, Now));
            SeedSeat(Seed, LegacySeatId, eWorkbenchProviderKind.Codex, "primary", "review-native-2");
            SeedSeat(Seed, CursorSeatId, eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId, CursorThreadId);
        }
        using (var OldDatabase = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            OldDatabase.Open();
            using var MigrationFixture = OldDatabase.CreateCommand();
            MigrationFixture.CommandText = "ALTER TABLE seats DROP COLUMN permission_mode; ALTER TABLE seats DROP COLUMN title_customized;";
            MigrationFixture.ExecuteNonQuery();
        }
        using (var Store = new WorkbenchSessionStore(database))
        using (var Codex = new ReviewProvider(Root) { SupportsPermissionMode = true })
        using (var Cursor = new ReviewProvider(Root, eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId) { SupportsPermissionMode = true })
        using (var Gateway = NewGateway(Store, Codex, Cursor))
        {
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            Check(Store.FindSeat(LegacySeatId) is { PermissionMode: null }, "V3 review upgrades legacy seat schema and leaves unpinned permission unset");
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { defaultPermissionMode = "ask" }, HttpStatusCode.OK);
            var Group = await PostJsonAsync(Http, "api/v1/groups", new { workspaceId = WorkspaceId, provider = "codex", instanceId = "primary" });
            var Created = Group.GetProperty("seat");
            createdSeatId = Created.GetProperty("id").GetString()!;
            Check(Created.GetProperty("permissionMode").GetString() == "ask", "V3 review single-seat creation snapshots global permission");
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(createdSeatId),
                new { clientRequestId = "initial-ask", prompt = "权限", permissionMode = "ask" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, createdSeatId, "initial-ask");
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(LegacySeatId),
                new { clientRequestId = "legacy-fallback", prompt = "权限" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, LegacySeatId, "legacy-fallback");
            Check(Codex.LastRequest?.PermissionMode == eWorkbenchPermissionMode.Ask &&
                Store.FindSeat(LegacySeatId)?.PermissionMode == eWorkbenchPermissionMode.Ask, "V3 review legacy seat permanently adopts the first effective default");
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(CursorSeatId),
                new { clientRequestId = "cursor-full", prompt = "权限", permissionMode = "full" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, CursorSeatId, "cursor-full");
            Check(Cursor.LastRequest?.PermissionMode == eWorkbenchPermissionMode.Full, "V3 review records a Full dispatch for Cursor");
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { defaultPermissionMode = "full" }, HttpStatusCode.OK);
        }

        using (var Reopened = new WorkbenchSessionStore(database))
        using (var Codex = new ReviewProvider(Root) { SupportsPermissionMode = true })
        using (var Cursor = new ReviewProvider(Root, eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId) { SupportsPermissionMode = true })
        using (var Gateway = NewGateway(Reopened, Codex, Cursor))
        {
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(createdSeatId),
                new { clientRequestId = "after-restart", prompt = "权限" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Reopened, createdSeatId, "after-restart");
            Check(Reopened.ReadPreferences().DefaultPermissionMode == eWorkbenchPermissionMode.Full &&
                Codex.LastRequest?.PermissionMode == eWorkbenchPermissionMode.Ask &&
                Reopened.FindSeat(createdSeatId)?.PermissionMode == eWorkbenchPermissionMode.Ask,
                "V3 review changed global default and restart preserve Ask on existing seat");

            Codex.HideTarget = true;
            await GetJsonAsync(Http, "api/v1/targets");
            var Missing = await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(createdSeatId),
                new { clientRequestId = "probe-missing", prompt = "权限" }, HttpStatusCode.ServiceUnavailable);
            Codex.BeforeProbe = _ => throw new IOException("fixture probe failure");
            await GetJsonAsync(Http, "api/v1/targets");
            var Failed = await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(createdSeatId),
                new { clientRequestId = "probe-failed", prompt = "权限", permissionMode = "full" }, HttpStatusCode.ServiceUnavailable);
            Check(Missing.GetProperty("code").GetString() == "permission_capability_unavailable" &&
                Failed.GetProperty("code").GetString() == "permission_capability_unavailable" && Codex.SentList.Count == 1 &&
                Reopened.FindReceipt(createdSeatId, "probe-missing") is null && Reopened.FindReceipt(createdSeatId, "probe-failed") is null,
                "V3 review missing and failed capability probes block dispatch prior to receipt");

            using (var Deleted = await Http.DeleteAsync($"api/v1/seats/{CursorSeatId}"))
                Check(Deleted.StatusCode == HttpStatusCode.NoContent && Cursor.SessionActionList.Contains((CursorThreadId, eWorkbenchSessionAction.Delete)),
                    "native delete routes to the bound Cursor instance and exact session");
            var Remounted = await PostJsonAsync(Http, "api/v1/groups", new
            {
                workspaceId = WorkspaceId, provider = "cursor", instanceId = CursorRelayRunner.InstanceId, externalSessionId = CursorThreadId
            });
            string seatId = Remounted.GetProperty("seat").GetProperty("id").GetString()!;
            foreach (string mode in new[] { "ask", "auto" })
            {
                var Rejected = await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath(seatId),
                    new { clientRequestId = mode, prompt = "权限", permissionMode = mode }, HttpStatusCode.Conflict);
                Check(Rejected.GetProperty("code").GetString() == "cursor_permission_downgrade_unsupported" &&
                    Reopened.FindReceipt(seatId, mode) is null && Cursor.SentList.Count == 0,
                    "V3 review prohibits native Cursor downgrade after restart, deletion and remount " + mode);
            }
            SeedSeat(Reopened, "fresh-cursor-seat", eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId, "review-native-2");
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath("fresh-cursor-seat"),
                new { clientRequestId = "fresh-ask", prompt = "权限", permissionMode = "ask" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Reopened, "fresh-cursor-seat", "fresh-ask");
            Check(Cursor.LastRequest?.PermissionMode == eWorkbenchPermissionMode.Ask,
                "V3 review different Cursor native session can still use Ask");
        }

        WorkbenchGatewayServer NewGateway(WorkbenchSessionStore Store, params IWorkbenchProvider[] ProviderList) =>
            new(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(), ProviderList, () => new ManagerSettings());

        void SeedSeat(WorkbenchSessionStore Store, string Id, eWorkbenchProviderKind Provider, string InstanceId, string ExternalId)
        {
            Store.SaveGroup(new(Id, WorkspaceId, eWorkbenchGroupKind.Single, "权限", null, false, Now, Now));
            Store.SaveSeat(new(Id, Id, WorkspaceId, Provider, InstanceId, ExternalId, "权限", "", "",
                eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        }

        static string MessagePath(string SeatId) => $"api/v1/seats/{SeatId}/messages";
    }
}
