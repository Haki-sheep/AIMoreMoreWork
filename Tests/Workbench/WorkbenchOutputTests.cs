using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestChatOutputsAsync(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "chat-outputs")).FullName;
        string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        string codexHome = Directory.CreateDirectory(Path.Combine(root, "codex")).FullName;
        string nativeId = Guid.NewGuid().ToString("D");
        string generatedDirectory = Directory.CreateDirectory(Path.Combine(codexHome, "generated_images", nativeId)).FullName;
        byte[] ImageList = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j1xkAAAAASUVORK5CYII=");
        byte[] VideoList = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9];
        File.WriteAllBytes(Path.Combine(generatedDirectory, "exec-legacy.png"), ImageList);
        string savedImage = Path.Combine(generatedDirectory, "actual-name.png");
        File.WriteAllBytes(savedImage, ImageList);
        File.WriteAllBytes(Path.Combine(workspace, "sample.mp4"), VideoList);
        File.WriteAllBytes(Path.Combine(root, "outside.png"), ImageList);
        File.WriteAllText(Path.Combine(workspace, "unsafe.html"), "<script>alert(1)</script>");
        using var Store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
        var Settings = new ManagerSettings { InstanceList = [new() { Id = "primary", HomePath = codexHome }] };
        var Now = DateTimeOffset.UtcNow;
        Store.SaveWorkspace(new("output-ws", "Fixture", workspace, false, null, Now, Now));
        Store.SaveGroup(new("output-group", "output-ws", eWorkbenchGroupKind.Single, "Fixture", null, false, Now, Now));
        var Seat = Store.SaveSeat(new("output-seat", "output-group", "output-ws", eWorkbenchProviderKind.Codex, "primary", nativeId,
            "Fixture", "", "", eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        Store.UpsertItem(NativeImageItem("exec-legacy", Convert.ToBase64String(ImageList), 1));
        Store.UpsertItem(NativeImageItem("exec-with-path", savedImage, 2));
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [], () => Settings);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        using var Public = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway.BaseUri };
        const string previewRoute = "api/v1/seats/output-seat/outputs/preview";

        foreach (string itemId in new[] { "exec-legacy", "exec-with-path" })
        {
            var Preview = await SendReviewJsonAsync(Http, HttpMethod.Post, previewRoute, new { itemId }, HttpStatusCode.OK);
            using var Generated = await Public.GetAsync(Preview.GetProperty("url").GetString());
            Check(Generated.Content.Headers.ContentType?.MediaType == "image/png" &&
                (await Generated.Content.ReadAsByteArrayAsync()).SequenceEqual(ImageList),
                "native Codex images stream by savedPath or the original history item ID");
        }

        var Video = await SendReviewJsonAsync(Http, HttpMethod.Post, previewRoute, new { path = "./sample.mp4" }, HttpStatusCode.OK);
        string videoUrl = Video.GetProperty("url").GetString()!;
        using var RangeRequest = new HttpRequestMessage(HttpMethod.Get, videoUrl);
        RangeRequest.Headers.Range = new RangeHeaderValue(2, 4);
        using var RangeResponse = await Public.SendAsync(RangeRequest);
        Check(RangeResponse.StatusCode == HttpStatusCode.PartialContent && RangeResponse.Content.Headers.ContentType?.MediaType == "video/mp4" &&
            RangeResponse.Content.Headers.ContentRange?.ToString() == "bytes 2-4/10" &&
            (await RangeResponse.Content.ReadAsByteArrayAsync()).SequenceEqual(VideoList[2..5]), "local video supports HTTP range playback");
        using var HeadRequest = new HttpRequestMessage(HttpMethod.Head, videoUrl);
        using var Head = await Public.SendAsync(HeadRequest);
        Check(Head.Content.Headers.ContentLength == 10 && (await Head.Content.ReadAsByteArrayAsync()).Length == 0, "output HEAD reports byte length");
        using var CrossSite = new HttpRequestMessage(HttpMethod.Get, videoUrl);
        CrossSite.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        using var CrossResponse = await Public.SendAsync(CrossSite);
        Check(CrossResponse.StatusCode == HttpStatusCode.Forbidden, "cross-site HTML cannot load local output tickets");
        string[] UnsafePathList = [Path.Combine(root, "outside.png"), "../outside.png", @"\\localhost\share\image.png", "sample.mp4:stream"];
        foreach (string path in UnsafePathList)
        {
            var Rejected = await SendReviewJsonAsync(Http, HttpMethod.Post, previewRoute, new { path }, HttpStatusCode.Forbidden);
            Check(Rejected.GetProperty("code").GetString() == "output_outside_workspace", "output preview rejects out-of-scope or unsafe file paths");
        }
        var Unsupported = await SendReviewJsonAsync(Http, HttpMethod.Post, previewRoute, new { path = "unsafe.html" }, HttpStatusCode.BadRequest);
        var Missing = await SendReviewJsonAsync(Http, HttpMethod.Post, previewRoute, new { itemId = "missing" }, HttpStatusCode.NotFound);
        Check(Unsupported.GetProperty("code").GetString() == "bad_request" && Missing.GetProperty("code").GetString() == "not_found",
            "inline outputs require a known media type and native generation item");
        using var Unauthorized = await Public.PostAsync(previewRoute, new StringContent("{}"));
        Check(Unauthorized.StatusCode == HttpStatusCode.Unauthorized, "preview ticket creation requires Workbench authentication");

        WorkbenchTranscriptItem NativeImageItem(string Id, string Output, long Seq) =>
            new(Id, Seat.Id, "turn-1", eWorkbenchItemKind.ToolCall, eWorkbenchItemStatus.Completed, "imageGeneration",
                new(Id, "imageGeneration", "", Output, false), null, Seq, Now);
    }
}
