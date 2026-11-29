using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestV31ReboundDeliveryLockAsync(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "v31-rebound-delivery")).FullName;
        const string RequestId = "same-request-on-two-native-sessions";
        const string NewNativeId = "review-native-2";
        const string WorkspaceId = "rebound-ws";
        var Records = new FormationStore(Path.Combine(root, "formation"));
        var Settings = new ManagerSettings { InstanceList = [new() { Id = "primary", Name = "主实例", HomePath = root, IsPrimary = true }] };
        var Formation = new FormationService(Records, Settings, Catalog: new ReviewCatalog(root), Conversations: new FormationLifecycleTests.Fake());
        using var Store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
        var Now = DateTimeOffset.UtcNow;
        Store.SaveWorkspace(new(WorkspaceId, "换绑", root, false, null, Now, Now));
        using var Provider = new ReviewProvider(root) { SupportsPermissionMode = true, CompletionState = eWorkbenchCommandState.DeliveryUnknown };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(),
            [Provider], () => Settings, Formations: Records, Formation: Formation);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Gateway.StartAsync(Deadline.Token);
        using var Http = ReviewHttp(Gateway);
        var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/formations",
            new { workspaceId = WorkspaceId, theme = "真实编队换绑" }, HttpStatusCode.Created);
        string runId = Created.GetProperty("formation").GetProperty("runId").GetString()!;
        string groupId = Created.GetProperty("group").GetProperty("id").GetString()!;
        var Seat = Store.ListSeats(groupId).Single(Item => Item.Owner == eWorkbenchSeatOwner.Workbench);
        string seatPath = $"api/v1/seats/{Seat.Id}";
        await SendAsync("旧原生轮次");
        await WaitUnknownAsync();
        string oldNativeId = Store.FindSeat(Seat.Id)!.ExternalSessionId!;
        string oldObserver = await MountAsync(oldNativeId);

        await Formation.ExecuteAsync("member", JsonSerializer.SerializeToElement(new
        {
            run_id = runId, member_id = Seat.FormationMemberId, mode = "bind", session_id = NewNativeId, operation_id = "v31-rebind-native"
        }), FormationCaller.Operator(), Deadline.Token);
        await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/formations/{runId}/attach",
            new { workspaceId = WorkspaceId }, HttpStatusCode.OK);
        Check(Store.FindSeat(Seat.Id)!.ExternalSessionId == NewNativeId && Store.FindReceipt(Seat.Id, RequestId) is null,
            "V3.1 review the real formation rebind changes the source binding and permits reusing the local request ID");
        await SendAsync("新原生同号轮次");
        await WaitUnknownAsync();
        string newObserver = await MountAsync(NewNativeId);
        var NewReceipt = Store.FindReceipt(Seat.Id, RequestId)!;
        Check(Lock(oldNativeId)?.SeatId == Seat.Id && Lock(NewNativeId)?.SeatId == Seat.Id &&
            Provider.SentList.Select(Item => Item.SessionId).SequenceEqual([oldNativeId, NewNativeId]),
            "V3.1 review two real turns reuse the request ID and produce independent locks across a formation rebind");

        using var OldSocket = new ClientWebSocket();
        using var NewSocket = new ClientWebSocket();
        var LockedOld = await SubscribeAsync(OldSocket, oldObserver);
        var LockedNew = await SubscribeAsync(NewSocket, newObserver);
        long reboundWatermark = Store.CurrentWatermark(Seat.Id);
        Check(LockedOld.GetProperty("deliveryUnknownPending").GetBoolean() && LockedNew.GetProperty("deliveryUnknownPending").GetBoolean(),
            "V3.1 review both original native bindings initially snapshot as locked");

        var Resolved = await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{oldObserver}/receipts/{RequestId}/resolve",
            new { state = "failed", originSeatId = Seat.Id, errorMessage = "只核对旧会话" }, HttpStatusCode.OK);
        Check(Resolved.GetProperty("seatId").GetString() == Seat.Id && Resolved.GetProperty("state").GetString() == "failed" &&
            Resolved.GetProperty("seq").GetInt64() == 0, "V3.1 review settling a rebound source's old lock returns a detached terminal receipt");
        var UpdatedOld = await ReadFrameAsync(OldSocket, "seat.snapshot");
        Check(!UpdatedOld.GetProperty("deliveryUnknownPending").GetBoolean() &&
            UpdatedOld.GetProperty("watermarkSeq").GetInt64() > LockedOld.GetProperty("watermarkSeq").GetInt64() &&
            Lock(oldNativeId) is null && Lock(NewNativeId) is not null && Store.FindReceipt(Seat.Id, RequestId) == NewReceipt,
            "V3.1 review the old lock alone is removed and the new unknown receipt remains byte-for-byte equivalent");

        await SendWsAsync(NewSocket, new { type = "ping", ts = 42 });
        var NextNew = await ReadWsUntilAsync(NewSocket, _ => true, TimeSpan.FromSeconds(5));
        Check(NextNew.GetProperty("type").GetString() == "pong" &&
            Store.CurrentWatermark(newObserver) == LockedNew.GetProperty("watermarkSeq").GetInt64() &&
            Store.CurrentWatermark(Seat.Id) == reboundWatermark,
            "V3.1 review neither the new native alias nor the rebound source receives an unlock broadcast or watermark advance");

        WorkbenchDeliveryUnknownLock? Lock(string NativeId) => Store.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", NativeId);

        Task<JsonElement> SendAsync(string Prompt) => SendReviewJsonAsync(Http, HttpMethod.Post, seatPath + "/messages",
            new { clientRequestId = RequestId, prompt = Prompt }, HttpStatusCode.Accepted);

        async Task WaitUnknownAsync()
        {
            while (Store.FindReceipt(Seat.Id, RequestId)?.State != eWorkbenchCommandState.DeliveryUnknown ||
                Store.FindSeat(Seat.Id)!.Running ||
                WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", Store.FindSeat(Seat.Id)!.ExternalSessionId ?? ""))
                await Task.Delay(20, Deadline.Token);
        }

        async Task<string> MountAsync(string NativeId) =>
            (await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = WorkspaceId, provider = "codex", instanceId = "primary", externalSessionId = NativeId, title = NativeId },
                HttpStatusCode.Created)).GetProperty("seat").GetProperty("id").GetString()!;

        async Task<JsonElement> SubscribeAsync(ClientWebSocket Socket, string SeatId)
        {
            await Socket.ConnectAsync(new($"ws://127.0.0.1:{Gateway.BaseUri.Port}/ws/v1?token={Gateway.SessionToken}"), Deadline.Token);
            await SendWsAsync(Socket, new { type = "subscribe", seatId = SeatId, afterSeq = 0 });
            return await ReadFrameAsync(Socket, "seat.snapshot");
        }

        static Task<JsonElement> ReadFrameAsync(ClientWebSocket Socket, string Type) =>
            ReadWsUntilAsync(Socket, Value => Value.GetProperty("type").GetString() == Type, TimeSpan.FromSeconds(5));
    }
}
