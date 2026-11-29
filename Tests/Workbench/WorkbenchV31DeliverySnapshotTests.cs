using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestV31DeliveryUnknownSnapshotAsync(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "v31-delivery-snapshot")).FullName;
        const string NativeId = "review-original";
        const string RequestId = "origin-delivery-unknown";
        var Now = DateTimeOffset.UtcNow;
        using var Store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
        Store.SaveWorkspace(new("delivery-workspace", "Delivery", root, false, null, Now, Now));
        SaveSeat("origin");
        SaveSeat("observer");
        SaveSeat("late-observer");
        using var Fake = new ReviewProvider(root) { CompletionState = eWorkbenchCommandState.DeliveryUnknown };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Fake], () => new ManagerSettings());
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await Gateway.StartAsync(Deadline.Token);
        using var Http = ReviewHttp(Gateway);
        using var Socket = new ClientWebSocket();
        await Socket.ConnectAsync(new($"ws://127.0.0.1:{Gateway.BaseUri.Port}/ws/v1?token={Gateway.SessionToken}"), Deadline.Token);
        await SendWsAsync(Socket, new { type = "subscribe", seatId = "observer", afterSeq = 0 });
        var InitialSnapshot = await ReadSnapshotAsync();

        await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/seats/origin/messages",
            new { clientRequestId = RequestId, prompt = "原会话" }, HttpStatusCode.Accepted);
        while (Store.FindReceipt("origin", RequestId)?.State != eWorkbenchCommandState.DeliveryUnknown ||
            Store.FindSeat("origin")!.Running || WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", NativeId))
            await Task.Delay(20, Deadline.Token);
        Fake.CompletionState = eWorkbenchCommandState.Completed;

        var Blocked = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/seats/observer/messages",
            new { clientRequestId = "blocked-on-observer", prompt = "观察席位" }, HttpStatusCode.Conflict);
        var LateBlocked = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/seats/late-observer/messages",
            new { clientRequestId = "blocked-on-late-observer", prompt = "晚查历史的席位" }, HttpStatusCode.Conflict);
        Check(Blocked.GetProperty("code").GetString() == "delivery_unknown_pending" &&
            LateBlocked.GetProperty("code").GetString() == "delivery_unknown_pending" && Fake.SentList.Count == 1,
            "V3.1 review aliases cannot send while the original seat has a persistent delivery lock");
        var Locked = await GetJsonAsync(Http, "api/v1/seats/observer/history");
        var LockedSnapshot = await ReadSnapshotAsync();
        Check(!InitialSnapshot.GetProperty("deliveryUnknownPending").GetBoolean() &&
            Locked.GetProperty("deliveryUnknownPending").GetBoolean() && LockedSnapshot.GetProperty("deliveryUnknownPending").GetBoolean() &&
            LockedSnapshot.GetProperty("watermarkSeq").GetInt64() > InitialSnapshot.GetProperty("watermarkSeq").GetInt64() &&
            LockedSnapshot.GetProperty("receipts").EnumerateArray().Any(Receipt => Receipt.GetProperty("state").GetString() == "deliveryUnknown") &&
            Locked.GetProperty("receipts").EnumerateArray().Any(Receipt => Receipt.GetProperty("seatId").GetString() == "origin" &&
                Receipt.GetProperty("clientRequestId").GetString() == RequestId),
            "V3.1 review the current WebSocket subscription receives a new snapshot and watermark when another seat creates the lock");

        await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/origin/receipts/{RequestId}/resolve",
            new { state = "failed", errorMessage = "人工确认未送达" }, HttpStatusCode.OK);
        var UnlockedSnapshot = await ReadSnapshotAsync();
        Check(!UnlockedSnapshot.GetProperty("deliveryUnknownPending").GetBoolean() &&
            !UnlockedSnapshot.GetProperty("receipts").EnumerateArray().Any(Receipt => Receipt.GetProperty("state").GetString() == "deliveryUnknown") &&
            UnlockedSnapshot.GetProperty("watermarkSeq").GetInt64() > LockedSnapshot.GetProperty("watermarkSeq").GetInt64(),
            "V3.1 review the same long-lived WebSocket receives authoritative unlocked state and clean receipts without resubscribing or fetching history");
        using (var Reconnected = new ClientWebSocket())
        {
            await Reconnected.ConnectAsync(new($"ws://127.0.0.1:{Gateway.BaseUri.Port}/ws/v1?token={Gateway.SessionToken}"), Deadline.Token);
            await SendWsAsync(Reconnected, new { type = "subscribe", seatId = "observer", afterSeq = LockedSnapshot.GetProperty("watermarkSeq").GetInt64() });
            var Current = await ReadWsUntilAsync(Reconnected, Item => Item.GetProperty("type").GetString() == "seat.snapshot", TimeSpan.FromSeconds(5));
            Check(!Current.GetProperty("deliveryUnknownPending").GetBoolean() &&
                Current.GetProperty("watermarkSeq").GetInt64() == UnlockedSnapshot.GetProperty("watermarkSeq").GetInt64(),
                "V3.1 review reconnecting after a durable lock watermark replays a fresh authoritative snapshot");
        }
        var Unlocked = await GetJsonAsync(Http, "api/v1/seats/observer/history");
        var LateFirstHistory = await GetJsonAsync(Http, "api/v1/seats/late-observer/history");
        Check(!Unlocked.GetProperty("deliveryUnknownPending").GetBoolean() &&
            !LateFirstHistory.GetProperty("deliveryUnknownPending").GetBoolean() &&
            LateFirstHistory.GetProperty("receipts").GetArrayLength() == 0,
            "V3.1 review an alias first fetching history after release gets an authoritative explicit false");

        await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/seats/observer/messages",
            new { clientRequestId = "observer-after-unlock", prompt = "解锁后继续" }, HttpStatusCode.Accepted);
        await WaitReviewCompletedAsync(Store, "observer", "observer-after-unlock");
        Check(Fake.SentList.Count == 2, "V3.1 review the observer can send after the original seat resolves the native lock");

        void SaveSeat(string Id)
        {
            Store.SaveGroup(new(Id, "delivery-workspace", eWorkbenchGroupKind.Single, Id, null, false, Now, Now));
            Store.SaveSeat(new(Id, Id, "delivery-workspace", eWorkbenchProviderKind.Codex, "primary", NativeId, Id,
                "", "", eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        }

        Task<JsonElement> ReadSnapshotAsync() => ReadWsUntilAsync(Socket, Item =>
            Item.GetProperty("type").GetString() == "seat.snapshot" && Item.GetProperty("seat").GetProperty("id").GetString() == "observer",
            TimeSpan.FromSeconds(5));
    }
}
