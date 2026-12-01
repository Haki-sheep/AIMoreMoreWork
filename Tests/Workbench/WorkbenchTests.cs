using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    public static async Task<int> RunAsync(bool SessionDiagnosticsOnly, bool CodexDispatchOnly)
    {
        string Root = Path.Combine(Path.GetTempPath(), "MmWorkbenchTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        int assertions = 0;
        void Check(bool Condition, string Message)
        {
            if (!Condition) throw new Exception("WORKBENCH TEST FAILED: " + Message);
            assertions++;
        }

        bool passed = false;
        try
        {
            if (CodexDispatchOnly)
            {
                await TestV3CodexAsync(Root, Check);
                Console.WriteLine($"PASS workbench Codex dispatch {assertions} assertions");
                passed = true;
                return 0;
            }
            TestSessionDiagnostics(Root, Check);
            if (SessionDiagnosticsOnly)
            {
                Console.WriteLine($"PASS session-doctor {assertions} assertions");
                passed = true;
                return 0;
            }
            Console.WriteLine("[wb] TestStore...");
            TestStore(Root, Check);
            Console.WriteLine("[wb] TestBidirectionalLease (M1)...");
            await TestBidirectionalLeaseAsync(Root, Check);
            Console.WriteLine("[wb] TestM1SendLeaseAndHandoff (M1)...");
            await TestM1SendLeaseAndHandoffAsync(Root, Check);
            Console.WriteLine("[wb] TestJsonRpcNotificationsAndApprovals (B1)...");
            await TestJsonRpcNotificationsAsync(Root, Check);
            Console.WriteLine("[wb] TestGitServiceAndUntrackedDir (M4)...");
            await TestGitServiceAsync(Root, Check);
            Console.WriteLine("[wb] TestTerminalServiceComputedOutput (N5)...");
            await TestTerminalServiceAsync(Root, Check);
            Console.WriteLine("[wb] TestGatewayEndToEnd (B2/M2/M5/M8/M9/N1)...");
            await TestGatewayEndToEndAsync(Root, Check);
            await TestWorkspacePathsAsync(Root, Check);
            Console.WriteLine("[wb] TestM2DshCancelObservation (M2)...");
            await TestM2DshCancelObservationAsync(Root, Check);
            Console.WriteLine("[wb] TestV2Gateway...");
            await TestV2GatewayAsync(Root, Check);
            Console.WriteLine("[wb] TestV2Review...");
            await TestV2ReviewAsync(Root, Check);
            Console.WriteLine("[wb] TestV21ModelsAndAttachments...");
            TestV21ModelCatalogs(Check);
            await TestV21AttachmentsAsync(Root, Check);
            Console.WriteLine("[wb] TestV22TargetsGitSubagentsAndQuota...");
            await TestV22TargetsAsync(Root, Check);
            await TestV22SubagentsAsync(Root, Check);
            TestV22Quota(Check);
            Console.WriteLine("[wb] TestV22ReviewBlockers...");
            await TestV22ReviewImagesAsync(Root, Check);
            await TestV22ReviewFormationPreflightAsync(Root, Check);
            await TestV22ReviewSubagentsAsync(Root, Check);
            Console.WriteLine("[wb] TestV3PreferencesPermissionAndNoise...");
            await TestV3PreferencesPermissionAndNoiseAsync(Root, Check);
            TestV3CliPermissions(Check);
            await TestV3CursorNativePermissionsAsync(Root, Check);
            Console.WriteLine("[wb] TestV3Codex...");
            await TestV3CodexAsync(Root, Check);
            Console.WriteLine("[wb] TestPlanTools...");
            await TestPlanToolsAsync(Root, Check);
            await TestChatOutputsAsync(Root, Check);
            Console.WriteLine("[wb] TestUserInputFollowUp...");
            await TestUserInputFollowUpAsync(Root, Check);
            Console.WriteLine("[wb] TestV3Ecosystem...");
            await TestV3EcosystemAsync(Root, Check);
            Console.WriteLine("[wb] TestOpenCodeConnection...");
            await TestOpenCodeConnectionAsync(Root, Check);
            Console.WriteLine("[wb] TestDevinConnection...");
            await TestDevinConnectionAsync(Root, Check);
            Console.WriteLine("[wb] TestV3SeatPermissions...");
            await TestV3SeatPermissionsAsync(Root, Check);
            await TestSessionLifecycleAsync(Root, Check);
            Console.WriteLine("[wb] TestV31FollowUpContextAndRelay...");
            await TestV31Async(Root, Check);
            await TestV31ReboundDeliveryLockAsync(Root, Check);
            await TestV31CliNativeLookupAsync(Root, Check);
            await TestV31DeliveryUnknownSnapshotAsync(Root, Check);
            Console.WriteLine("[wb] TestV32ShortcutPreferences...");
            await TestV32ShortcutPreferencesAsync(Root, Check);
            Console.WriteLine("[wb] TestFontPreferencesAndRules...");
            await TestFontPreferencesAsync(Root, Check);
            await TestRuleSettingsAsync(Root, Check);
            Console.WriteLine("[wb] TestRuntimeRetryAndEmbeddedAssets (M5/M6/N4)...");
            await TestRuntimeBootstrapAsync(Root, Check);
            Console.WriteLine($"PASS workbench {assertions} assertions; fixture={Root}");
            passed = true;
            return 0;
        }
        catch (Exception Error)
        {
            Console.Error.WriteLine("[wb] FAILED: " + Error);
            throw;
        }
        finally
        {
            if (!ManagerPaths.IsUnder(Root, Path.GetTempPath())) throw new IOException("测试清理路径越界");
            if (Directory.Exists(Root))
            {
                try
                {
                    foreach (string filePath in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    {
                        var Attributes = File.GetAttributes(filePath);
                        if ((Attributes & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(filePath, Attributes & ~FileAttributes.ReadOnly);
                    }
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        try { Directory.Delete(Root, true); break; }
                        catch (IOException) when (attempt < 4) { Thread.Sleep(150); }
                        catch (UnauthorizedAccessException) when (attempt < 4) { Thread.Sleep(150); }
                    }
                }
                catch when (!passed) { }
            }
        }
    }

    #region V2 review regression

    private static void TestV21ModelCatalogs(Action<bool, string> Check)
    {
        using var AgCatalog = JsonDocument.Parse("""
            {
              "clientModelConfigs": [
                {"modelId":"gemini-4-neon-high","modelOrAlias":{"model":"M532"},"supportsImages":true,"supportedMimeTypes":["image/png"]},
                {"modelId":"gemini-4-neon-low","modelOrAlias":{"model":"M530"}},
                {"modelId":"gemini-4-neon-medium","modelOrAlias":{"model":"M531"}},
                {"modelId":"gemini-4-neon-xhigh","modelOrAlias":{"model":"M535"}},
                {"modelId":"gemini-4-carbon-high","modelOrAlias":{"model":"M542"}},
                {"modelId":"gemini-4-carbon-low","modelOrAlias":{"model":"M540"}},
                {"modelId":"gemini-4-carbon-medium","modelOrAlias":{"model":"M541"}},
                {"modelId":"gpt-oss-120b-medium","modelOrAlias":{"model":"M700"}}
              ],
              "groupedModels": {
                "gemini-4-neon":{"supportedThinkingLevels":[{"thinkingSuffix":"high"},{"thinkingSuffix":"medium"},{"thinkingSuffix":"xhigh"},{"thinkingSuffix":"low"}]},
                "gemini-4-carbon":{"supportedThinkingLevels":[{"thinkingSuffix":"high"},{"thinkingSuffix":"low"},{"thinkingSuffix":"medium"}]}
              },
              "defaultOverrideModelConfig": {"modelOrAlias":{"model":"M532"}}
            }
            """);
        using var CursorCatalog = JsonDocument.Parse("""
            {"models":[{"value":"gpt-5.3-codex","configOptions":[{"category":"thought_level","currentValue":"medium","options":[{"value":"low"},{"value":"medium"},{"value":"high"}]}]}]}
            """);
        List<string> CursorNativeList = ["grok-4.7-low", "grok-4.7-medium", "grok-4.7-xhigh", "grok-4.7-high-fast",
            "gpt-5.3-codex-low-fast", "gpt-5.3-codex-fast", "gpt-5.3-codex-high-fast", "gpt-5.3-codex",
            "composer-2.5", "claude-4.6-sonnet-medium-thinking", "claude-sonnet-4-6-thinking-high"];
        var Ag = NewCatalog("AntigravityWorkbenchModels", AgCatalog.RootElement);
        var Cursor = NewCatalog("CursorWorkbenchModels", CursorNativeList, CursorCatalog.RootElement, "", "grok-4.7", "medium", "");
        var AgEffortDict = Property<Dictionary<string, List<string>>>(Ag, "ModelThinkingDict");
        var CursorEffortDict = Property<Dictionary<string, List<string>>>(Cursor, "ModelThinkingDict");
        Check(Property<List<string>>(Ag, "ModelList").SequenceEqual(["gemini-4-neon", "gemini-4-carbon", "gpt-oss-120b"]) &&
            AgEffortDict["gemini-4-neon"].SequenceEqual(["low", "medium", "high", "xhigh"]) &&
            AgEffortDict["gemini-4-carbon"].SequenceEqual(["low", "medium", "high"]) &&
            AgEffortDict["gpt-oss-120b"].SequenceEqual(["medium"]), "V2.1 Antigravity catalog groups variants and orders exact efforts");
        Check(Property<string>(Ag, "DefaultModel") == "gemini-4-neon" && Property<string>(Ag, "DefaultThinking") == "high" &&
            Resolve<JsonElement>(Ag, "gemini-4-neon", "").GetProperty("model").GetString() == "M532" &&
            Resolve<JsonElement>(Ag, "gemini-4-neon", "xhigh").GetProperty("model").GetString() == "M535" &&
            Resolve<JsonElement>(Ag, "GEMINI-4-NEON-HIGH", "").GetProperty("model").GetString() == "M532",
            "V2.1 Antigravity canonical selection and legacy IDs resolve to real enums");
        Check(Property<List<string>>(Cursor, "ModelList").SequenceEqual(
                ["grok-4.7", "grok-4.7-fast", "gpt-5.3-codex-fast", "gpt-5.3-codex", "composer-2.5", "claude-sonnet-4-6-thinking"]) &&
            CursorEffortDict["grok-4.7"].SequenceEqual(["low", "medium", "xhigh"]) &&
            CursorEffortDict["grok-4.7-fast"].SequenceEqual(["high"]) &&
            CursorEffortDict["composer-2.5"].Count == 0 &&
            CursorEffortDict["gpt-5.3-codex-fast"].SequenceEqual(["low", "medium", "high"]),
            "V2.1 Cursor groups native IDs without conflating fast variants");
        Check(Property<string>(Cursor, "DefaultModel") == "grok-4.7" && Property<string>(Cursor, "DefaultThinking") == "medium" &&
            Resolve<string>(Cursor, "grok-4.7", "") == "grok-4.7-medium" &&
            Resolve<string>(Cursor, "gpt-5.3-codex-fast", "medium") == "gpt-5.3-codex-fast" &&
            Resolve<string>(Cursor, "GPT-5.3-CODEX-HIGH-FAST", "") == "gpt-5.3-codex-high-fast" &&
            Resolve<string>(Cursor, "claude-4.6-sonnet-medium-thinking", "") == "claude-4.6-sonnet-medium-thinking",
            "V2.1 Cursor reconstructs exact native IDs and retains legacy aliases");

        static object NewCatalog(string Name, params object?[] ArgumentList) =>
            Activator.CreateInstance(typeof(WorkbenchRuntime).Assembly.GetType("CodexInstanceManager.Workbench." + Name, throwOnError: true)!, ArgumentList)!;
        static T Property<T>(object Catalog, string Name) => (T)Catalog.GetType().GetProperty(Name)!.GetValue(Catalog)!;
        static T Resolve<T>(object Catalog, string Model, string Thinking) =>
            (T)Catalog.GetType().GetMethod("Resolve")!.Invoke(Catalog, [Model, Thinking])!;
    }

    private static async Task TestV21AttachmentsAsync(string Root, Action<bool, string> Check)
    {
        string folder = Path.Combine(Root, "v21");
        Directory.CreateDirectory(folder);
        string dbPath = Path.Combine(folder, "workbench.sqlite");
        string workspaceId = "v21-workspace";
        string seatId = "v21-attach";
        string siblingId = "v21-sibling";
        string groupId = "v21-group";
        string workspaceCleanupId = "v21-workspace-cleanup";
        string groupCleanupId = "v21-group-cleanup";
        var Now = DateTimeOffset.UtcNow;
        var StoredList = new List<WorkbenchImageAttachment>();
        WorkbenchImageAttachment GroupImage;
        WorkbenchImageAttachment WorkspaceImage;
        using (var Store = new WorkbenchSessionStore(dbPath))
        using (var Provider = new ReviewProvider(Root) { SupportsImages = true })
        using (var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => new ManagerSettings(), AllowedOrigins: ["http://127.0.0.1:32123"]))
        {
            Store.SaveWorkspace(new(workspaceId, "V2.1", Root, false, null, Now, Now));
            Store.SaveGroup(new(groupId, workspaceId, eWorkbenchGroupKind.Formation, "Fixture", null, false, Now, Now));
            Store.SaveGroup(new(groupCleanupId, workspaceId, eWorkbenchGroupKind.Single, "Fixture", null, false, Now, Now));
            Store.SaveGroup(new(workspaceCleanupId, workspaceId, eWorkbenchGroupKind.Single, "Fixture", null, false, Now, Now));
            foreach (var (Seat, Group) in new[] { (seatId, groupId), (siblingId, groupId), (groupCleanupId, groupCleanupId), (workspaceCleanupId, workspaceCleanupId) })
                Store.SaveSeat(new(Seat, Group, workspaceId, eWorkbenchProviderKind.Codex, "primary", null, "图片", "", "",
                    eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));

            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            using var PublicHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway.BaseUri };
            string uploadPath = $"api/v1/seats/{seatId}/attachments";
            string messagePath = $"api/v1/seats/{seatId}/messages";
            byte[] PngList = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            (string FileName, string MimeType, byte[] DataList)[] Fixtures =
            [
                ("pixel.png", "image/png", PngList),
                ("pixel.jpg", "image/jpeg", [255, 216, 255, 217]),
                ("pixel.webp", "image/webp", [82, 73, 70, 70, 4, 0, 0, 0, 87, 69, 66, 80]),
                ("pixel.gif", "image/gif", Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"))
            ];
            foreach (var (FileName, MimeType, DataList) in Fixtures)
            {
                var Image = await UploadAsync(Http, seatId, FileName, MimeType, DataList);
                StoredList.Add(Image);
                using var Preview = await PublicHttp.GetAsync(Image.Url);
                Check(Regex.IsMatch(Image.AttachmentId, "^[0-9a-f]{32}$") && Image.FileName == FileName && Image.MimeType == MimeType &&
                    Image.SizeBytes == DataList.Length && Preview.IsSuccessStatusCode && Preview.Content.Headers.ContentType?.MediaType == MimeType &&
                    Preview.Headers.TryGetValues("Cross-Origin-Resource-Policy", out var Policy) && Policy.Single() == "same-origin" &&
                    (await Preview.Content.ReadAsByteArrayAsync()).SequenceEqual(DataList), "V2.1 uploads and previews " + MimeType);
            }
            var First = StoredList[0];
            var Body = new { fileName = "pixel.png", mimeType = "image/png", dataBase64 = Convert.ToBase64String(PngList) };
            await SendReviewJsonAsync(PublicHttp, HttpMethod.Post, uploadPath, Body, HttpStatusCode.Unauthorized);
            using (var HeadRequest = new HttpRequestMessage(HttpMethod.Head, First.Url))
            using (var Head = await PublicHttp.SendAsync(HeadRequest))
                Check(Head.IsSuccessStatusCode && Head.Content.Headers.ContentLength == First.SizeBytes, "V2.1 picture HEAD works without the session token");
            foreach (var (Header, Value) in new[] { ("Origin", "http://127.0.0.1:32123"), ("Referer", "https://example.com/page"), ("Sec-Fetch-Site", "cross-site") })
            {
                using var Request = new HttpRequestMessage(HttpMethod.Get, First.Url);
                Request.Headers.TryAddWithoutValidation(Header, Value);
                using var Denied = await PublicHttp.SendAsync(Request);
                Check(Denied.StatusCode == HttpStatusCode.Forbidden, "V2.1 rejects foreign picture " + Header);
            }
            foreach (var (FileName, MimeType, Value) in new[]
            {
                ("spoof.png", "image/png", Convert.ToBase64String("GIF89a"u8.ToArray())),
                ("vector.svg", "image/svg+xml", Convert.ToBase64String(PngList)),
                ("../pixel.png", "image/png", Convert.ToBase64String(PngList)),
                ("invalid.png", "image/png", "***"),
                ("big.png", "image/png", Convert.ToBase64String(new byte[10 * 1024 * 1024 + 1]))
            })
            {
                var Rejected = await SendReviewJsonAsync(Http, HttpMethod.Post, uploadPath,
                    new { fileName = FileName, mimeType = MimeType, dataBase64 = Value }, HttpStatusCode.BadRequest);
                Check(Rejected.GetProperty("code").GetString()!.Length != 0, "V2.1 rejects invalid attachment " + FileName);
            }
            var CrossSeat = await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{siblingId}/messages",
                new { clientRequestId = "foreign", attachmentIds = new[] { First.AttachmentId } }, HttpStatusCode.BadRequest);
            Check(CrossSeat.GetProperty("code").GetString() == "invalid_attachment" && Store.FindReceipt(siblingId, "foreign") is null,
                "V2.1 rejects cross-seat attachment before receipt");
            await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = "too-many", attachmentIds = Enumerable.Repeat(First.AttachmentId, 9) }, HttpStatusCode.BadRequest);
            await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = "empty", prompt = " " }, HttpStatusCode.BadRequest);
            Provider.SupportsImages = false;
            await GetJsonAsync(Http, "api/v1/targets");
            var Unsupported = await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = "unsupported", attachmentIds = new[] { First.AttachmentId } }, HttpStatusCode.BadRequest);
            Check(Unsupported.GetProperty("code").GetString() == "images_not_supported" &&
                Store.FindReceipt(seatId, "unsupported") is null && Provider.SentList.Count == 0, "V2.1 unsupported target receives no send or receipt");
            Provider.SupportsImages = true;
            await GetJsonAsync(Http, "api/v1/targets");
            var Invalid = await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = "legacy-invalid", prompt = "无效组合", model = "GROK-4.7-MEDIUM", thinking = "ultra" }, HttpStatusCode.BadRequest);
            Check(Invalid.GetProperty("code").GetString() == "unsupported_model_thinking" && Store.FindReceipt(seatId, "legacy-invalid") is null,
                "V2.1 rejects an unsupported effort on a legacy model ID before receipt");
            await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = "image-only", attachmentIds = StoredList.Select(Item => Item.AttachmentId), model = "GROK-4.7-MEDIUM" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, seatId, "image-only");
            var Sent = Provider.LastRequest!;
            Check(Sent.Prompt.Length == 0 && Sent.Model == "grok-4.7" && Sent.Thinking == "medium" &&
                Sent.Attachments.Select(Item => Item.ToWire()).SequenceEqual(StoredList) &&
                Sent.Attachments.All(Item => File.Exists(Item.LocalPath)), "V2.1 image-only delivery preserves payload and normalizes legacy model");
            await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                new { clientRequestId = "with-text", prompt = "看图", attachmentIds = new[] { First.AttachmentId }, model = "gemini-4-neon-high" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, seatId, "with-text");
            Check(Provider.LastRequest is { Model: "gemini-4-neon", Thinking: "high", Prompt: "看图" } WithText &&
                WithText.Attachments.Single().AttachmentId == First.AttachmentId, "V2.1 text and images deliver together with Antigravity legacy alias");
            GroupImage = await UploadAsync(Http, groupCleanupId, "group.png", "image/png", PngList);
            WorkspaceImage = await UploadAsync(Http, workspaceCleanupId, "workspace.png", "image/png", PngList);
        }
        using var Reloaded = new WorkbenchSessionStore(dbPath);
        using var ReloadedProvider = new ReviewProvider(Root);
        using var Restarted = new WorkbenchGatewayServer(Reloaded, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [ReloadedProvider], () => new ManagerSettings());
        await Restarted.StartAsync(CancellationToken.None);
        using var ReloadHttp = ReviewHttp(Restarted);
        var History = await GetJsonAsync(ReloadHttp, $"api/v1/seats/{seatId}/history");
        var ImageItem = History.GetProperty("items").EnumerateArray().Single(Item =>
            Item.GetProperty("kind").GetString() == "userMessage" && Item.GetProperty("text").GetString() == "");
        Check(ImageItem.GetProperty("attachments").Deserialize<List<WorkbenchImageAttachment>>(WorkbenchWireJson.Options)!.SequenceEqual(StoredList) &&
            !ImageItem.GetRawText().Contains("localPath", StringComparison.OrdinalIgnoreCase), "V2.1 restarted history preserves attachments without local paths");
        using (var Ws = new ClientWebSocket())
        {
            await Ws.ConnectAsync(new($"ws://127.0.0.1:{Restarted.BaseUri.Port}/ws/v1?token={Restarted.SessionToken}"), CancellationToken.None);
            await SendWsAsync(Ws, new { type = "subscribe", seatId, afterSeq = 0 });
            var Snapshot = await ReadWsUntilAsync(Ws, Item => Item.GetProperty("type").GetString() == "seat.snapshot", TimeSpan.FromSeconds(5));
            Check(Snapshot.GetProperty("items").EnumerateArray().Any(Item => Item.TryGetProperty("attachments", out var Images) &&
                Images.GetArrayLength() == StoredList.Count && Images[0].GetProperty("attachmentId").GetString() == StoredList[0].AttachmentId),
                "V2.1 WebSocket reconnect snapshot restores images");
        }
        using (var Preview = await ReloadHttp.GetAsync(StoredList[0].Url))
            Check(Preview.IsSuccessStatusCode, "V2.1 preview survives a gateway restart");
        await DeleteAndCheckAsync($"api/v1/seats/{seatId}", seatId, StoredList);
        await DeleteAndCheckAsync($"api/v1/groups/{groupCleanupId}", groupCleanupId, [GroupImage]);
        await DeleteAndCheckAsync($"api/v1/workspaces/{workspaceId}", workspaceCleanupId, [WorkspaceImage]);

        async Task DeleteAndCheckAsync(string PathValue, string SeatId, List<WorkbenchImageAttachment> ImageList)
        {
            using var Deleted = await ReloadHttp.DeleteAsync(PathValue);
            Check(Deleted.StatusCode == HttpStatusCode.NoContent &&
                !Directory.EnumerateFiles(Path.Combine(folder, "attachments", SeatId)).Any(), "V2.1 delete removes attachment files for " + PathValue);
            foreach (var Image in ImageList)
            {
                using var Missing = await ReloadHttp.GetAsync(Image.Url);
                Check(Missing.StatusCode == HttpStatusCode.NotFound, "V2.1 delete revokes attachment metadata " + Image.FileName);
            }
        }

        static async Task<WorkbenchImageAttachment> UploadAsync(HttpClient Http, string SeatId, string FileName, string MimeType, byte[] DataList)
        {
            var Body = await SendReviewJsonAsync(Http, HttpMethod.Post, $"api/v1/seats/{SeatId}/attachments",
                new { fileName = FileName, mimeType = MimeType, dataBase64 = Convert.ToBase64String(DataList) }, HttpStatusCode.Created);
            if (Body.TryGetProperty("localPath", out _)) throw new InvalidDataException("Upload response leaked the local path");
            return Body.Deserialize<WorkbenchImageAttachment>(WorkbenchWireJson.Options)!;
        }
    }

    private static async Task TestV2ReviewAsync(string Root, Action<bool, string> Check)
    {
        await CheckClaudeCatalogFallbackAsync(Check);
        var State = new FormationStore(Path.Combine(Root, "v2-review-formation"));
        var Relay = new RelayStore(Path.Combine(Root, "v2-review-relay"));
        var Settings = new ManagerSettings { InstanceList = [new() { Id = "primary", Name = "测试主实例", HomePath = Root, IsPrimary = true }] };
        var Catalog = new ReviewCatalog(Root);
        string? activatedSession = null;
        var Formation = new FormationService(State, Settings, Catalog: Catalog, Activate: (Run, _, _) =>
        {
            activatedSession = Run.MemberList.Single(Member => Member.Role == eFormationRole.Coordinator).SessionId;
            return Task.CompletedTask;
        }, Conversations: new FormationLifecycleTests.Fake());
        string DatabasePath = Path.Combine(Root, "v2-review.sqlite");
        using var Store = new WorkbenchSessionStore(DatabasePath);
        var Now = DateTimeOffset.UtcNow;
        var Workspace = Store.SaveWorkspace(new("review-ws", "终审", Root, false, null, Now, Now));
        using var Provider = new ReviewProvider(Root) { SupportsPermissionMode = true };
        using (var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(), new WorkbenchTerminalService(),
            [Provider], () => Settings, Relay: Relay, Formations: State, Formation: Formation))
        {
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);
            var Bootstrap = await GetJsonAsync(Http, "api/v1/bootstrap");
            Check(Bootstrap.GetProperty("theme").GetString() == "dark", "V2 review theme default dark");
            var Target = Bootstrap.GetProperty("targets")[0];
            var Efforts = Target.GetProperty("modelThinkingDict");
            Check(Efforts.GetProperty("gpt-6.2-sol").EnumerateArray().Any(Value => Value.GetString() == "ultra") &&
                !Efforts.GetProperty("gpt-6-luna").EnumerateArray().Any(Value => Value.GetString() == "ultra"), "V2 review wire keeps efforts separated by model");
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences/theme", new { theme = "invalid" }, HttpStatusCode.BadRequest);
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences/theme", new { theme = "light" }, HttpStatusCode.OK);
            Check((await GetJsonAsync(Http, "api/v1/bootstrap")).GetProperty("theme").GetString() == "light", "V2 review bootstrap returns saved theme");

            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { defaultPermissionMode = "ask" }, HttpStatusCode.OK);
            var Created = await PostJsonAsync(Http, "api/v1/formations", new { workspaceId = Workspace.Id, theme = "统筹同步" });
            string runId = Created.GetProperty("formation").GetProperty("runId").GetString()!;
            string groupId = Created.GetProperty("group").GetProperty("id").GetString()!;
            var Seat = Store.ListSeats(groupId).Single(Member => Member.Owner == eWorkbenchSeatOwner.Workbench);
            Check(Store.ListSeats(groupId).All(Member => Member.PermissionMode == eWorkbenchPermissionMode.Ask),
                "V3 review new formation seats capture the default permission at creation");
            string MessagePath = $"api/v1/seats/{Seat.Id}/messages";
            string GroupPath = $"api/v1/groups/{groupId}";
            string ActionPath = $"api/v1/formations/{runId}/action";
            string AttachPath = $"api/v1/formations/{runId}/attach";
            string MemberId = Seat.FormationMemberId!;
            Check(State.Get(runId).MemberList.Single(Member => Member.Id == MemberId).SessionId.Length == 0, "V2 review create remains lazy");
            foreach (var (RequestId, Model) in new[] { ("invalid", "gpt-6-luna"), ("invalid-case", "GPT-6-LUNA"), ("invalid-unknown", "oov-model") })
            {
                var Invalid = await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath,
                    new { clientRequestId = RequestId, prompt = "无效组合", model = Model, thinking = "ultra" }, HttpStatusCode.BadRequest);
                Check(Invalid.GetProperty("code").GetString() == "unsupported_model_thinking" && Store.FindReceipt(Seat.Id, RequestId) is null &&
                    Provider.CreateCount == 0 && Provider.SentList.Count == 0, "V2 review rejects invalid effort before receipt or provider send " + Model);
            }
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath,
                new { clientRequestId = "first", prompt = "合法组合", model = "gpt-6.2-sol", thinking = "ultra" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, Seat.Id, "first");
            string createdId = Store.FindSeat(Seat.Id)!.ExternalSessionId!;
            Check(Provider.CreateCount == 1 && Provider.SentList.Single() == (createdId, "gpt-6.2-sol", "ultra") &&
                State.Get(runId).MemberList.Single(Member => Member.Id == MemberId).SessionId == createdId, "V2 review first send binds exact provider ID in both stores");
            await Formation.ExecuteAsync("activate", JsonSerializer.SerializeToElement(new { run_id = runId, operation_id = "review-act" }), FormationCaller.Operator(), CancellationToken.None);
            Check(activatedSession == createdId && Catalog.CreateCount == 0, "V2 review native activation reuses workbench session");
            await SendReviewJsonAsync(Http, HttpMethod.Patch, $"api/v1/seats/{Seat.Id}", new { title = "改名统筹席" }, HttpStatusCode.OK);
            await PostJsonAsync(Http, MessagePath, new { clientRequestId = "same-binding-title", prompt = "重发后标题不变" });
            await WaitReviewCompletedAsync(Store, Seat.Id, "same-binding-title");
            var SameBinding = await PostJsonAsync(Http, AttachPath, new { workspaceId = Workspace.Id });
            Check(Store.FindSeat(Seat.Id)?.Title == "改名统筹席" && SameBinding.GetProperty("seats").EnumerateArray()
                .Single(Item => Item.GetProperty("id").GetString() == Seat.Id).GetProperty("title").GetString() == "改名统筹席",
                "V3 review keeps custom formation title after a send and a same-binding attach");

            Store.SaveDeliveryUnknownLock(new(eWorkbenchProviderKind.Codex, "primary", createdId, "unknown-old", Seat.Id, "需核对旧会话", Now));
            Store.SaveReceipt(new("unknown-old", Seat.Id, null, eWorkbenchCommandState.DeliveryUnknown, "需核对旧会话", 500, Now));
            await BindNativeAsync("review-native-2");
            await PostJsonAsync(Http, MessagePath, new { clientRequestId = "second", prompt = "走新绑定" });
            await WaitReviewCompletedAsync(Store, Seat.Id, "second");
            Check(Provider.SentList.Last().SessionId == "review-native-2" && Store.FindSeat(Seat.Id)!.ExternalSessionId == "review-native-2" &&
                Store.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", createdId) is not null &&
                Store.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", "review-native-2") is null,
                "V2 review sends to native rebind and keeps old uncertainty on original native ID");
            Check(Store.ListItems(Seat.Id).Any(Item => Item.Text == "history:review-native-2") && !Store.ListItems(Seat.Id).Any(Item => Item.Text == "合法组合") &&
                Store.ListEventsAfter(Seat.Id, 0).Any(Event => Event.EventType == WorkbenchEventTypes.Snapshot), "V2 review rebind publishes replacement transcript snapshot");

            await PostJsonAsync(Http, MessagePath, new { clientRequestId = "valid-case", prompt = "合法大小写变体", model = "GPT-6-LUNA", thinking = "max" });
            await WaitReviewCompletedAsync(Store, Seat.Id, "valid-case");
            Check(Provider.SentList.Last() == ("review-native-2", "gpt-6-luna", "max"), "V2 review sends canonical model ID for valid case variant");
            await PostJsonAsync(Http, MessagePath, new { clientRequestId = "clear-thinking", prompt = "清空档位", model = "GPT-6-LUNA", thinking = "" });
            await WaitReviewCompletedAsync(Store, Seat.Id, "clear-thinking");
            Check(Provider.SentList.Last() == ("review-native-2", "gpt-6-luna", ""), "V2 review allows clearing effort with canonical model ID");

            await BindNativeAsync("review-native-3");
            var Reattached = await PostJsonAsync(Http, AttachPath, new { workspaceId = Workspace.Id });
            var Remapped = Reattached.GetProperty("seats").EnumerateArray().Single(Item => Item.GetProperty("id").GetString() == Seat.Id);
            Check(Remapped.GetProperty("externalSessionId").GetString() == "review-native-3" && Store.ListItems(Seat.Id).Single().Text == "history:review-native-3",
                "V2 review repeated attach refreshes same seat with new history");
            var Existing = State.Create(new()
            {
                Theme = "外部已有历史", SetupOnly = true, MemberList =
                [new() { Role = eFormationRole.Coordinator, InstanceId = "primary", SessionId = "review-original", Model = "gpt-6-luna", Effort = "max" },
                    new() { Role = eFormationRole.Executor, InstanceId = "primary" }]
            });
            var Opened = await PostJsonAsync(Http, $"api/v1/formations/{Existing.Id}/attach", new { workspaceId = Workspace.Id });
            var ExistingSeat = Opened.GetProperty("seats").EnumerateArray().Single(Item => Item.GetProperty("owner").GetString() == "workbench");
            string existingSeatId = ExistingSeat.GetProperty("id").GetString()!;
            Check(ExistingSeat.GetProperty("model").GetString() == "gpt-6-luna" && ExistingSeat.GetProperty("thinking").GetString() == "max" &&
                Store.ListItems(existingSeatId).Single().Text == "history:review-original", "V2 review first attach imports existing native history and preferences");

            await SendReviewJsonAsync(Http, HttpMethod.Patch, GroupPath, new { archived = true }, HttpStatusCode.OK);
            Check(State.Get(runId).Archived && Store.FindGroup(groupId)!.Archived, "V2 review PATCH archives native and local together");
            await SendReviewJsonAsync(Http, HttpMethod.Post, AttachPath, new { workspaceId = Workspace.Id }, HttpStatusCode.Conflict);
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath, new { clientRequestId = "archived", prompt = "拒绝" }, HttpStatusCode.Conflict);
            await PostJsonAsync(Http, ActionPath, new { action = "unarchive" });
            Check(!State.Get(runId).Archived && !Store.FindGroup(groupId)!.Archived, "V2 review action unarchive syncs PATCH archive");
            await PostJsonAsync(Http, ActionPath, new { action = "archive" });
            await SendReviewJsonAsync(Http, HttpMethod.Patch, GroupPath, new { archived = false }, HttpStatusCode.OK);
            Check(!State.Get(runId).Archived && !Store.FindGroup(groupId)!.Archived, "V2 review PATCH unarchive runs native lifecycle after action archive");
            Store.SaveGroup(Store.FindGroup(groupId)! with { Archived = true });
            await PostJsonAsync(Http, AttachPath, new { workspaceId = Workspace.Id });
            Check(!Store.FindGroup(groupId)!.Archived, "V2 review attach repairs stale local archive flag");
            var Plan = (FormationLifecyclePlan)await Formation.ExecuteAsync("lifecycle-preview", JsonSerializer.SerializeToElement(new { run_id = runId, action = "archive" }), FormationCaller.Operator(), CancellationToken.None);
            await Formation.ExecuteAsync("archive", JsonSerializer.SerializeToElement(new { run_id = runId, operation_id = "review-external-archive", plan_token = Plan.Token }), FormationCaller.Operator(), CancellationToken.None);
            Check(!Store.FindGroup(groupId)!.Archived && State.Get(runId).Archived, "V2 review fixture native archived with stale local group");
            int previousSendCount = Provider.SentList.Count;
            await SendReviewJsonAsync(Http, HttpMethod.Post, MessagePath, new { clientRequestId = "native-archived", prompt = "拒绝" }, HttpStatusCode.Conflict);
            Check(Provider.SentList.Count == previousSendCount && Store.FindReceipt(Seat.Id, "native-archived") is null, "V2 review native archive independently blocks enqueue");
            await SendReviewJsonAsync(Http, HttpMethod.Patch, GroupPath, new { archived = false }, HttpStatusCode.OK);
            Check(!State.Get(runId).Archived, "V2 review PATCH can repair native archive even when local flag already false");

            Relay.Save(new() { Id = "review-old-running", RequestKey = "review-old-running", State = eRelayState.Running, Title = "较早的运行任务" });
            for (int i = 0; i < 66; i++)
                Relay.Save(new() { Id = "review-attention-" + i, RequestKey = "review-attention-" + i, State = eRelayState.Returned, Outcome = "failed" });
            Relay.Save(new() { Id = "review-blocked", RequestKey = "review-blocked", State = eRelayState.Running, ProgressStage = "blocked", Title = "阻塞任务",
                Channel = new() { WorkerInstance = Settings.InstanceList[0], WorkerThreadId = "review-original" } });
            Store.SaveDeliveryUnknownLock(new(eWorkbenchProviderKind.Codex, "primary", "review-original", "unknown-remounted", "deleted-source", "核对重挂会话", Now));
            var Activity = (await GetJsonAsync(Http, "api/v1/activity")).GetProperty("items");
            var Blocked = Activity.EnumerateArray().Single(Item => Item.GetProperty("id").GetString() == "relay:review-blocked");
            Check(Blocked.GetProperty("state").GetString() == "attention" && Blocked.GetProperty("seatId").GetString() == existingSeatId &&
                Blocked.GetProperty("workspaceId").GetString() == Workspace.Id, "V2 review blocked relay maps to linked seat and workspace");
            Check(Activity.EnumerateArray().Any(Item => Item.GetProperty("id").GetString() == "relay:review-old-running" && Item.GetProperty("state").GetString() == "running"),
                "V2 review older running relay is retained beyond attention limit");
            Check(Activity.EnumerateArray().Any(Item => Item.GetProperty("id").GetString() == "seat-unknown:" + existingSeatId &&
                Item.GetProperty("seatId").GetString() == existingSeatId), "V2 review unknown lock from deleted seat maps to the remounted seat");

            Task<object> BindNativeAsync(string SessionId) => Formation.ExecuteAsync("member",
                JsonSerializer.SerializeToElement(new { run_id = runId, member_id = MemberId, mode = "bind", session_id = SessionId, operation_id = "bind-" + SessionId }),
                FormationCaller.Operator(), CancellationToken.None);
        }

        using var ReopenedStore = new WorkbenchSessionStore(DatabasePath);
        using var Reopened = new WorkbenchGatewayServer(ReopenedStore, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(), [], () => Settings);
        await Reopened.StartAsync(CancellationToken.None);
        using var RestartedHttp = ReviewHttp(Reopened);
        Check((await GetJsonAsync(RestartedHttp, "api/v1/bootstrap")).GetProperty("theme").GetString() == "light", "V2 review theme survives a new gateway and store");
    }

    private static async Task CheckClaudeCatalogFallbackAsync(Action<bool, string> Check)
    {
        using var Transport = new ClaudeCatalogFailure();
        using var Http = new HttpClient(Transport);
        using var Provider = new ClaudeWorkbenchProvider(Http, static () =>
        {
            var Info = new ProcessStartInfo();
            Info.Environment["ANTHROPIC_BASE_URL"] = "http://127.0.0.1:1";
            Info.Environment["ANTHROPIC_AUTH_TOKEN"] = "fixture";
            return Info;
        });
        var Target = (await Provider.ProbeTargetsAsync(new ManagerSettings(), CancellationToken.None)).Single();
        Check(Transport.RequestCount == 1 && Target.Availability == eWorkbenchAvailability.Ready && Target.StatusDetail.Contains("HTTP 503", StringComparison.Ordinal) &&
            Target.ModelList.Contains(Target.DefaultModel, StringComparer.Ordinal), "V2 review Claude HTTP 503 uses local model fallback");
        Check(Target.ThinkingList.Count == 0 && (Target.ModelThinkingDict is null || Target.ModelThinkingDict.Values.All(Efforts => Efforts.Count == 0)) &&
            Target.DefaultThinking is null && !Target.Capabilities.SupportsThinking, "V2 review Claude model directory fallback reports automatic effort only");

        Transport.StatusCode = HttpStatusCode.Unauthorized;
        var Unauthorized = (await Provider.ProbeTargetsAsync(new ManagerSettings(), CancellationToken.None)).Single();
        Check(Transport.RequestCount == 2 && Unauthorized.Availability == eWorkbenchAvailability.NeedsLogin &&
            Unauthorized.StatusDetail.Contains("HTTP 401", StringComparison.Ordinal) && Unauthorized.StatusDetail.Contains("CC Switch", StringComparison.Ordinal),
            "V2 review Claude HTTP 401 asks for updated gateway credentials");
        Check(!Unauthorized.Capabilities.SupportsModelSelection && !Unauthorized.Capabilities.SupportsApprovals &&
            Unauthorized.Capabilities.SupportsLaunchDesktop, "V2 review Claude authorization failure leaves the desktop entry accessible");
    }

    private sealed class ClaudeCatalogFailure : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.ServiceUnavailable;
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Cancellation)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(StatusCode));
        }
    }

    private static HttpClient ReviewHttp(WorkbenchGatewayServer Gateway)
    {
        var Http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        Http.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, Gateway.SessionToken);
        return Http;
    }

    private static async Task<JsonElement> SendReviewJsonAsync(HttpClient Http, HttpMethod Method, string PathValue, object Value, HttpStatusCode Expected)
    {
        using var Request = new HttpRequestMessage(Method, PathValue) { Content = new StringContent(JsonSerializer.Serialize(Value), Encoding.UTF8, "application/json") };
        using var Response = await Http.SendAsync(Request);
        string Body = await Response.Content.ReadAsStringAsync();
        if (Response.StatusCode != Expected) throw new InvalidOperationException($"{Method} {PathValue} expected {Expected}, got {Response.StatusCode}: {Body}");
        using var Document = JsonDocument.Parse(Body);
        return Document.RootElement.Clone();
    }

    private static async Task WaitReviewCompletedAsync(WorkbenchSessionStore Store, string SeatId, string RequestId)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var Receipt = Store.FindReceipt(SeatId, RequestId);
            if (Receipt?.State is eWorkbenchCommandState.Failed or eWorkbenchCommandState.Cancelled or eWorkbenchCommandState.DeliveryUnknown)
                throw new InvalidOperationException("V2 review send failed " + Receipt.ErrorMessage);
            var Seat = Store.FindSeat(SeatId)!;
            if (Receipt?.State == eWorkbenchCommandState.Completed && !Seat.Running &&
                !WorkbenchLeaseRegistry.IsHeldByWorkbench(Seat.InstanceId, Seat.ExternalSessionId!)) return;
            await Task.Delay(25, Deadline.Token);
        }
    }

    private sealed class ReviewCatalog(string Root) : IAgentCatalog
    {
        public int CreateCount { get; private set; }
        public bool ProjectRegistered { get; set; } = true;
        public Task<List<AgentProject>> ProjectsAsync(InstanceProfile Instance, CancellationToken Cancellation) =>
            Task.FromResult<List<AgentProject>>(ProjectRegistered ? [new("fixture", "Fixture", Root, false)] : []);
        public List<AgentSession> Sessions(InstanceProfile Instance, AgentProject? Project, string? Selector, int Offset) => [];
        public AgentSession Session(InstanceProfile Instance, string Id) => new(Id, Id, "", Root);
        public Task RequireIdleAsync(InstanceProfile Instance, string ThreadId, CancellationToken Cancellation) => Task.CompletedTask;
        public Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, CancellationToken Cancellation)
        {
            CreateCount++;
            throw new InvalidOperationException("原生编队不应重复创建统筹");
        }
    }

    private sealed class ReviewProvider(string Root, eWorkbenchProviderKind ProviderKind = eWorkbenchProviderKind.Codex,
        string InstanceId = "primary") : IWorkbenchProvider, IWorkbenchFormationModelResolver
    {
        public eWorkbenchProviderKind Kind => ProviderKind;
        public List<(string? Id, eWorkbenchSessionAction Action)> SessionActionList { get; } = [];
        public Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
        {
            SessionActionList.Add((Seat.ExternalSessionId, Action));
            return Task.CompletedTask;
        }
        public int CreateCount { get; private set; }
        public List<(string SessionId, string Model, string Thinking)> SentList { get; } = [];
        public bool SupportsImages { get; set; }
        public bool SupportsPermissionMode { get; set; }
        public bool RejectRename { get; set; }
        public bool HideTarget { get; set; }
        public bool SupportsEagerSessionCreation => MaterializeSession is not null;
        public Func<string, WorkbenchExternalSession?>? MaterializeSession { get; set; }
        public List<(string SessionId, string Title)> RenamedList { get; } = [];
        private int probeCount;
        public int ProbeCount => Volatile.Read(ref probeCount);
        public string TargetDetail { get; set; } = "";
        public Func<CancellationToken, Task>? BeforeProbe { get; set; }
        public Func<CancellationToken, Task>? BeforeTurnCompletion { get; set; }
        public Func<WorkbenchSendRequest, string?>? ReplyText { get; set; }
        public List<(WorkbenchToolDetail Tool, eWorkbenchItemStatus Status)> ToolEventList { get; } = [];
        public eWorkbenchCommandState CompletionState { get; set; } = eWorkbenchCommandState.Completed;
        public Func<WorkbenchSendRequest, WorkbenchAttachmentValidationError?>? ImageValidator { get; set; }
        public Func<string, string, string?>? FormationModelResolver { get; set; }
        public List<WorkbenchTranscriptItem>? ImportedItemList { get; set; }
        public List<WorkbenchExternalSession>? ExternalSessionList { get; set; }
        public WorkbenchSendRequest? LastRequest { get; private set; }

        public async Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
        {
            Interlocked.Increment(ref probeCount);
            if (BeforeProbe is { } Probe) await Probe(Cancellation);
            if (HideTarget) return [];
            return [new(Kind == eWorkbenchProviderKind.Codex ? "codex:" + InstanceId : InstanceId, Kind, InstanceId, "V2 review", "C", "#777777", eWorkbenchAvailability.Ready, TargetDetail, "gpt-6.2-sol",
                ["gpt-6.2-sol", "gpt-6-luna", "grok-4.7", "gemini-4-neon"], ["medium", "high", "max", "ultra"],
                new(eWorkbenchStreamMode.Delta, false, false, false, true, true, true, "fixture", false, SupportsImages, SupportsPermissionMode),
                ModelThinkingDict: new()
                {
                    ["gpt-6.2-sol"] = ["high", "ultra"], ["gpt-6-luna"] = ["high", "max"],
                    ["grok-4.7"] = ["medium"], ["gemini-4-neon"] = ["high"]
                },
                ModelAliasDict: new(StringComparer.OrdinalIgnoreCase) { ["grok-4.7-medium"] = new("grok-4.7", "medium"),
                    ["gemini-4-neon-high"] = new("gemini-4-neon", "high") })];
        }

        public Task<WorkbenchAttachmentValidationError?> ValidateAttachmentsAsync(ManagerSettings Settings, WorkbenchSeatSession Seat,
            WorkbenchSendRequest Request, CancellationToken Cancellation) => Task.FromResult(ImageValidator?.Invoke(Request));

        public Task RenameSessionAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string Title, CancellationToken Cancellation)
        {
            if (RejectRename) throw new InvalidOperationException("原生标题同步失败");
            RenamedList.Add((Seat.ExternalSessionId!, Title));
            return Task.CompletedTask;
        }

        public Task<string?> ResolveFormationModelAsync(ManagerSettings Settings, string InstanceId, string Model,
            string Effort, CancellationToken Cancellation) => Task.FromResult(FormationModelResolver?.Invoke(Model, Effort));

        public Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation) =>
            Task.FromResult(ExternalSessionList ?? new[] { "review-created", "review-native-2", "review-native-3", "review-original" }
                .Select(Id => new WorkbenchExternalSession(Id, Id, Root, false, DateTimeOffset.UtcNow)).ToList());

        public Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
        {
            CreateCount++;
            return Task.FromResult(new WorkbenchExternalSession("review-created", Title, Root, false, DateTimeOffset.UtcNow));
        }

        public Task<WorkbenchExternalSession?> MaterializeSessionAsync(ManagerSettings Settings, string InstanceId, string Title, string Cwd,
            string Model, string Thinking, CancellationToken Cancellation) => Task.FromResult(MaterializeSession?.Invoke(Title));

        public Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation) => Task.FromResult<List<WorkbenchTranscriptItem>>(ImportedItemList ??
        [
            new("native-item", Seat.Id, "native-turn", eWorkbenchItemKind.AssistantMessage, eWorkbenchItemStatus.Completed, "history:" + Seat.ExternalSessionId, null, null, 0, DateTimeOffset.UtcNow)
        ]);

        public async Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request, Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
        {
            LastRequest = Request;
            SentList.Add((Seat.ExternalSessionId!, Request.Model, Request.Thinking));
            string TurnId = "native-" + Request.ClientRequestId;
            await OnEvent(new(TurnId, "", WorkbenchEventTypes.TurnStarted, new { }));
            if (BeforeTurnCompletion is { } Complete) await Complete(Cancellation);
            foreach (var (Tool, eStatus) in ToolEventList)
            {
                var Item = new WorkbenchTranscriptItem(Tool.CallId, Seat.Id, TurnId, eWorkbenchItemKind.ToolCall,
                    eStatus, Tool.Name, Tool, null, 0, DateTimeOffset.UtcNow);
                await OnEvent(new(TurnId, Item.ItemId, WorkbenchEventTypes.ToolUpdate, Item));
            }
            if (ReplyText?.Invoke(Request) is { } reply)
            {
                string itemId = "reply-" + Request.ClientRequestId;
                await OnEvent(new(TurnId, itemId, WorkbenchEventTypes.ItemUpsert, new WorkbenchTranscriptItem(itemId, Seat.Id, TurnId,
                    eWorkbenchItemKind.AssistantMessage, eWorkbenchItemStatus.Completed, reply, null, null, 0, DateTimeOffset.UtcNow)));
            }
            return new(Request.ClientRequestId, Seat.Id, TurnId, CompletionState, "", 0, DateTimeOffset.UtcNow);
        }

        public Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation) => Task.CompletedTask;
        public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId, eWorkbenchApprovalDecision Decision, CancellationToken Cancellation) => Task.CompletedTask;
        public Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation)
        {
            TargetDetail = "launched";
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    #endregion

    private static async Task TestV2GatewayAsync(string Root, Action<bool, string> Check)
    {
        var Now = DateTimeOffset.UtcNow;
        string FormationRoot = Path.Combine(Root, "v2-formations");
        var Formations = new FormationStore(FormationRoot);
        var Relay = new RelayStore(Path.Combine(Root, "v2-relay"));
        var Settings = new ManagerSettings { InstanceList = [new() { Id = "primary", Name = "测试主实例", HomePath = Root, IsPrimary = true }] };
        int activationCount = 0;
        var Formation = new FormationService(Formations, Settings, Catalog: new ReviewCatalog(Root), Conversations: new FormationLifecycleTests.Fake(),
            Activate: (Run, Prompt, _) =>
            {
                Check(Run.MemberList.Single(Member => Member.Role == eFormationRole.Coordinator).SessionId == "v2-coordinator" &&
                    Prompt.Contains("等待用户在本会话提出任务"), "V2 activation sends setup instructions to the bound coordinator");
                activationCount++;
                return Task.CompletedTask;
            });
        var Template = Formations.SaveTemplate(new()
        {
            Name = "编队模板", MaxParallel = 2, MemberList =
            [new() { Role = eFormationRole.Coordinator, InstanceId = "primary" }, new() { Role = eFormationRole.Executor, InstanceId = "cursor" }]
        });
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "v2.sqlite"));
        var Workspace = Store.SaveWorkspace(new("v2-workspace", "V2", Root, false, null, Now, Now));
        Func<CancellationToken, Task<string?>>? Picker = null;
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(), new WorkbenchTerminalService(),
            [], () => Settings, Relay: Relay, Formations: Formations, Formation: Formation, GetFolderPicker: () => Picker);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway.BaseUri };
        foreach (string Name in new[] { "codex", "claude", "deepseek", "gemini", "grok", "app" })
        {
            using var Response = await Http.GetAsync("avatars/" + Name + ".png");
            byte[] ByteList = await Response.Content.ReadAsByteArrayAsync();
            Check(Response.StatusCode == HttpStatusCode.OK && Response.Content.Headers.ContentType?.MediaType == "image/png" &&
                Response.Headers.CacheControl?.MaxAge > TimeSpan.Zero && ByteList.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                "V2 anonymous cached embedded PNG " + Name);
        }
        using (var UnknownAvatar = await Http.GetAsync("avatars/unknown.png"))
            Check(UnknownAvatar.StatusCode == HttpStatusCode.NotFound, "V2 unlisted avatar rejected");

        Http.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, Gateway.SessionToken);
        var Unsupported = await PostJsonAsync(Http, "api/v1/workspaces/pick-folder", new { });
        Check(!Unsupported.GetProperty("supported").GetBoolean() && !Unsupported.GetProperty("cancelled").GetBoolean(), "V2 unsupported picker");
        Picker = _ => Task.FromResult<string?>(null);
        var Cancelled = await PostJsonAsync(Http, "api/v1/workspaces/pick-folder", new { });
        Check(Cancelled.GetProperty("supported").GetBoolean() && Cancelled.GetProperty("cancelled").GetBoolean(), "V2 picker cancelled");
        Picker = _ => Task.FromResult<string?>(Root + Path.DirectorySeparatorChar);
        var Selected = await PostJsonAsync(Http, "api/v1/workspaces/pick-folder", new { });
        Check(Selected.GetProperty("supported").GetBoolean() && !Selected.GetProperty("cancelled").GetBoolean() &&
            Selected.GetProperty("path").GetString() == Root, "V2 picker selected normalized path");

        var InitialList = await GetJsonAsync(Http, "api/v1/formations");
        Check(InitialList.GetProperty("runs").GetArrayLength() == 0 && InitialList.GetProperty("presets").GetArrayLength() == 2 &&
            InitialList.GetProperty("templates")[0].GetProperty("id").GetString() == Template.Id, "V2 list exposes templates and presets");
        using var Content = new StringContent(JsonSerializer.Serialize(new { workspaceId = Workspace.Id, theme = "V2 编队", templateId = Template.Id }), Encoding.UTF8, "application/json");
        using var Created = await Http.PostAsync("api/v1/formations", Content);
        string createdBody = await Created.Content.ReadAsStringAsync();
        Check(Created.StatusCode == HttpStatusCode.Created, "V2 formation created: " + createdBody);
        using var CreatedDocument = JsonDocument.Parse(createdBody);
        var Creation = CreatedDocument.RootElement;
        var CreatedFormation = Creation.GetProperty("formation");
        string runId = CreatedFormation.GetProperty("runId").GetString()!;
        string groupId = Creation.GetProperty("group").GetProperty("id").GetString()!;
        string[] SeatIdList = Creation.GetProperty("seats").EnumerateArray().Select(Seat => Seat.GetProperty("id").GetString()!).ToArray();
        Check(CreatedFormation.GetProperty("setupOnly").GetBoolean() && CreatedFormation.GetProperty("state").GetString() == "active" &&
            Creation.GetProperty("group").GetProperty("kind").GetString() == "formation", "V2 real setup-only run and camelCase wire enums");
        Check(Creation.GetProperty("seats")[0].GetProperty("owner").GetString() == "workbench" &&
            Creation.GetProperty("seats")[1].GetProperty("owner").GetString() == "formation", "V2 coordinator can speak while workers remain formation-owned");
        var SavedRun = Formations.Get(runId);
        Check(SavedRun.MemberList[0].Project == Root && SavedRun.MemberList[1].Cwd == Root && SavedRun.MaxParallel == 2,
            "V2 template settings and provider-specific workspace mapping persisted");

        var Attach = await PostJsonAsync(Http, $"api/v1/formations/{runId}/attach", new { workspaceId = Workspace.Id });
        Check(Attach.GetProperty("group").GetProperty("id").GetString() == groupId && Attach.GetProperty("seats").EnumerateArray()
            .Select(Seat => Seat.GetProperty("id").GetString()!).SequenceEqual(SeatIdList), "V2 existing link attaches idempotently");
        var Paused = await PostJsonAsync(Http, $"api/v1/formations/{runId}/action", new { action = "pause" });
        Check(Paused.GetProperty("state").GetString() == "paused" && Formations.Get(runId).State == eFormationState.Paused, "V2 pause forwards to FormationService");
        var Resumed = await PostJsonAsync(Http, $"api/v1/formations/{runId}/action", new { action = "resume" });
        Check(Resumed.GetProperty("state").GetString() == "active", "V2 resume forwards to FormationService");
        await Formation.ExecuteAsync("member", JsonSerializer.SerializeToElement(new
        {
            run_id = runId, member_id = SavedRun.MemberList[0].Id, mode = "bind", session_id = "v2-coordinator", operation_id = "v2-bind-coordinator"
        }), FormationCaller.Operator(), CancellationToken.None);
        var Activated = await PostJsonAsync(Http, $"api/v1/formations/{runId}/action", new { action = "activate" });
        await PostJsonAsync(Http, $"api/v1/formations/{runId}/action", new { action = "activate" });
        Check(Activated.GetProperty("activationState").GetString() == "delivered" && activationCount == 1 &&
            Formations.Get(runId).SetupOnly, "V2 activation delivered once and setup-only formation still awaits requirements");
        var Archived = await PostJsonAsync(Http, $"api/v1/formations/{runId}/action", new { action = "archive" });
        Check(Archived.GetProperty("archived").GetBoolean() && Store.FindGroup(groupId)!.Archived, "V2 archive updates formation and linked group");

        var ActivityRun = Formations.Create(new() { Theme = "活动夹具", SetupOnly = true, MemberList = FormationPresets.Members("basic", "primary") });
        var NewAttachment = await PostJsonAsync(Http, $"api/v1/formations/{ActivityRun.Id}/attach", new { workspaceId = Workspace.Id });
        var RunList = (await GetJsonAsync(Http, "api/v1/formations")).GetProperty("runs");
        Check(RunList.GetArrayLength() == 1 && RunList[0].GetProperty("groupId").GetString() == NewAttachment.GetProperty("group").GetProperty("id").GetString(),
            "V2 existing run linked and archived run excluded from listing");

        var SeatGroup = Store.SaveGroup(new("v2-activity", Workspace.Id, eWorkbenchGroupKind.Single, "活动", null, false, Now, Now));
        var Running = Store.SaveSeat(new("v2-running", SeatGroup.Id, Workspace.Id, eWorkbenchProviderKind.Codex, "primary", null, "运行席位", "", "", eWorkbenchSeatOwner.Workbench, null, true, 0, Now, Now));
        var Unknown = Store.SaveSeat(Running with { Id = "v2-unknown", Title = "待核对席位", Running = false });
        Store.SaveReceipt(new("v2-request", Unknown.Id, null, eWorkbenchCommandState.DeliveryUnknown, "待核对状态", 1, Now));
        var RelayItem = new RelayTask { Id = "v2-relay-child", RequestKey = "v2-child-key", ParentTaskId = "parent", Title = "联调子代理", State = eRelayState.Running,
            Channel = new RelayChannel { WorkerInstance = new() { Id = "cursor", Name = "Cursor" }, WorkerThreadId = "worker" } };
        Relay.Save(RelayItem);
        var UnlinkedRelay = new RelayTask { Id = "v2-relay-before-link", RequestKey = "primary/controller/attempt-before-link", Title = "编队联调", State = eRelayState.Running,
            Channel = JsonSerializer.Deserialize<RelayChannel>(JsonSerializer.SerializeToElement(new { FormationRunId = ActivityRun.Id }))! };
        Relay.Save(UnlinkedRelay);
        ActivityRun.TaskList.Add(new() { Id = "v2-activity-task", Title = "编队任务", AttemptList =
        [
            new() { Id = "dedup", MemberId = ActivityRun.MemberList[1].Id, State = eFormationAttemptState.Running, RelayId = RelayItem.Id },
            new() { Id = "dedup-before-link", MemberId = ActivityRun.MemberList[1].Id, State = eFormationAttemptState.Running,
                ControllerInstanceId = "primary", ControllerSessionId = "controller", RequestId = "attempt-before-link" },
            new() { Id = "standalone", MemberId = ActivityRun.MemberList[1].Id, State = eFormationAttemptState.Running, InstanceId = "primary" }
        ] });
        SettingsStore.AtomicWrite(Path.Combine(FormationRoot, "formations.json"), JsonSerializer.SerializeToUtf8Bytes(new { RunList = new[] { ActivityRun, Formations.Get(runId) } }));
        var Snapshot = await GetJsonAsync(Http, "api/v1/activity");
        var ActivityList = Snapshot.GetProperty("items").EnumerateArray().ToList();
        Check(Snapshot.GetProperty("runningSeatCount").GetInt32() == 1 && Snapshot.GetProperty("runningSubagentCount").GetInt32() == 3 &&
            Snapshot.GetProperty("attentionCount").GetInt32() == 1 && Snapshot.GetProperty("activeFormationCount").GetInt32() == 1 && ActivityList.Count == 5,
            "V2 activity counts running seats, attention, relay children and deduplicated formation attempts");
        Check(ActivityList.Any(Item => Item.GetProperty("id").GetString() == "relay:" + RelayItem.Id) &&
            ActivityList.Any(Item => Item.GetProperty("id").GetString()!.EndsWith(":standalone", StringComparison.Ordinal)) &&
            ActivityList.All(Item => !Item.GetProperty("id").GetString()!.Contains(":dedup", StringComparison.Ordinal)), "V2 activity deduplicates both linked and not-yet-linked attempts");

        using var UnsupportedStore = new WorkbenchSessionStore(Path.Combine(Root, "v2-no-formation.sqlite"));
        using var UnsupportedGateway = new WorkbenchGatewayServer(UnsupportedStore, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [], () => Settings);
        await UnsupportedGateway.StartAsync(CancellationToken.None);
        using var UnsupportedHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = UnsupportedGateway.BaseUri };
        UnsupportedHttp.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, UnsupportedGateway.SessionToken);
        using var Request = new StringContent("{}", Encoding.UTF8, "application/json");
        using var Unavailable = await UnsupportedHttp.PostAsync("api/v1/formations", Request);
        Check(Unavailable.StatusCode == HttpStatusCode.ServiceUnavailable && (await Unavailable.Content.ReadAsStringAsync()).Contains("formation_unavailable"),
            "V2 create without formation service reports 503");
    }

    private static void TestStore(string Root, Action<bool, string> Check)
    {
        string dbPath = Path.Combine(Root, "store.sqlite");
        using var Store = new WorkbenchSessionStore(dbPath);
        var Now = DateTimeOffset.UtcNow;
        var Workspace = Store.SaveWorkspace(new("ws-1", "Demo", Root, false, null, Now, Now));
        Check(Store.FindWorkspace("ws-1")?.Name == "Demo", "workspace persisted");

        var Group = Store.SaveGroup(new("grp-1", Workspace.Id, eWorkbenchGroupKind.Single, "单会话", null, false, Now, Now));
        Check(Store.ListGroups(Workspace.Id).Count == 1, "group persisted");

        var Seat = Store.SaveSeat(new("seat-1", Group.Id, Workspace.Id, eWorkbenchProviderKind.Codex, "primary", "ext-1", "主席位", "gpt-6.2-sol", "high", eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        Check(Store.FindSeat("seat-1")?.ExternalSessionId == "ext-1", "seat persisted");

        var Event1 = Store.AppendEvent(Seat.Id, "turn-1", "item-1", WorkbenchEventTypes.TextDelta, WorkbenchWireJson.ToElement(new { delta = "你好" }));
        var Event2 = Store.AppendEvent(Seat.Id, "turn-1", "item-1", WorkbenchEventTypes.TextDelta, WorkbenchWireJson.ToElement(new { delta = "世界" }));
        Check(Event1.Seq == 1 && Event2.Seq == 2, "atomic increasing seq per seat");
        Check(Store.CurrentWatermark(Seat.Id) == 2, "watermark updated");
        Check(Store.ListEventsAfter(Seat.Id, 1).Count == 1, "events replay after seq");

        Store.SaveReceipt(new("req-1", Seat.Id, "turn-1", eWorkbenchCommandState.Accepted, "", 1, Now));
        Store.SaveReceipt(new("req-1", Seat.Id, "turn-1", eWorkbenchCommandState.Completed, "", 2, Now));
        Check(Store.FindReceipt(Seat.Id, "req-1")?.State == eWorkbenchCommandState.Completed, "receipt idempotent upsert");

        Store.DeleteWorkspace(Workspace.Id);
        Check(Store.FindWorkspace(Workspace.Id) is null && Store.FindGroup(Group.Id) is null && Store.FindSeat(Seat.Id) is null, "cascade delete");
    }

    private static async Task TestBidirectionalLeaseAsync(string Root, Action<bool, string> Check)
    {
        var Relay = new RelayStore(Path.Combine(Root, "relay-lease"));
        var Leases = new WorkbenchLeaseRegistry(Relay);
        var Profile = new InstanceProfile { Id = "primary", Name = "主实例", HomePath = Root, IsPrimary = true };
        var Bridge = new StubRelayBridge();
        using var Coordinator = new RelayCoordinator(Relay, Bridge);

        // 方向 1：Workbench 先占 -> Relay 派发同会话必须被原子拦截
        Check(Leases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "thread-m1", "seat-m1", out _), "M1 workbench acquires lease");
        Check(WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", "thread-m1"), "M1 IsHeldByWorkbench true");
        var Route = new RelayChannel
        {
            MainInstance = Profile,
            MainThreadId = "root-m1",
            WorkerInstance = Profile,
            WorkerThreadId = "thread-m1",
            CallbackCliPath = "stub.exe"
        };
        bool relayRejected = false;
        try
        {
            await Coordinator.DispatchAsync("primary", "root-m1", "m1-req-1", "测试互斥", "要求", "验收", Route);
        }
        catch (InvalidOperationException Error) when (Error.Message.Contains("工作台占用"))
        {
            relayRejected = true;
        }
        Check(relayRejected, "M1 relay rejected while workbench holds lease");
        Check(Bridge.SendCount == 0, "M1 relay did not send to bridge when rejected");

        Leases.Release(eWorkbenchProviderKind.Codex, "primary", "thread-m1", "seat-m1");
        Check(!WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", "thread-m1"), "M1 lease released");

        // 方向 2：Relay 先占 -> Workbench 申请同会话必须被拦截
        var Dispatched = await Coordinator.DispatchAsync("primary", "root-m1", "m1-req-2", "测试反向互斥", "要求", "验收", Route);
        Check(Dispatched.State == eRelayState.Running, "M1 relay acquired after release");
        Check(!Leases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "thread-m1", "seat-m2", out string conflict) && conflict.StartsWith("relay:", StringComparison.Ordinal), "M1 workbench rejected while relay holds reservation");

        // 方向 3：隔离根并发起跑，区分租约冲突与其他异常，断言每轮恰有一方取得写权，且空会话 ID 不误锁同实例新建会话
        Check(!WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", ""), "M1 empty thread id does not block unrelated new session");
        var Profile2 = new InstanceProfile { Id = "second", Name = "第二实例", HomePath = Root };
        int exactlyOneCount = 0;
        for (int round = 0; round < 10; round++)
        {
            var RaceRelay = new RelayStore(Path.Combine(Root, "relay-race-" + round));
            var RaceLeases = new WorkbenchLeaseRegistry(RaceRelay);
            var RaceBridge = new StubRelayBridge();
            using var RaceCoord = new RelayCoordinator(RaceRelay, RaceBridge);
            string thread = "race-" + round;
            string rootThread = "root-race-" + round;
            var RaceRoute = new RelayChannel { MainInstance = Profile, MainThreadId = rootThread, WorkerInstance = Profile2, WorkerThreadId = thread, CallbackCliPath = "stub.exe" };
            var StartGate = new ManualResetEventSlim(false);
            var T1 = Task.Run(() =>
            {
                StartGate.Wait();
                return RaceLeases.TryAcquire(eWorkbenchProviderKind.Codex, "second", thread, "wb-" + round, out _);
            });
            var T2 = Task.Run(async () =>
            {
                StartGate.Wait();
                try
                {
                    await RaceCoord.DispatchAsync("primary", rootThread, "race-req-" + round, "并发测试", "要求", "验收", RaceRoute, CrossAgentMax: 4, TreeBudget: new() { MaxSessions = 4, MaxDepth = 3 });
                    return true;
                }
                catch (InvalidOperationException Error) when (Error.Message.Contains("工作台占用"))
                {
                    return false;
                }
            });
            StartGate.Set();
            bool wbWon = await T1;
            bool relayWon = await T2;
            if (wbWon ^ relayWon) exactlyOneCount++;
            if (relayWon) Check(RaceBridge.SendCount == 1, "M1 winning relay actually reached bridge");
            else Check(RaceBridge.SendCount == 0, "M1 rejected relay did not reach bridge");
            if (wbWon) RaceLeases.Release(eWorkbenchProviderKind.Codex, "second", thread, "wb-" + round);
        }
        Check(exactlyOneCount == 10, $"M1 concurrent race has exactly one winner per round ({exactlyOneCount}/10)");
    }

    private static async Task TestJsonRpcNotificationsAsync(string Root, Action<bool, string> Check)
    {
        // B1：使用真实子进程 stdio 管道，连续推送无 id 缺 params 通知 -> 无 id 增量通知 -> 带 id 审批 -> 后续增量 -> 终帧
        string scriptPath = Path.Combine(Root, "fake-rpc.mjs");
        File.WriteAllText(scriptPath, """
import readline from 'node:readline';
const rl = readline.createInterface({ input: process.stdin });
rl.on('line', (line) => {
  const msg = JSON.parse(line);
  if (msg.method === 'initialize') {
    process.stdout.write(JSON.stringify({ id: msg.id, result: { ok: true } }) + '\n');
    process.stdout.write(JSON.stringify({ method: 'heartbeat/ping' }) + '\n');
    process.stdout.write(JSON.stringify({ method: 'item/agentMessage/delta', params: { delta: '第一段' } }) + '\n');
    process.stdout.write(JSON.stringify({ id: 99, method: 'item/commandExecution/requestApproval', params: { command: 'echo 1' } }) + '\n');
  } else if (msg.id === 99) {
    process.stdout.write(JSON.stringify({ method: 'item/agentMessage/delta', params: { delta: '第二段' } }) + '\n');
    process.stdout.write(JSON.stringify({ method: 'turn/completed', params: { status: 'completed' } }) + '\n');
  }
});
""");

        var Info = new ProcessStartInfo("node")
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        Info.ArgumentList.Add(scriptPath);
        using var Rpc = new JsonRpcStdioClient(Info, "TestRpc", UseJsonRpcVersion: false);
        var Received = new List<JsonRpcStdioClient.Message>();
        var Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var Sub = Rpc.Subscribe(_ => true);
        var ReaderTask = Task.Run(async () =>
        {
            await foreach (var Msg in Sub.Reader.ReadAllAsync(CancellationToken.None))
            {
                Received.Add(Msg);
                if (Msg.Method == "item/commandExecution/requestApproval")
                    await Rpc.RespondAsync(Msg.Id, new { decision = "accept" }, CancellationToken.None);
                if (Msg.Method == "turn/completed")
                {
                    Done.TrySetResult(true);
                    break;
                }
            }
        });

        var InitRes = await Rpc.RequestAsync("initialize", new { client = "test" }, CancellationToken.None);
        Check(InitRes.GetProperty("ok").GetBoolean(), "B1 initialize ok");
        var Completed = await Task.WhenAny(Done.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Check(Completed == Done.Task && Rpc.IsHealthy, "B1 notifications without id and approval completed without disconnect");
        await ReaderTask;
        Check(Received.Count == 5, $"B1 received all 5 frames (got {Received.Count})");
        Check(Received[0].Method == "heartbeat/ping" && Received[0].Id.ValueKind == JsonValueKind.Undefined && Received[0].Params.ValueKind == JsonValueKind.Undefined, "B1 missing id and params stay Undefined");
        Check(Received[1].Params.GetProperty("delta").GetString() == "第一段", "B1 delta before approval");
        Check(Received[2].Id.GetInt64() == 99, "B1 server request approval received");
        Check(Received[3].Params.GetProperty("delta").GetString() == "第二段", "B1 delta after approval");
        Check(Received[4].Method == "turn/completed", "B1 terminal notification received");
    }

    private static async Task TestGitServiceAsync(string Root, Action<bool, string> Check)
    {
        string gitExe = File.Exists(@"C:\Program Files\Git\cmd\git.exe") ? @"C:\Program Files\Git\cmd\git.exe" : "git";
        string repoDir = Path.Combine(Root, "git-repo");
        Directory.CreateDirectory(repoDir);
        RunGit(gitExe, repoDir, "init", "-b", "main");
        RunGit(gitExe, repoDir, "config", "user.name", "WorkbenchTest");
        RunGit(gitExe, repoDir, "config", "user.email", "test@local");

        var Git = new WorkbenchGitService();
        var ProbeEmpty = await Git.ProbeRepositoryAsync(repoDir, CancellationToken.None);
        Check(ProbeEmpty.IsGitRepository && ProbeEmpty.DefaultBranch == "main", "M4 probe empty repo succeeds");

        var Workspace = new WorkbenchWorkspace("ws-git", "Repo", repoDir, true, "main", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var EmptyStatus = await Git.GetStatusAsync(Workspace, CancellationToken.None);
        Check(EmptyStatus.IsGitRepository && EmptyStatus.IsEmptyRepo, "empty git repo detected");

        File.WriteAllText(Path.Combine(repoDir, "alpha.txt"), "line1\nline2\n");
        RunGit(gitExe, repoDir, "add", "alpha.txt");
        RunGit(gitExe, repoDir, "commit", "-m", "init");

        File.WriteAllText(Path.Combine(repoDir, "alpha.txt"), "line1\nline2-staged\n");
        RunGit(gitExe, repoDir, "add", "alpha.txt");
        File.WriteAllText(Path.Combine(repoDir, "alpha.txt"), "line1\nline2-staged\nline3-worktree\n");
        File.WriteAllText(Path.Combine(repoDir, "untracked.txt"), "hello untracked\n");
        File.WriteAllBytes(Path.Combine(repoDir, "bin.dat"), new byte[] { 0, 1, 2, 0, 255, 42 });
        // M4：新增嵌套未跟踪目录，确保 status 和 diff 不会把末尾斜线目录当空段报错
        Directory.CreateDirectory(Path.Combine(repoDir, "nested", "sub"));
        File.WriteAllText(Path.Combine(repoDir, "nested", "sub", "note.txt"), "nested file content\n");

        var Status = await Git.GetStatusAsync(Workspace, CancellationToken.None);
        Check(!Status.IsEmptyRepo && Status.Branch == "main", "non-empty repo branch");
        Check(Status.FileList.Any(File => File.Path == "alpha.txt"), "tracked file listed");
        Check(Status.FileList.Any(File => File.Path == "untracked.txt" && File.IsUntracked), "untracked file listed");
        Check(Status.FileList.Any(File => File.Path.StartsWith("nested/", StringComparison.Ordinal) && File.IsUntracked), "M4 untracked nested dir listed cleanly");

        var StagedDiff = await Git.GetDiffAsync(Workspace, "alpha.txt", true, CancellationToken.None);
        var UnstagedDiff = await Git.GetDiffAsync(Workspace, "alpha.txt", false, CancellationToken.None);
        var UntrackedDiff = await Git.GetDiffAsync(Workspace, "untracked.txt", false, CancellationToken.None);
        var BinaryDiff = await Git.GetDiffAsync(Workspace, "bin.dat", false, CancellationToken.None);
        var NestedDirDiff = await Git.GetDiffAsync(Workspace, "nested/", false, CancellationToken.None);
        Check(StagedDiff.DiffText.Contains("line2-staged"), "staged diff contains staged change");
        Check(UnstagedDiff.DiffText.Contains("line3-worktree"), "unstaged diff contains worktree change");
        Check(UntrackedDiff.IsUntracked && UntrackedDiff.DiffText.Contains("hello untracked"), "untracked preview readable");
        Check(BinaryDiff.IsBinary, "binary file flagged");
        Check(NestedDirDiff.IsUntracked, "M4 untracked directory preview handled cleanly");
        string nested = Path.Combine(repoDir, "nested");
        Check(!(await Git.ProbeRepositoryAsync(nested, CancellationToken.None)).IsGitRepository, "V2.2 untracked workspace ignores incidental ancestor Git repository");
        RunGit(gitExe, repoDir, "add", "nested");
        Check((await Git.ProbeRepositoryAsync(nested, CancellationToken.None)).IsGitRepository, "V2.2 tracked workspace may use its ancestor repository");
    }

    private static async Task TestTerminalServiceAsync(string Root, Action<bool, string> Check)
    {
        using var Terminals = new WorkbenchTerminalService();
        var Output = new StringBuilder();
        var ComputedSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ExitedSeen = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Terminals.OutputReceived += (Id, Data) =>
        {
            lock (Output)
            {
                Output.Append(Data);
                // N5：验证输入中不存在的真实计算结果 12345 + 67890 = 80235
                if (Output.ToString().Contains("80235", StringComparison.Ordinal))
                    ComputedSeen.TrySetResult(true);
            }
        };
        Terminals.Exited += (_, Code) => ExitedSeen.TrySetResult(Code);

        var Info = Terminals.Create("ws-term", Root, 100, 28);
        Check(Info.Running && Info.Columns == 100 && Info.Rows == 28, "terminal created");
        Terminals.Resize(Info.TerminalId, 120, 32);
        Terminals.WriteInput(Info.TerminalId, "Write-Output (12345 + 67890)\r\n");

        var Completed = await Task.WhenAny(ComputedSeen.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        string captured;
        lock (Output) captured = Output.ToString();
        Check(Completed == ComputedSeen.Task, $"N5 ConPTY computed 80235 (len={captured.Length})");
        Terminals.Close(Info.TerminalId);
        var Exited = await Task.WhenAny(ExitedSeen.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Check(Exited == ExitedSeen.Task, "N5 ConPTY exited cleanly on Close");
    }

    private static async Task TestGatewayEndToEndAsync(string Root, Action<bool, string> Check)
    {
        string dbPath = Path.Combine(Root, "gw.sqlite");
        string workspaceDir = Path.Combine(Root, "git-repo");
        string otherDir = Path.Combine(Root, "other-proj");
        Directory.CreateDirectory(otherDir);

        var Store = new WorkbenchSessionStore(dbPath);
        var Leases = new WorkbenchLeaseRegistry();
        var Git = new WorkbenchGitService();
        var Terminals = new WorkbenchTerminalService();
        var Fake = new FakeWorkbenchProvider(workspaceDir, otherDir);
        using var Gateway = new WorkbenchGatewayServer(
            Store, Leases, Git, Terminals, new IWorkbenchProvider[] { Fake },
            LoadSettings: () => new ManagerSettings(),
            Port: 0);
        await Gateway.StartAsync(CancellationToken.None);

        using var Http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        using var Unauth = await Http.GetAsync("api/v1/bootstrap");
        Check(Unauth.StatusCode == HttpStatusCode.Unauthorized, "reject missing token");

        // M5：验证一次性兑换码仅可兑换一次，二次失效
        string oneTimeCode = Gateway.IssueOneTimeExchangeCode();
        var ExchangeOk = await PostJsonAsync(Http, "api/v1/auth/exchange", new { code = oneTimeCode });
        Check(ExchangeOk.GetProperty("token").GetString() == Gateway.SessionToken, "M5 one-time code exchanges for token");
        using var ReuseContent = new StringContent(JsonSerializer.Serialize(new { code = oneTimeCode }), Encoding.UTF8, "application/json");
        using var ExchangeReplay = await Http.PostAsync("api/v1/auth/exchange", ReuseContent);
        Check(ExchangeReplay.StatusCode == HttpStatusCode.Unauthorized, "M5 one-time code cannot be reused");

        using var BadOriginReq = new HttpRequestMessage(HttpMethod.Get, "api/v1/bootstrap");
        BadOriginReq.Headers.Add(WorkbenchProtocol.TokenHeader, Gateway.SessionToken);
        BadOriginReq.Headers.Add("Origin", "https://evil.example.com");
        using var BadOrigin = await Http.SendAsync(BadOriginReq);
        Check(BadOrigin.StatusCode == HttpStatusCode.Forbidden, "reject cross-origin request");

        Http.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, Gateway.SessionToken);
        var Bootstrap = await GetJsonAsync(Http, "api/v1/bootstrap");
        Check(Bootstrap.GetProperty("protocolVersion").GetString() == WorkbenchProtocol.Version, "bootstrap protocol version");

        // M4：含未跟踪嵌套目录的 git-repo 添加工作区必须成功
        var WsResp = await PostJsonAsync(Http, "api/v1/workspaces", new { name = "Proj", rootPath = workspaceDir });
        string workspaceId = WsResp.GetProperty("id").GetString()!;

        // B2：挂载 cwd 属于另一项目 A 的外部会话到工作区 B 必须被拒绝
        using var CrossMountBody = new StringContent(JsonSerializer.Serialize(new
        {
            workspaceId,
            title = "错绑会话",
            provider = "codex",
            instanceId = "primary",
            externalSessionId = "ext-other-project"
        }, WorkbenchWireJson.Options), Encoding.UTF8, "application/json");
        using var CrossMountResp = await Http.PostAsync("api/v1/groups", CrossMountBody);
        Check(!CrossMountResp.IsSuccessStatusCode, "B2 reject mounting external session from different project cwd");

        // B2：挂载空 Cwd 的外部会话允许只读浏览历史，但在确认目录前禁止写入（原生 SendCallCount 必须仍为 0）
        var EmptyCwdMount = await PostJsonAsync(Http, "api/v1/groups", new
        {
            workspaceId,
            title = "空目录外部会话",
            provider = "codex",
            instanceId = "primary",
            externalSessionId = "ext-empty-cwd"
        });
        string emptyCwdSeatId = EmptyCwdMount.GetProperty("seat").GetProperty("id").GetString()!;
        await PostJsonAsync(Http, $"api/v1/seats/{emptyCwdSeatId}/messages", new { clientRequestId = "req-empty-cwd", prompt = "尝试写入空目录会话" });
        JsonElement EmptyCwdHistory = default;
        for (int i = 0; i < 30; i++)
        {
            EmptyCwdHistory = await GetJsonAsync(Http, $"api/v1/seats/{emptyCwdSeatId}/history");
            if (EmptyCwdHistory.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("state").GetString() == "failed")) break;
            await Task.Delay(50);
        }
        Check(EmptyCwdHistory.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("clientRequestId").GetString() == "req-empty-cwd" && R.GetProperty("state").GetString() == "failed"), "B2 empty cwd external session blocked on write");
        Check(Fake.SendCallCount == 0, "B2 blocked write did not invoke native SendMessageAsync");

        var GroupResp = await PostJsonAsync(Http, "api/v1/groups", new
        {
            workspaceId,
            title = "主会话",
            provider = "codex",
            instanceId = "primary",
            model = "gpt-6.2-sol",
            thinking = "high"
        });
        string seatId = GroupResp.GetProperty("seat").GetProperty("id").GetString()!;

        using var Ws = new ClientWebSocket();
        Ws.Options.Proxy = null;
        var WsUri = new Uri($"ws://127.0.0.1:{Gateway.BaseUri.Port}/ws/v1?token={Gateway.SessionToken}");
        await Ws.ConnectAsync(WsUri, CancellationToken.None);
        await SendWsAsync(Ws, new { type = "subscribe", seatId, afterSeq = 0 });
        var SnapshotMsg = await ReadWsUntilAsync(Ws, Msg => Msg.GetProperty("type").GetString() == "seat.snapshot", TimeSpan.FromSeconds(5));
        Check(SnapshotMsg.GetProperty("seat").GetProperty("id").GetString() == seatId, "initial WS snapshot");

        var SendResp = await PostJsonAsync(Http, $"api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-e2e-1",
            prompt = "你好世界"
        });
        Check(SendResp.GetProperty("receipt").GetProperty("clientRequestId").GetString() == "req-e2e-1", "message accepted");

        var IdempotentResp = await PostJsonAsync(Http, $"api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-e2e-1",
            prompt = "你好世界"
        });
        Check(IdempotentResp.GetProperty("receipt").GetProperty("clientRequestId").GetString() == "req-e2e-1", "idempotent send");

        var ApprovalEvt = await ReadWsUntilAsync(Ws, Msg =>
            Msg.GetProperty("type").GetString() == "seat.event" &&
            Msg.GetProperty("event").GetProperty("eventType").GetString() == WorkbenchEventTypes.ApprovalRequested,
            TimeSpan.FromSeconds(5));
        long approvalSeq = ApprovalEvt.GetProperty("event").GetProperty("seq").GetInt64();
        Check(approvalSeq > 0, "received approval event over WS");

        await PostJsonAsync(Http, $"api/v1/seats/{seatId}/approvals/appr-1", new { decision = "approve" });

        var DoneEvt = await ReadWsUntilAsync(Ws, Msg =>
            Msg.GetProperty("type").GetString() == "seat.event" &&
            Msg.GetProperty("event").GetProperty("eventType").GetString() == WorkbenchEventTypes.TurnCompleted,
            TimeSpan.FromSeconds(5));
        long doneSeq = DoneEvt.GetProperty("event").GetProperty("seq").GetInt64();
        Check(doneSeq > approvalSeq, "turn completed with advancing seq");
        Check(Fake.SendCallCount == 1, "idempotent retry did not invoke provider twice");

        // M8：验证工具增量输出线性存储且合并无重复
        var History = await GetJsonAsync(Http, $"api/v1/seats/{seatId}/history");
        var Items = History.GetProperty("items").EnumerateArray().ToList();
        var ToolItem = Items.Single(Item => Item.GetProperty("kind").GetString() == "toolCall");
        string toolOutput = ToolItem.GetProperty("tool").GetProperty("outputText").GetString()!;
        Check(toolOutput == "chunk-A|chunk-B", $"M8 tool outputDelta merged linearly without dup (got {toolOutput})");

        // N1：短缺口重连按序回放 seat.event（不发全量快照）
        using var WsReconnect = new ClientWebSocket();
        WsReconnect.Options.Proxy = null;
        await WsReconnect.ConnectAsync(WsUri, CancellationToken.None);
        await SendWsAsync(WsReconnect, new { type = "subscribe", seatId, afterSeq = approvalSeq });
        var ReplayedDone = await ReadWsUntilAsync(WsReconnect, Msg =>
            Msg.GetProperty("type").GetString() == "seat.event" &&
            Msg.GetProperty("event").GetProperty("seq").GetInt64() == doneSeq,
            TimeSpan.FromSeconds(5));
        Check(ReplayedDone.GetProperty("event").GetProperty("eventType").GetString() == WorkbenchEventTypes.TurnCompleted, "N1 short gap replayed incrementally");

        // M9：新建会话失败时，客户端在聊天历史与回执里可见明确错误，且带 req:<clientRequestId> 关联
        Fake.FailNextCreate = true;
        var FailGroupResp = await PostJsonAsync(Http, "api/v1/groups", new { workspaceId, title = "失败测试", provider = "codex", instanceId = "primary" });
        string failSeatId = FailGroupResp.GetProperty("seat").GetProperty("id").GetString()!;
        await PostJsonAsync(Http, $"api/v1/seats/{failSeatId}/messages", new { clientRequestId = "req-fail-create", prompt = "触发创建失败" });
        JsonElement FailHistory = default;
        for (int i = 0; i < 30; i++)
        {
            FailHistory = await GetJsonAsync(Http, $"api/v1/seats/{failSeatId}/history");
            if (FailHistory.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("state").GetString() == "failed")) break;
            await Task.Delay(50);
        }
        var FailReceipt = FailHistory.GetProperty("receipts").EnumerateArray().Single(R => R.GetProperty("clientRequestId").GetString() == "req-fail-create");
        Check(FailReceipt.GetProperty("state").GetString() == "failed" && FailReceipt.GetProperty("errorMessage").GetString()!.Contains("模拟创建失败"), "M9 pre-turn failure persisted with error message");
        Check(FailHistory.GetProperty("items").EnumerateArray().Any(Item => Item.GetProperty("turnId").GetString() == "req:req-fail-create"), "M9 user item linked via req:<clientRequestId>");

        await Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await WsReconnect.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Gateway.Dispose();

        // M2：模拟异常断电遗留的运行中席位、Active 回执与本地未决审批，同时放一个纯外部只读审批（无本地未结回执）
        string externalReadOnlySeatId;
        string targetNativeId;
        using (var RecoveryStore = new WorkbenchSessionStore(dbPath))
        {
            var Now = DateTimeOffset.UtcNow;
            var StuckSeat = RecoveryStore.FindSeat(seatId)!;
            targetNativeId = StuckSeat.ExternalSessionId!;
            long watermark = RecoveryStore.CurrentWatermark(seatId);
            RecoveryStore.SaveSeat(StuckSeat with { Running = true });
            RecoveryStore.SaveReceipt(new("req-stuck", seatId, "turn-stuck", eWorkbenchCommandState.Active, "", watermark, Now));
            RecoveryStore.UpsertItem(new("appr-stuck", seatId, "turn-stuck", eWorkbenchItemKind.Approval, eWorkbenchItemStatus.Pending, "待审", null,
                new("appr-stuck", "command", "确认", "说明", "echo", workspaceDir, false, null), watermark, Now));

            var ExtRoGroup = RecoveryStore.SaveGroup(new("grp-ext-ro", workspaceId, eWorkbenchGroupKind.Single, "外部只读", null, false, Now, Now));
            var ExtRoSeat = RecoveryStore.SaveSeat(new("seat-ext-ro", ExtRoGroup.Id, workspaceId, eWorkbenchProviderKind.Codex, "primary", "ext-readonly-native", "外部只读席", "", "", eWorkbenchSeatOwner.External, null, false, 0, Now, Now));
            externalReadOnlySeatId = ExtRoSeat.Id;
            RecoveryStore.UpsertItem(new("appr-external-desktop", ExtRoSeat.Id, "ext-turn-1", eWorkbenchItemKind.Approval, eWorkbenchItemStatus.Pending, "桌面待审", null,
                new("appr-external-desktop", "command", "桌面审批", "请在原生桌面处理", "echo", workspaceDir, false, null), 0, Now));
        }

        // 重启新 Gateway 实例触发 RecoverInterruptedTurns
        var Store2 = new WorkbenchSessionStore(dbPath);
        var Fake2 = new FakeWorkbenchProvider(workspaceDir, otherDir, targetNativeId);
        using var Gateway2 = new WorkbenchGatewayServer(
            Store2, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(),
            new IWorkbenchProvider[] { Fake2 },
            LoadSettings: () => new ManagerSettings(), Port: 0);
        await Gateway2.StartAsync(CancellationToken.None);
        var RecoveredReceipt = Store2.FindReceipt(seatId, "req-stuck");
        var RecoveredApproval = Store2.ListItems(seatId).Single(Item => Item.ItemId == "appr-stuck");
        var PreservedExternalApproval = Store2.ListItems(externalReadOnlySeatId).Single(Item => Item.ItemId == "appr-external-desktop");
        Check(RecoveredReceipt?.State == eWorkbenchCommandState.DeliveryUnknown, "M2 restart marks interrupted active turn as DeliveryUnknown");
        Check(RecoveredApproval.Approval?.Resolved == true && RecoveredApproval.Status != eWorkbenchItemStatus.Pending, "M2 restart resolves dangling local approval");
        Check(PreservedExternalApproval.Approval?.Resolved == false, "M2 restart preserves external read-only pending approval");

        // M2：DeliveryUnknown 期间，换新 clientRequestId 与挂第二席均必须被 409 持久化阻断
        using var Http2 = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway2.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        Http2.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, Gateway2.SessionToken);
        using var NewIdMsg = new StringContent(JsonSerializer.Serialize(new { clientRequestId = "req-bypass-new-id", prompt = "换ID绕过" }), Encoding.UTF8, "application/json");
        using var NewIdResp = await Http2.PostAsync($"api/v1/seats/{seatId}/messages", NewIdMsg);
        Check(NewIdResp.StatusCode == HttpStatusCode.Conflict, "M2 DeliveryUnknown blocks new clientRequestId on same seat");

        var SecondSeatResp = await PostJsonAsync(Http2, "api/v1/groups", new { workspaceId, title = "第二席挂同会话", provider = "codex", instanceId = "primary", externalSessionId = targetNativeId });
        string secondSeatId = SecondSeatResp.GetProperty("seat").GetProperty("id").GetString()!;
        using var SecondSeatMsg = new StringContent(JsonSerializer.Serialize(new { clientRequestId = "req-bypass-seat2", prompt = "换席绕过" }), Encoding.UTF8, "application/json");
        using var SecondSeatSendResp = await Http2.PostAsync($"api/v1/seats/{secondSeatId}/messages", SecondSeatMsg);
        Check(SecondSeatSendResp.StatusCode == HttpStatusCode.Conflict, "M2 DeliveryUnknown blocks writing same native session from second seat");
        Check(Fake2.SendCallCount == 0, "M2 blocked sends never reached native provider");

        // M2：持久化禁写锁须跨 Relay 生效，且在删除席位/组/工作区、重挂与离线重启后仍保持禁写
        Check(Store2.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", targetNativeId) is not null, "M2 independent persisted lock exists");
        var CrossRelayStore = new RelayStore(Path.Combine(Root, "relay-m2-cross"));
        var CrossBridge = new StubRelayBridge();
        var PrimaryProfile = new InstanceProfile { Id = "primary", Name = "主实例", HomePath = Root, IsPrimary = true };
        using var CrossCoordinator = new RelayCoordinator(CrossRelayStore, CrossBridge);
        var CrossRoute = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-m2", WorkerInstance = PrimaryProfile, WorkerThreadId = targetNativeId, CallbackCliPath = "stub.exe" };
        bool crossBlocked = false;
        try { await CrossCoordinator.DispatchAsync("primary", "main-m2", "m2-cross-1", "跨入口禁写", "要求", "验收", CrossRoute); }
        catch (WorkbenchSessionBusyException Error) when (Error.Message.Contains("未确认终态")) { crossBlocked = true; }
        Check(crossBlocked && CrossBridge.SendCount == 0, "M2 Relay DispatchAsync blocked while DeliveryUnknown lock exists");

        // 删除席位、组与工作区后，独立锁仍保留
        using (var DelSeat = await Http2.DeleteAsync($"api/v1/seats/{seatId}")) Check(DelSeat.StatusCode == HttpStatusCode.Conflict, "unconfirmed delivery blocks native deletion at original seat");
        using (var DelSeat2 = await Http2.DeleteAsync($"api/v1/seats/{secondSeatId}")) Check(DelSeat2.StatusCode == HttpStatusCode.Conflict, "unconfirmed delivery blocks native deletion at alias");
        using (var DelWs = await Http2.DeleteAsync($"api/v1/workspaces/{workspaceId}")) Check(DelWs.IsSuccessStatusCode, "M2 delete workspace");
        Check(Store2.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", targetNativeId) is not null, "M2 independent persisted lock survives seat/group/workspace cascade delete");

        // 重建工作区并重挂第三席，历史回执显式带出待核对锁，写入继续被 409 拦截
        var WsResp2 = await PostJsonAsync(Http2, "api/v1/workspaces", new { name = "ProjRemount", rootPath = workspaceDir });
        string workspaceId2 = WsResp2.GetProperty("id").GetString()!;
        var ThirdSeatResp = await PostJsonAsync(Http2, "api/v1/groups", new { workspaceId = workspaceId2, title = "第三席重挂", provider = "codex", instanceId = "primary", externalSessionId = targetNativeId });
        string thirdSeatId = ThirdSeatResp.GetProperty("seat").GetProperty("id").GetString()!;
        var ThirdHistory = await GetJsonAsync(Http2, $"api/v1/seats/{thirdSeatId}/history");
        Check(ThirdHistory.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("clientRequestId").GetString() == "req-stuck" && R.GetProperty("state").GetString() == "deliveryUnknown"),
            "M2 remounted seat history surfaces persisted DeliveryUnknown lock for GUI resolve");
        using (var ThirdSendMsg = new StringContent(JsonSerializer.Serialize(new { clientRequestId = "req-bypass-remount", prompt = "删除重挂绕过" }), Encoding.UTF8, "application/json"))
        using (var ThirdSendResp = await Http2.PostAsync($"api/v1/seats/{thirdSeatId}/messages", ThirdSendMsg))
            Check(ThirdSendResp.StatusCode == HttpStatusCode.Conflict, "M2 remounted seat still blocked with 409");
        Check(Fake2.SendCallCount == 0, "M2 remounted blocked send never reached native provider");

        // 关闭 Gateway2，仅靠未启动的 WorkbenchRuntime 登记磁盘 SQLite 路径，Relay 依然拦截写入
        Gateway2.Dispose();
        using (var OfflineRuntime = new WorkbenchRuntime(DatabasePath: dbPath))
        {
            bool offlineCrossBlocked = false;
            try { await CrossCoordinator.DispatchAsync("primary", "main-m2", "m2-cross-2", "离线跨入口禁写", "要求", "验收", CrossRoute); }
            catch (WorkbenchSessionBusyException Error) when (Error.Message.Contains("未确认终态")) { offlineCrossBlocked = true; }
            Check(offlineCrossBlocked && CrossBridge.SendCount == 0, "M2 persisted lock blocks Relay even when Gateway is stopped");
        }

        // 重启 Gateway3，从重挂席显式核对解锁，验证第三席可正常发送一次且 Relay 同步恢复
        var Store3 = new WorkbenchSessionStore(dbPath);
        var Fake3 = new FakeWorkbenchProvider(workspaceDir, otherDir, targetNativeId, AutoApprove: true);
        using var Gateway3 = new WorkbenchGatewayServer(
            Store3, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(),
            new IWorkbenchProvider[] { Fake3 },
            LoadSettings: () => new ManagerSettings(), Port: 0);
        await Gateway3.StartAsync(CancellationToken.None);
        using var Http3 = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Gateway3.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        Http3.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, Gateway3.SessionToken);
        var Resolved = await PostJsonAsync(Http3, $"api/v1/seats/{thirdSeatId}/receipts/req-stuck/resolve", new { state = "failed", errorMessage = "人工核对未送达" });
        Check(Resolved.GetProperty("state").GetString() == "failed", "M2 resolve endpoint transitions DeliveryUnknown to terminal state");
        Check(Store3.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", targetNativeId) is null, "M2 resolve removes independent persisted lock");

        await PostJsonAsync(Http3, $"api/v1/seats/{thirdSeatId}/messages", new { clientRequestId = "req-after-resolve", prompt = "解锁后首条消息" });
        JsonElement AfterResolveHistory = default;
        for (int i = 0; i < 40; i++)
        {
            AfterResolveHistory = await GetJsonAsync(Http3, $"api/v1/seats/{thirdSeatId}/history");
            if (!WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", targetNativeId) &&
                AfterResolveHistory.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("clientRequestId").GetString() == "req-after-resolve" && R.GetProperty("state").GetString() == "completed"))
                break;
            await Task.Delay(50);
        }
        Check(AfterResolveHistory.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("clientRequestId").GetString() == "req-after-resolve" && R.GetProperty("state").GetString() == "completed"),
            "M2 remounted seat sends and completes cleanly after resolve");
        Check(Fake3.SendCallCount == 1, $"M2 resolved seat invoked native provider exactly once (got {Fake3.SendCallCount})");

        var UnlockedRelay = await CrossCoordinator.DispatchAsync("primary", "main-m2", "m2-cross-3", "解锁后联调", "要求", "验收", CrossRoute);
        Check(UnlockedRelay.State == eRelayState.Running && CrossBridge.SendCount == 1, "M2 Relay dispatch succeeds after Workbench resolve");

        // M2-1：冷启动未开 Gateway 前，库内残留 Active 回执、旧版 deliveryUnknown 回执、以及损坏数据库均必须 fail-closed 阻断 Relay
        await TestM2ColdStartAndMultiRequestAsync(Root, workspaceDir, otherDir, Check);
    }

    private static async Task TestM2ColdStartAndMultiRequestAsync(string Root, string WorkspaceDir, string OtherDir, Action<bool, string> Check)
    {
        var PrimaryProfile = new InstanceProfile { Id = "primary", Name = "主实例", HomePath = Root, IsPrimary = true };
        var ColdRelayStore = new RelayStore(Path.Combine(Root, "relay-m2-cold"));
        var ColdBridge = new StubRelayBridge();
        using var ColdCoordinator = new RelayCoordinator(ColdRelayStore, ColdBridge);

        // 1a. 硬退出仅遗留 Active 回执（无 delivery_unknown_locks 行，且 Gateway 未启动）
        string activeOnlyDb = Path.Combine(Root, "m2-cold-active.sqlite");
        string activeNativeId = "native-cold-active";
        using (var Seed = new WorkbenchSessionStore(activeOnlyDb))
        {
            var Now = DateTimeOffset.UtcNow;
            Seed.SaveWorkspace(new("ws-ca", "ColdA", WorkspaceDir, false, null, Now, Now));
            Seed.SaveGroup(new("grp-ca", "ws-ca", eWorkbenchGroupKind.Single, "G", null, false, Now, Now));
            Seed.SaveSeat(new("seat-ca", "grp-ca", "ws-ca", eWorkbenchProviderKind.Codex, "primary", activeNativeId, "S", "", "", eWorkbenchSeatOwner.Workbench, null, true, 1, Now, Now));
            Seed.SaveReceipt(new("req-cold-active", "seat-ca", "turn-ca", eWorkbenchCommandState.Active, "", 1, Now));
        }
        using (var ColdRuntime = new WorkbenchRuntime(DatabasePath: activeOnlyDb))
        {
            var Route = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-ca", WorkerInstance = PrimaryProfile, WorkerThreadId = activeNativeId, CallbackCliPath = "stub.exe" };
            bool blocked = false;
            try { await ColdCoordinator.DispatchAsync("primary", "main-ca", "cold-a-1", "冷启动 Active 拦截", "要求", "验收", Route); }
            catch (WorkbenchSessionBusyException Error) when (Error.Message.Contains("req-cold-active")) { blocked = true; }
            Check(blocked && ColdBridge.SendCount == 0, "M2 cold-start Active receipt blocks Relay before Workbench opens");

            // 1a-ii. 暂停在 Store 已注册但 RecoverInterruptedTurns 尚未执行的交接窗口，验证零放行窗口
            using var UnrecoveredStore = new WorkbenchSessionStore(activeOnlyDb);
            Check(WorkbenchLeaseRegistry.TryGetDeliveryUnknownLock("primary", activeNativeId, out var UnrecoveredLock) && UnrecoveredLock.ClientRequestId == "req-cold-active",
                "M2 registered-but-unrecovered Store still surfaces Active lock during startup handoff");
            Check(!WorkbenchLeaseRegistry.TryAcquireExternalSend("primary", activeNativeId, "notify-during-handoff", out string handoffConflict) && handoffConflict == "deliveryUnknown:req-cold-active",
                "M2 external send blocked during Store-registered-before-recovery window");
            bool handoffBlocked = false;
            try { await ColdCoordinator.DispatchAsync("primary", "main-ca", "cold-a-2", "交接窗口 Active 拦截", "要求", "验收", Route); }
            catch (WorkbenchSessionBusyException Error) when (Error.Message.Contains("req-cold-active")) { handoffBlocked = true; }
            Check(handoffBlocked && ColdBridge.SendCount == 0, "M2 Relay blocked during Store-registered-before-recovery window");
        }

        // 1b. 旧版 deliveryUnknown 回执（无独立锁行，且 Gateway 未启动）
        string legacyDb = Path.Combine(Root, "m2-cold-legacy.sqlite");
        string legacyNativeId = "native-cold-legacy";
        using (var Seed = new WorkbenchSessionStore(legacyDb))
        {
            var Now = DateTimeOffset.UtcNow;
            Seed.SaveWorkspace(new("ws-cl", "ColdL", WorkspaceDir, false, null, Now, Now));
            Seed.SaveGroup(new("grp-cl", "ws-cl", eWorkbenchGroupKind.Single, "G", null, false, Now, Now));
            Seed.SaveSeat(new("seat-cl", "grp-cl", "ws-cl", eWorkbenchProviderKind.Codex, "primary", legacyNativeId, "S", "", "", eWorkbenchSeatOwner.Workbench, null, false, 1, Now, Now));
            Seed.SaveReceipt(new("req-cold-legacy", "seat-cl", "turn-cl", eWorkbenchCommandState.DeliveryUnknown, "旧版未知", 1, Now));
            // 故意删掉独立锁表行模拟旧库升级前状态
            Seed.DeleteDeliveryUnknownLock(eWorkbenchProviderKind.Codex, "primary", legacyNativeId, "req-cold-legacy");
        }
        using (var LegacyRuntime = new WorkbenchRuntime(DatabasePath: legacyDb))
        {
            var Route = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-cl", WorkerInstance = PrimaryProfile, WorkerThreadId = legacyNativeId, CallbackCliPath = "stub.exe" };
            bool blocked = false;
            try { await ColdCoordinator.DispatchAsync("primary", "main-cl", "cold-l-1", "冷启动旧库未知拦截", "要求", "验收", Route); }
            catch (WorkbenchSessionBusyException Error) when (Error.Message.Contains("req-cold-legacy")) { blocked = true; }
            Check(blocked && ColdBridge.SendCount == 0, "M2 cold-start legacy deliveryUnknown receipt blocks Relay before migration");
        }

        // 1c. 损坏的数据库文件必须 fail-closed 阻断而不是返回无锁
        string corruptDb = Path.Combine(Root, "m2-cold-corrupt.sqlite");
        File.WriteAllText(corruptDb, "NOT A VALID SQLITE DATABASE FILE");
        using (var CorruptRuntime = new WorkbenchRuntime(DatabasePath: corruptDb))
        {
            var Route = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-cc", WorkerInstance = PrimaryProfile, WorkerThreadId = "any-native", CallbackCliPath = "stub.exe" };
            bool failClosed = false;
            try { await ColdCoordinator.DispatchAsync("primary", "main-cc", "cold-c-1", "损坏库 fail-closed", "要求", "验收", Route); }
            catch (WorkbenchSessionBusyException Error) when (Error.ConflictHolder.Contains("workbench-db-unreadable")) { failClosed = true; }
            Check(failClosed && ColdBridge.SendCount == 0, "M2 corrupt workbench DB fails closed instead of silently allowing Relay write");
        }

        // 2. 同原生会话多条待核对请求（A 与 B）：复合主键同时保留，核对 B 后 A 仍锁死工作台与 Relay，全部核对后才恢复
        string multiDb = Path.Combine(Root, "m2-multi-req.sqlite");
        string multiNativeId = "native-multi-ab";
        using (var Seed = new WorkbenchSessionStore(multiDb))
        {
            var Now = DateTimeOffset.UtcNow;
            Seed.SaveWorkspace(new("ws-m", "Multi", WorkspaceDir, false, null, Now, Now));
            Seed.SaveGroup(new("grp-m1", "ws-m", eWorkbenchGroupKind.Single, "G1", null, false, Now, Now));
            Seed.SaveGroup(new("grp-m2", "ws-m", eWorkbenchGroupKind.Single, "G2", null, false, Now, Now));
            Seed.SaveSeat(new("seat-ma", "grp-m1", "ws-m", eWorkbenchProviderKind.Codex, "primary", multiNativeId, "席位 A", "", "", eWorkbenchSeatOwner.External, null, true, 1, Now, Now));
            Seed.SaveSeat(new("seat-mb", "grp-m2", "ws-m", eWorkbenchProviderKind.Codex, "primary", multiNativeId, "席位 B", "", "", eWorkbenchSeatOwner.External, null, true, 1, Now, Now));
            Seed.SaveReceipt(new("req-multi-a", "seat-ma", "turn-a", eWorkbenchCommandState.Active, "", 1, Now));
            Seed.SaveReceipt(new("req-multi-b", "seat-mb", "turn-b", eWorkbenchCommandState.Accepted, "", 1, Now));
        }

        var MultiStore = new WorkbenchSessionStore(multiDb);
        var MultiFake = new FakeWorkbenchProvider(WorkspaceDir, OtherDir, multiNativeId, AutoApprove: true);
        using var MultiGateway = new WorkbenchGatewayServer(
            MultiStore, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(),
            new IWorkbenchProvider[] { MultiFake }, LoadSettings: () => new ManagerSettings(), Port: 0);
        await MultiGateway.StartAsync(CancellationToken.None);
        var LockList = MultiStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", multiNativeId);
        Check(LockList.Count == 2 && LockList.Any(L => L.ClientRequestId == "req-multi-a") && LockList.Any(L => L.ClientRequestId == "req-multi-b"),
            $"M2 multi-request recovery retains BOTH req-multi-a and req-multi-b (got {LockList.Count})");

        using var MultiHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = MultiGateway.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        MultiHttp.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, MultiGateway.SessionToken);
        // 删除 A、B 原席并重挂第三席，历史须同时列出 A 与 B
        MultiStore.DeleteSeat("seat-ma");
        MultiStore.DeleteSeat("seat-mb");
        var Remount = await PostJsonAsync(MultiHttp, "api/v1/groups", new { workspaceId = "ws-m", title = "重挂席 C", provider = "codex", instanceId = "primary", externalSessionId = multiNativeId });
        string seatC = Remount.GetProperty("seat").GetProperty("id").GetString()!;
        var HistoryC = await GetJsonAsync(MultiHttp, $"api/v1/seats/{seatC}/history");
        var UnknownIds = HistoryC.GetProperty("receipts").EnumerateArray()
            .Where(R => R.GetProperty("state").GetString() == "deliveryUnknown")
            .Select(R => R.GetProperty("clientRequestId").GetString()!).ToHashSet(StringComparer.Ordinal);
        Check(UnknownIds.Contains("req-multi-a") && UnknownIds.Contains("req-multi-b"), "M2 remounted seat surfaces both pending requests A and B");

        // 仅核对 B：A 仍在独立锁表内，工作台与 Relay 均必须保持禁写
        await PostJsonAsync(MultiHttp, $"api/v1/seats/{seatC}/receipts/req-multi-b/resolve", new { state = "failed", errorMessage = "核对 B 未送达" });
        using (var TryAfterB = new StringContent(JsonSerializer.Serialize(new { clientRequestId = "req-after-b-only", prompt = "仅解B后尝试发送" }), Encoding.UTF8, "application/json"))
        using (var RespAfterB = await MultiHttp.PostAsync($"api/v1/seats/{seatC}/messages", TryAfterB))
            Check(RespAfterB.StatusCode == HttpStatusCode.Conflict, "M2 resolving only B keeps Workbench blocked by remaining A");
        var MultiRelayRoute = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-multi", WorkerInstance = PrimaryProfile, WorkerThreadId = multiNativeId, CallbackCliPath = "stub.exe" };
        bool relayStillBlockedByA = false;
        try { await ColdCoordinator.DispatchAsync("primary", "main-multi", "multi-r-1", "仅解B后联调", "要求", "验收", MultiRelayRoute); }
        catch (WorkbenchSessionBusyException Error) when (Error.Message.Contains("req-multi-a")) { relayStillBlockedByA = true; }
        Check(relayStillBlockedByA && ColdBridge.SendCount == 0 && MultiFake.SendCallCount == 0, "M2 resolving only B keeps Relay blocked by remaining A");

        // 再核对 A：全部清空，工作台可正常完成 1 次且 Relay 恢复
        await PostJsonAsync(MultiHttp, $"api/v1/seats/{seatC}/receipts/req-multi-a/resolve", new { state = "completed" });
        Check(MultiStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", multiNativeId).Count == 0, "M2 resolving A and B clears all locks");
        await PostJsonAsync(MultiHttp, $"api/v1/seats/{seatC}/messages", new { clientRequestId = "req-after-ab", prompt = "AB均解锁后发送" });
        for (int i = 0; i < 40; i++)
        {
            var H = await GetJsonAsync(MultiHttp, $"api/v1/seats/{seatC}/history");
            if (!WorkbenchLeaseRegistry.IsHeldByWorkbench("primary", multiNativeId) &&
                H.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("clientRequestId").GetString() == "req-after-ab" && R.GetProperty("state").GetString() == "completed"))
                break;
            await Task.Delay(50);
        }
        Check(MultiFake.SendCallCount == 1, $"M2 seat sends once after all pending requests resolved (got {MultiFake.SendCallCount})");
        var MultiUnlockedRelay = await ColdCoordinator.DispatchAsync("primary", "main-multi", "multi-r-2", "AB均解锁后联调", "要求", "验收", MultiRelayRoute);
        Check(MultiUnlockedRelay.State == eRelayState.Running && ColdBridge.SendCount == 1, "M2 Relay succeeds once all pending requests resolved");

        // 3. M2-2 跨席同号 clientRequestId 身份一致性：API 拦截同原生会话跨席同号；直接入库的跨席同号按 (seat_id, client_request_id) 独立保留并逐条核对
        string dupDb = Path.Combine(Root, "m2-dup-id.sqlite");
        string dupNativeId = "native-dup-id";
        using (var Seed = new WorkbenchSessionStore(dupDb))
        {
            var Now = DateTimeOffset.UtcNow;
            Seed.SaveWorkspace(new("ws-d", "Dup", WorkspaceDir, false, null, Now, Now));
            Seed.SaveGroup(new("grp-da", "ws-d", eWorkbenchGroupKind.Single, "DA", null, false, Now, Now));
            Seed.SaveGroup(new("grp-db", "ws-d", eWorkbenchGroupKind.Single, "DB", null, false, Now, Now));
            Seed.SaveSeat(new("seat-da", "grp-da", "ws-d", eWorkbenchProviderKind.Codex, "primary", dupNativeId, "席 A", "", "", eWorkbenchSeatOwner.External, null, true, 0, Now, Now));
            Seed.SaveSeat(new("seat-db", "grp-db", "ws-d", eWorkbenchProviderKind.Codex, "primary", dupNativeId, "席 B", "", "", eWorkbenchSeatOwner.External, null, true, 0, Now, Now));
            Seed.SaveReceipt(new("same-req-id", "seat-da", "turn-da", eWorkbenchCommandState.Active, "", 0, Now));
            Seed.SaveReceipt(new("same-req-id", "seat-db", "turn-db", eWorkbenchCommandState.Accepted, "", 0, Now));
        }
        var DupStore = new WorkbenchSessionStore(dupDb);
        var DupFake = new FakeWorkbenchProvider(WorkspaceDir, OtherDir, dupNativeId, AutoApprove: true);
        using var DupGateway = new WorkbenchGatewayServer(
            DupStore, new WorkbenchLeaseRegistry(), new WorkbenchGitService(), new WorkbenchTerminalService(),
            new IWorkbenchProvider[] { DupFake }, LoadSettings: () => new ManagerSettings(), Port: 0);
        await DupGateway.StartAsync(CancellationToken.None);
        var DupLocks = DupStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", dupNativeId);
        Check(DupLocks.Count == 2 && DupLocks.Any(L => L.SeatId == "seat-da") && DupLocks.Any(L => L.SeatId == "seat-db"),
            $"M2 same clientRequestId across two seats retains BOTH origin locks (got {DupLocks.Count})");
        using var DupHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = DupGateway.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        DupHttp.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, DupGateway.SessionToken);
        // 原席 A 路由在存在双锁且未传 originSeatId 时同样必须返回 409，且两把锁与两条回执保持原状
        using (var AmbiguousAContent = new StringContent(JsonSerializer.Serialize(new { state = "failed" }), Encoding.UTF8, "application/json"))
        using (var AmbiguousAResp = await DupHttp.PostAsync("api/v1/seats/seat-da/receipts/same-req-id/resolve", AmbiguousAContent))
            Check(AmbiguousAResp.StatusCode == HttpStatusCode.Conflict, "M2 seat-da route rejects ambiguous resolve without originSeatId when two locks exist");
        Check(DupStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", dupNativeId).Count == 2 &&
              DupStore.FindReceipt("seat-da", "same-req-id")?.State == eWorkbenchCommandState.DeliveryUnknown &&
              DupStore.FindReceipt("seat-db", "same-req-id")?.State == eWorkbenchCommandState.DeliveryUnknown,
            "M2 ambiguous seat-da resolve leaves both locks and both DeliveryUnknown receipts intact");
        // 核对 seat-da 路由但显式指定 originSeatId=seat-db：必须只解 seat-db，绝不改写 seat-da 回执或删掉 seat-da 锁！
        await PostJsonAsync(DupHttp, "api/v1/seats/seat-da/receipts/same-req-id/resolve", new { state = "failed", originSeatId = "seat-db", errorMessage = "从 A 路由核对 B" });
        Check(DupStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", dupNativeId).Count == 1 &&
              DupStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", dupNativeId)[0].SeatId == "seat-da" &&
              DupStore.FindReceipt("seat-da", "same-req-id")?.State == eWorkbenchCommandState.DeliveryUnknown &&
              DupStore.FindReceipt("seat-db", "same-req-id")?.State == eWorkbenchCommandState.Failed,
            "M2 resolving originSeatId=seat-db from seat-da route leaves seat-da lock and receipt intact");
        // 删除原席后重挂第三席，重新制造双席同号并验证重挂席历史带出双来源席且缺 originSeatId 时返回 409
        DupStore.SaveDeliveryUnknownLock(new(eWorkbenchProviderKind.Codex, "primary", dupNativeId, "same-req-id", "seat-db", "二次模拟 B", DateTimeOffset.UtcNow));
        DupStore.DeleteSeat("seat-da");
        DupStore.DeleteSeat("seat-db");
        var DupRemount = await PostJsonAsync(DupHttp, "api/v1/groups", new { workspaceId = "ws-d", title = "重挂席 C", provider = "codex", instanceId = "primary", externalSessionId = dupNativeId });
        string dupSeatC = DupRemount.GetProperty("seat").GetProperty("id").GetString()!;
        var DupHistoryC = await GetJsonAsync(DupHttp, $"api/v1/seats/{dupSeatC}/history");
        var DupOriginSeats = DupHistoryC.GetProperty("receipts").EnumerateArray()
            .Where(R => R.GetProperty("clientRequestId").GetString() == "same-req-id" && R.GetProperty("state").GetString() == "deliveryUnknown")
            .Select(R => R.GetProperty("seatId").GetString()!).ToHashSet(StringComparer.Ordinal);
        Check(DupOriginSeats.SetEquals(new[] { "seat-da", "seat-db" }), "M2 remounted seat C surfaces BOTH same-id cards with true origin seatIds");
        using (var AmbiguousContent = new StringContent(JsonSerializer.Serialize(new { state = "failed" }), Encoding.UTF8, "application/json"))
        using (var AmbiguousResp = await DupHttp.PostAsync($"api/v1/seats/{dupSeatC}/receipts/same-req-id/resolve", AmbiguousContent))
            Check(AmbiguousResp.StatusCode == HttpStatusCode.Conflict, "M2 remounted seat C rejects ambiguous resolve without originSeatId");
        await PostJsonAsync(DupHttp, $"api/v1/seats/{dupSeatC}/receipts/same-req-id/resolve", new { state = "failed", originSeatId = "seat-db" });
        Check(DupStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", dupNativeId).Count == 1, "M2 remounted seat C resolves only seat-db lock");
        await PostJsonAsync(DupHttp, $"api/v1/seats/{dupSeatC}/receipts/same-req-id/resolve", new { state = "completed", originSeatId = "seat-da" });
        Check(DupStore.FindDeliveryUnknownLocks(eWorkbenchProviderKind.Codex, "primary", dupNativeId).Count == 0, "M2 resolving both same-id origin seats clears all locks");

        // 新建两席验证 API 防撞号
        var FreshA = await PostJsonAsync(DupHttp, "api/v1/groups", new { workspaceId = "ws-d", title = "新席 A", provider = "codex", instanceId = "primary", externalSessionId = dupNativeId });
        var FreshB = await PostJsonAsync(DupHttp, "api/v1/groups", new { workspaceId = "ws-d", title = "新席 B", provider = "codex", instanceId = "primary", externalSessionId = dupNativeId });
        string freshSeatA = FreshA.GetProperty("seat").GetProperty("id").GetString()!;
        string freshSeatB = FreshB.GetProperty("seat").GetProperty("id").GetString()!;
        await PostJsonAsync(DupHttp, $"api/v1/seats/{freshSeatA}/messages", new { clientRequestId = "api-dup-check", prompt = "席 A 发信" });
        for (int i = 0; i < 40; i++)
        {
            var H = await GetJsonAsync(DupHttp, $"api/v1/seats/{freshSeatA}/history");
            if (H.GetProperty("receipts").EnumerateArray().Any(R => R.GetProperty("clientRequestId").GetString() == "api-dup-check" && R.GetProperty("state").GetString() == "completed")) break;
            await Task.Delay(50);
        }
        using (var CrossDupContent = new StringContent(JsonSerializer.Serialize(new { clientRequestId = "api-dup-check", prompt = "席 B 撞号" }), Encoding.UTF8, "application/json"))
        using (var CrossDupResp = await DupHttp.PostAsync($"api/v1/seats/{freshSeatB}/messages", CrossDupContent))
            Check(CrossDupResp.StatusCode == HttpStatusCode.Conflict, "M2 API rejects reusing same clientRequestId across sibling seats on same native session");
    }

    private static async Task TestRuntimeBootstrapAsync(string Root, Action<bool, string> Check)
    {
        // M7：验证程序集内嵌第三方声明无乱码且含关键全文
        using (var NoticeStream = typeof(WorkbenchRuntime).Assembly.GetManifestResourceStream("MmAgentWork.ThirdPartyNotices"))
        {
            Check(NoticeStream is not null, "M7 THIRD-PARTY-NOTICES.txt embedded in assembly");
            using var NoticeReader = new StreamReader(NoticeStream!, Encoding.UTF8);
            string notices = NoticeReader.ReadToEnd();
            Check(!notices.Contains('\uFFFD') && notices.Contains("Microsoft.Web.WebView2 1.0.4370.26") && notices.Contains("@xterm/xterm") && notices.Contains("marked "), "M7 embedded notices valid UTF-8 with WebView2 and frontend licenses");
        }

        // M5：默认不从上级父目录加载开发前端，只信内嵌资源
        Check(WorkbenchRuntime.ResolveExplicitDevWebRoot() is null, "M5 default web root does not traverse parent directories");

        // N4：首次构造/启动失败后不应永久缓存失败 Task，恢复条件后可重试成功
        string badDbPath = Path.Combine(Root, "missing-parent", "sub", "bad.sqlite");
        string blockedFile = Path.Combine(Root, "blocked-as-file");
        File.WriteAllText(blockedFile, "not a directory");
        using var RetryRuntime = new WorkbenchRuntime(
            LoadSettings: SettingsStore.Load,
            DatabasePath: Path.Combine(blockedFile, "db.sqlite"),
            Port: 0);
        bool firstFailed = false;
        try { await RetryRuntime.EnsureStartedAsync(CancellationToken.None); }
        catch { firstFailed = true; }
        Check(firstFailed, "N4 initial startup fails when db path invalid");
        File.Delete(blockedFile);
        var RetryServer = await RetryRuntime.EnsureStartedAsync(CancellationToken.None);
        Check(RetryRuntime.IsRunning && RetryServer.BaseUri.IsLoopback, "N4 retry succeeds after fixing failure condition");

        // M6 + 真机 5 端探测 + 验证内嵌 HTML 与入口 JS/CSS 完整可访问
        using var Runtime = new WorkbenchRuntime(
            LoadSettings: SettingsStore.Load,
            Relay: null,
            DatabasePath: Path.Combine(Root, "runtime.sqlite"),
            Port: 0);
        var Server = await Runtime.EnsureStartedAsync(CancellationToken.None);
        using var Http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Server.BaseUri, Timeout = TimeSpan.FromSeconds(20) };

        using var IndexResp = await Http.GetAsync("/");
        string html = await IndexResp.Content.ReadAsStringAsync();
        Check(IndexResp.IsSuccessStatusCode && html.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase), "M6 embedded index.html served");
        foreach (Match AssetMatch in Regex.Matches(html, @"(?:src|href)=""(\./assets/[^""]+)"""))
        {
            string assetPath = AssetMatch.Groups[1].Value.TrimStart('.');
            using var AssetResp = await Http.GetAsync(assetPath);
            Check(AssetResp.IsSuccessStatusCode, "M6 embedded asset reachable: " + assetPath);
        }

        Http.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, Server.SessionToken);
        var Bootstrap = await GetJsonAsync(Http, "api/v1/bootstrap");
        var TargetList = Bootstrap.GetProperty("targets").EnumerateArray().ToList();
        var KindHashList = TargetList.Select(T => T.GetProperty("provider").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(KindHashList.SetEquals(new[] { "codex", "claude", "cursor", "dsh", "antigravity", "opencode", "devin" }),
            "real runtime includes the existing and new provider families");
        var AvatarDict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["codex"] = "codex", ["claude"] = "claude", ["cursor"] = "grok", ["dsh"] = "deepseek", ["antigravity"] = "gemini"
        };
        foreach (var Target in TargetList)
        {
            string Provider = Target.GetProperty("provider").GetString()!;
            string DefaultModel = Target.GetProperty("defaultModel").GetString()!;
            string[] ModelList = Target.GetProperty("modelList").EnumerateArray().Select(Model => Model.GetString()!).ToArray();
            string[] ThinkingList = Target.GetProperty("thinkingList").EnumerateArray().Select(Effort => Effort.GetString()!).ToArray();
            if (AvatarDict.TryGetValue(Provider, out string? avatar))
                Check(Target.GetProperty("avatarUrl").GetString() == "/avatars/" + avatar + ".png", "V2 real provider avatar mapping " + Provider);
            else
                Check(Target.GetProperty("badge").GetString() is { Length: > 0 }, "new provider has a fallback icon " + Provider);
            Check(ModelList.All(Model => !string.IsNullOrWhiteSpace(Model)) && ModelList.Distinct(StringComparer.Ordinal).Count() == ModelList.Length &&
                ThinkingList.All(Effort => !string.IsNullOrWhiteSpace(Effort)) && (DefaultModel.Length == 0 || ModelList.Contains(DefaultModel, StringComparer.Ordinal)),
                "V2 real model and effort contract " + Provider);
            if (Provider == "dsh")
                Check(!Target.GetProperty("capabilities").GetProperty("supportsModelSelection").GetBoolean() &&
                    !Target.GetProperty("capabilities").GetProperty("supportsThinking").GetBoolean(), "V2 DSH catalog does not advertise per-turn switching");
            if (Provider == "antigravity" && ModelList.Length > 0)
                Check(Target.GetProperty("capabilities").GetProperty("supportsModelSelection").GetBoolean() &&
                    Target.GetProperty("capabilities").GetProperty("supportsThinking").GetBoolean() == (ThinkingList.Length > 0), "V2 Antigravity advertises observed selectable variants");
            if (Target.TryGetProperty("quota", out var Quota))
            {
                var Windows = Quota.GetProperty("windows");
                Check(Windows.EnumerateArray().All(Window => Window.GetProperty("remainingPercent").GetInt32() is >= 0 and <= 100),
                    "V2.2 real quota range " + Provider);
                string WindowInfo = string.Join(" | ", Windows.EnumerateArray().Select(Window =>
                    $"{Window.GetProperty("label").GetString()} {Window.GetProperty("remainingPercent").GetInt32()}% {ReadQuotaLabel(Window, "group")} {ReadQuotaLabel(Window, "resetAt")}"));
                Console.WriteLine($"[wb-quota] {Provider} {Quota.GetProperty("planName").GetString()} | {WindowInfo}");
            }
            Console.WriteLine($"[wb-target] {Target.GetProperty("key").GetString()} | {Target.GetProperty("displayName").GetString()} | {Target.GetProperty("availability").GetString()} | stream={Target.GetProperty("capabilities").GetProperty("streamMode").GetString()} images={Target.GetProperty("capabilities").GetProperty("supportsImages").GetBoolean()} | {Target.GetProperty("statusDetail").GetString()}");
            string? DefaultThinking = Target.TryGetProperty("defaultThinking", out var DefaultEffort) ? DefaultEffort.GetString() : null;
            Check(DefaultThinking is null || ThinkingList.Length == 0 || ThinkingList.Contains(DefaultThinking, StringComparer.Ordinal), "V2 default thinking matches provider flags " + Provider);
            string ModelSummary = string.Join(',', Provider == "antigravity" ? ModelList : ModelList.Take(8));
            Console.WriteLine($"[wb-models] {Provider} default={DefaultModel}/{DefaultThinking} thinking={string.Join(',', ThinkingList)} models={ModelList.Length} [{ModelSummary}]");
        }
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient Http, string PathValue)
    {
        using var Response = await Http.GetAsync(PathValue);
        string body = await Response.Content.ReadAsStringAsync();
        if (!Response.IsSuccessStatusCode) throw new Exception($"GET {PathValue} -> {(int)Response.StatusCode}: {body}");
        using var Doc = JsonDocument.Parse(body);
        return Doc.RootElement.Clone();
    }

    private static async Task<JsonElement> PostJsonAsync(HttpClient Http, string PathValue, object Payload)
    {
        using var Content = new StringContent(JsonSerializer.Serialize(Payload, WorkbenchWireJson.Options), Encoding.UTF8, "application/json");
        using var Response = await Http.PostAsync(PathValue, Content);
        string body = await Response.Content.ReadAsStringAsync();
        if (!Response.IsSuccessStatusCode) throw new Exception($"POST {PathValue} -> {(int)Response.StatusCode}: {body}");
        if (string.IsNullOrWhiteSpace(body)) return default;
        using var Doc = JsonDocument.Parse(body);
        return Doc.RootElement.Clone();
    }

    private static async Task SendWsAsync(ClientWebSocket Socket, object Message)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(Message, WorkbenchWireJson.Options);
        await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<JsonElement> ReadWsUntilAsync(ClientWebSocket Socket, Func<JsonElement, bool> Predicate, TimeSpan Timeout)
    {
        using var Cts = new CancellationTokenSource(Timeout);
        byte[] buffer = new byte[16 * 1024];
        using var Memory = new MemoryStream();
        while (true)
        {
            Memory.SetLength(0);
            WebSocketReceiveResult Result;
            do
            {
                Result = await Socket.ReceiveAsync(buffer, Cts.Token);
                if (Result.MessageType == WebSocketMessageType.Close) throw new Exception("WS closed unexpectedly");
                Memory.Write(buffer, 0, Result.Count);
            }
            while (!Result.EndOfMessage);

            using var Doc = JsonDocument.Parse(Memory.ToArray());
            var Root = Doc.RootElement.Clone();
            if (Predicate(Root)) return Root;
        }
    }

    private static void RunGit(string GitExe, string WorkingDir, params string[] Args)
    {
        var Info = new ProcessStartInfo(GitExe)
        {
            WorkingDirectory = WorkingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in Args) Info.ArgumentList.Add(arg);
        using var Process = System.Diagnostics.Process.Start(Info)!;
        string err = Process.StandardError.ReadToEnd();
        Process.WaitForExit();
        if (Process.ExitCode != 0) throw new Exception("git failed: " + err);
    }

    private sealed class StubRelayBridge : IRelayBridge
    {
        public int SendCount;
        public Task SendAsync(InstanceProfile Instance, string ThreadId, string Prompt, string Model, CancellationToken Cancellation)
        {
            Interlocked.Increment(ref SendCount);
            return Task.CompletedTask;
        }
    }

    private sealed class PausableRelayBridge : IRelayBridge, IRelayProcessEvents
    {
        public int SendCount;
        public int SendToRunningCount;
        public event Action<string>? InstanceExited;
        private TaskCompletionSource<bool>? PauseGate;
        private TaskCompletionSource<bool>? EnteredGate;

        public Task PauseNextSendToRunningAsync()
        {
            PauseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            EnteredGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return EnteredGate.Task;
        }

        public void ReleasePausedSend()
        {
            PauseGate?.TrySetResult(true);
            PauseGate = null;
            EnteredGate = null;
        }

        public void EmitInstanceExited(string InstanceId) => InstanceExited?.Invoke(InstanceId);

        public Task WatchAsync(InstanceProfile Instance, CancellationToken Cancellation) => Task.CompletedTask;

        public Task SendAsync(InstanceProfile Instance, string ThreadId, string Prompt, string Model, CancellationToken Cancellation)
        {
            Interlocked.Increment(ref SendCount);
            return Task.CompletedTask;
        }

        public async Task SendToRunningAsync(InstanceProfile Instance, string ThreadId, string Prompt, string Model, CancellationToken Cancellation)
        {
            var Entered = EnteredGate;
            var Gate = PauseGate;
            if (Entered is not null && Gate is not null)
            {
                Entered.TrySetResult(true);
                await Gate.Task.WaitAsync(Cancellation);
            }
            Interlocked.Increment(ref SendToRunningCount);
        }
    }

    private sealed class FakeCursorCliForM1(string NewSessionId, Action<string>? OnCreateChatReturned = null) : ICursorCli
    {
        public int PromptRunCount;

        public Task<CursorCliResult> RunAsync(string CliPath, string WorkingDirectory, IReadOnlyList<string> ArgumentList, Func<string, Task>? OnLine, CancellationToken Cancellation, Func<string, Task>? OnError = null)
        {
            if (ArgumentList.Count == 1 && ArgumentList[0] == "--version")
                return Task.FromResult(new CursorCliResult(0, "2026.05.01-test", ""));
            if (ArgumentList.Count == 1 && ArgumentList[0] == "status")
                return Task.FromResult(new CursorCliResult(0, "Logged in as test@local", ""));
            if (ArgumentList.Count == 1 && ArgumentList[0] == "create-chat")
            {
                OnCreateChatReturned?.Invoke(NewSessionId);
                return Task.FromResult(new CursorCliResult(0, NewSessionId, ""));
            }
            Interlocked.Increment(ref PromptRunCount);
            return Task.FromResult(new CursorCliResult(0, "", ""));
        }
    }

    private static async Task TestM1SendLeaseAndHandoffAsync(string Root, Action<bool, string> Check)
    {
        var PrimaryProfile = new InstanceProfile { Id = "primary", Name = "主实例", HomePath = Root, IsPrimary = true };
        var SecondProfile = new InstanceProfile { Id = "second", Name = "第二实例", HomePath = Root };
        var Settings = new ManagerSettings { InstanceList = [PrimaryProfile, SecondProfile] };

        // 1. 编队激活持有短期发送租约，通知遇占用保留待发且释放后同进程恰好重投一次
        var FormationBridge = new PausableRelayBridge();
        var FormationStore = new FormationStore(Path.Combine(Root, "m1-formation"));
        var Leases = new WorkbenchLeaseRegistry();
        var Formation = new FormationService(FormationStore, () => Settings,
            Notify: (Run, Prompt) => CodexInstanceManager.Program.SendFormationMessageAsync(FormationBridge, () => Settings, Run, Prompt, false, CancellationToken.None),
            Activate: (Run, Prompt, Token) => CodexInstanceManager.Program.SendFormationMessageAsync(FormationBridge, () => Settings, Run, Prompt, true, Token));
        Action<string, string> OnFormationLeaseReleased = (_, _) => _ = Task.Run(() => Formation.ProcessResultsAsync(CancellationToken.None));
        WorkbenchLeaseRegistry.LeaseReleased += OnFormationLeaseReleased;
        try
        {
            var Run = FormationStore.Create(new()
            {
                Theme = "M1 并发租约验证",
                Requirement = "初始需求",
                Context = "初始上下文",
                MemberList =
                [
                    new FormationMember { Id = "coord", Role = eFormationRole.Coordinator, DispatchMode = eFormationDispatchMode.Coordinator, DisplayName = "统筹", InstanceId = "primary", SessionId = "coord-m1", Model = "gpt-6.2-sol", Effort = "high" },
                    new FormationMember { Id = "exec1", Role = eFormationRole.Executor, DispatchMode = eFormationDispatchMode.Session, DisplayName = "执行者", InstanceId = "second", Model = "gpt-6.2-sol", Effort = "high" }
                ]
            });
            // 1a. 编队激活发送暂停中 -> 工作台申请同统筹会话必须冲突
            var EnteredActivate = FormationBridge.PauseNextSendToRunningAsync();
            var ActivateTask = Formation.ExecuteAsync("activate", JsonSerializer.SerializeToElement(new { run_id = Run.Id, operation_id = "act-1" }), FormationCaller.Operator(), CancellationToken.None);
            await EnteredActivate.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!Leases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "coord-m1", "wb-coord-race", out string actConflict) && actConflict.StartsWith("formation-activate:", StringComparison.Ordinal),
                "M1 workbench rejected while formation activate holds send lease");
            FormationBridge.ReleasePausedSend();
            var ActivatedRun = (FormationRun)await ActivateTask;
            Check(ActivatedRun.ActivationState == eFormationDeliveryState.Delivered && FormationBridge.SendToRunningCount == 1, "M1 formation activate completed after bridge release");

            // 1b. 工作台占统筹会话 -> 编队通知明确未发（不落 DeliveryUnknown），释放后同进程恰好投递一次
            Check(Leases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "coord-m1", "wb-coord-hold", out _), "M1 workbench acquires coord lease");
            await Formation.ExecuteAsync("context", JsonSerializer.SerializeToElement(new { run_id = Run.Id, requirement = "更新需求", context = "更新上下文", operation_id = "ctx-2" }), FormationCaller.Operator(), CancellationToken.None);
            await Formation.ProcessResultsAsync(CancellationToken.None);
            var DeferredRun = FormationStore.Get(Run.Id);
            Check(FormationBridge.SendToRunningCount == 1, "M1 formation notify did not send while workbench held lease");
            Check(!DeferredRun.NotificationList.Any(Item => Item.Id == "revision/2" && Item.State == eFormationDeliveryState.DeliveryUnknown),
                "M1 deferred formation notify not misclassified as DeliveryUnknown");

            Leases.Release(eWorkbenchProviderKind.Codex, "primary", "coord-m1", "wb-coord-hold");
            for (int i = 0; i < 40; i++)
            {
                if (FormationStore.Get(Run.Id).NotificationList.Any(Item => Item.Id == "revision/2" && Item.State == eFormationDeliveryState.Delivered)) break;
                await Task.Delay(50);
            }
            Check(FormationStore.Get(Run.Id).NotificationList.Any(Item => Item.Id == "revision/2" && Item.State == eFormationDeliveryState.Delivered),
                "M1 deferred formation notify redelivered automatically after workbench release");
            Check(FormationBridge.SendToRunningCount == 2, $"M1 formation notify delivered exactly once (got {FormationBridge.SendToRunningCount})");
        }
        finally { WorkbenchLeaseRegistry.LeaseReleased -= OnFormationLeaseReleased; }

        // 2. Relay 正常回传与异常通知：发送期持短期租约；遇占用挂起，释放后同进程恰好投递一次
        var NotifyStore = new RelayStore(Path.Combine(Root, "m1-notify-relay"));
        var NotifyBridge = new PausableRelayBridge();
        var NotifyLeases = new WorkbenchLeaseRegistry(NotifyStore);
        using var NotifyCoordinator = new RelayCoordinator(NotifyStore, NotifyBridge);
        var ReturnRoute = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-ret-m1", WorkerInstance = SecondProfile, WorkerThreadId = "worker-ret-m1", CallbackCliPath = "stub.exe" };
        Check(NotifyLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "main-ret-m1", "wb-ret-hold", out _), "M1 workbench holds main session before relay return");
        var ReturnTask = await NotifyCoordinator.DispatchAsync("primary", "main-ret-m1", "m1-ret-req", "回传测试", "要求", "验收", ReturnRoute);
        await NotifyCoordinator.ReportAsync("second", "worker-ret-m1", ReturnTask.Id, "completed", "完成", [], WaitForNotification: false);
        await Task.Delay(120);
        Check(NotifyStore.Get(ReturnTask.Id).ReturnNotificationQueued && NotifyBridge.SendToRunningCount == 0, "M1 relay return stays queued while workbench holds main session");

        var EnteredReturn = NotifyBridge.PauseNextSendToRunningAsync();
        NotifyLeases.Release(eWorkbenchProviderKind.Codex, "primary", "main-ret-m1", "wb-ret-hold");
        await EnteredReturn.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!NotifyLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "main-ret-m1", "wb-ret-race", out string retConflict) && retConflict.StartsWith("relay-return:", StringComparison.Ordinal),
            "M1 workbench rejected while relay return holds send lease");
        NotifyBridge.ReleasePausedSend();
        for (int i = 0; i < 40; i++)
        {
            if (NotifyStore.Get(ReturnTask.Id).State == eRelayState.Returned) break;
            await Task.Delay(50);
        }
        Check(NotifyStore.Get(ReturnTask.Id).State == eRelayState.Returned && NotifyBridge.SendToRunningCount == 1, "M1 relay return auto-delivered exactly once after lease release");

        // 2b. Relay 离线异常通知：占用时挂起，释放后持短期租约且恰好投递一次
        var FailRoute = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "main-fail-m1", WorkerInstance = SecondProfile, WorkerThreadId = "worker-fail-m1", CallbackCliPath = "stub.exe" };
        Check(NotifyLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "main-fail-m1", "wb-fail-hold", out _), "M1 workbench holds main session before failure notify");
        var FailTask = await NotifyCoordinator.DispatchAsync("primary", "main-fail-m1", "m1-fail-req", "异常通知测试", "要求", "验收", FailRoute);
        NotifyBridge.EmitInstanceExited("second");
        for (int i = 0; i < 40; i++)
        {
            if (NotifyStore.Get(FailTask.Id).State == eRelayState.Interrupted) break;
            await Task.Delay(50);
        }
        await Task.Delay(120);
        Check(NotifyStore.Get(FailTask.Id).State == eRelayState.Interrupted && NotifyBridge.SendToRunningCount == 1, "M1 relay failure notify deferred while workbench holds main session");

        var EnteredFail = NotifyBridge.PauseNextSendToRunningAsync();
        NotifyLeases.Release(eWorkbenchProviderKind.Codex, "primary", "main-fail-m1", "wb-fail-hold");
        await EnteredFail.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!NotifyLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "main-fail-m1", "wb-fail-race", out string failConflict) && failConflict.StartsWith("relay-failure:", StringComparison.Ordinal),
            "M1 workbench rejected while relay failure notify holds send lease");
        NotifyBridge.ReleasePausedSend();
        for (int i = 0; i < 40; i++)
        {
            if (NotifyBridge.SendToRunningCount == 2) break;
            await Task.Delay(50);
        }
        Check(NotifyBridge.SendToRunningCount == 2, "M1 relay failure notify auto-delivered exactly once after lease release");

        // 3. 新建 Cursor 目标两方向交接：方向 A（Relay 先完成真实 ID 持久化交接再公开，Workbench 无法抢占）；方向 B（Workbench 抢先占到新 ID，Relay 在 Launch 前中止并退回 Cancelled）
        string cursorWorkDir = Path.Combine(Root, "m1-cursor-dir");
        Directory.CreateDirectory(cursorWorkDir);
        string cursorSessionA = Guid.NewGuid().ToString("D");
        var CursorStoreA = new RelayStore(Path.Combine(Root, "m1-cursor-a"));
        var CursorLeasesA = new WorkbenchLeaseRegistry(CursorStoreA);
        var CursorCliA = new FakeCursorCliForM1(cursorSessionA);
        using var CursorRunnerA = new CursorRelayRunner(Path.Combine(Root, "m1-cursor-runner-a"), CursorCliA, Path.Combine(Root, "m1-cursor-outbox-a"), AutoOpenLog: () => false);
        using var CursorCoordA = new RelayCoordinator(CursorStoreA, new StubRelayBridge(), Cursor: CursorRunnerA);
        var CursorRouteA = new RelayChannel
        {
            MainInstance = PrimaryProfile, MainThreadId = "main-cur-a",
            WorkerInstance = CursorRelayRunner.Profile, WorkerThreadId = "", WorkerTitle = "新建 Cursor A",
            WorkingDirectory = cursorWorkDir, CursorCliPath = "cursor-agent.exe", CallbackCliPath = "stub.exe"
        };
        var DispatchedA = await CursorCoordA.DispatchAsync("primary", "main-cur-a", "m1-cur-a", "新建交接 A", "要求", "验收", CursorRouteA,
            Workspace: new() { Access = "read_only" });
        Check(DispatchedA.Channel.WorkerThreadId == cursorSessionA, "M1 Cursor new session id persisted");
        Check(!CursorLeasesA.TryAcquire(eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId, cursorSessionA, "wb-cur-a", out string curConflictA) && curConflictA.StartsWith("relay:", StringComparison.Ordinal),
            "M1 workbench blocked on newly created Cursor session after handoff");

        string cursorSessionB = Guid.NewGuid().ToString("D");
        var CursorStoreB = new RelayStore(Path.Combine(Root, "m1-cursor-b"));
        var CursorLeasesB = new WorkbenchLeaseRegistry(CursorStoreB);
        var CursorCliB = new FakeCursorCliForM1(cursorSessionB, CreatedId =>
        {
            // 模拟 Workbench 在 create-chat 返回瞬间先拿到该新 ID 的租约
            CursorLeasesB.TryAcquire(eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId, CreatedId, "wb-cur-preempt", out _);
        });
        using var CursorRunnerB = new CursorRelayRunner(Path.Combine(Root, "m1-cursor-runner-b"), CursorCliB, Path.Combine(Root, "m1-cursor-outbox-b"), AutoOpenLog: () => false);
        using var CursorCoordB = new RelayCoordinator(CursorStoreB, new StubRelayBridge(), Cursor: CursorRunnerB);
        var CursorRouteB = new RelayChannel
        {
            MainInstance = PrimaryProfile, MainThreadId = "main-cur-b",
            WorkerInstance = CursorRelayRunner.Profile, WorkerThreadId = "", WorkerTitle = "新建 Cursor B",
            WorkingDirectory = cursorWorkDir, CursorCliPath = "cursor-agent.exe", CallbackCliPath = "stub.exe"
        };
        bool cursorPreempted = false;
        try
        {
            await CursorCoordB.DispatchAsync("primary", "main-cur-b", "m1-cur-b", "新建交接 B", "要求", "验收", CursorRouteB,
                Workspace: new() { Access = "read_only" });
        }
        catch (WorkbenchSessionBusyException) { cursorPreempted = true; }
        finally { CursorLeasesB.Release(eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId, cursorSessionB, "wb-cur-preempt"); }
        Check(cursorPreempted && CursorCliB.PromptRunCount == 0, "M1 Cursor new session handoff aborts before prompt when workbench wins race");
        Check(CursorStoreB.FindRequest("m1-cur-b")?.State == eRelayState.Cancelled, "M1 preempted Cursor new session does not leak blocking reservation");

        // 4. M1 双向仲裁：编队短租 vs Relay worker 派发（两种到达顺序只准一方发送）
        var DualStore = new RelayStore(Path.Combine(Root, "m1-dual-relay"));
        var DualRelayBridge = new StubRelayBridge();
        using var DualCoordinator = new RelayCoordinator(DualStore, DualRelayBridge);
        var DualFormationBridge = new PausableRelayBridge();
        var DualFormationStore = new FormationStore(Path.Combine(Root, "m1-dual-formation"));
        var DualFormation = new FormationService(DualFormationStore, () => Settings,
            Notify: (Run, Prompt) => CodexInstanceManager.Program.SendFormationMessageAsync(DualFormationBridge, () => Settings, Run, Prompt, false, CancellationToken.None),
            Activate: (Run, Prompt, Token) => CodexInstanceManager.Program.SendFormationMessageAsync(DualFormationBridge, () => Settings, Run, Prompt, true, Token));
        Action<string, string> OnDualLeaseReleased = (_, _) => _ = Task.Run(() => DualFormation.ProcessResultsAsync(CancellationToken.None));
        WorkbenchLeaseRegistry.LeaseReleased += OnDualLeaseReleased;
        try
        {
            // 顺序 A：编队激活先持有短租 -> Relay 派发同一会话作 worker 必须被拦截
            var DualRunA = DualFormationStore.Create(new()
            {
                Theme = "M1 双向短租 A",
                Requirement = "需求 A",
                Context = "上下文 A",
                MemberList =
                [
                    new FormationMember { Id = "coord", Role = eFormationRole.Coordinator, DispatchMode = eFormationDispatchMode.Coordinator, DisplayName = "统筹", InstanceId = "primary", SessionId = "dual-session-a", Model = "gpt-6.2-sol", Effort = "high" },
                    new FormationMember { Id = "exec1", Role = eFormationRole.Executor, DispatchMode = eFormationDispatchMode.Session, DisplayName = "执行者", InstanceId = "second", Model = "gpt-6.2-sol", Effort = "high" }
                ]
            });
            var DualEnteredA = DualFormationBridge.PauseNextSendToRunningAsync();
            var DualActTaskA = DualFormation.ExecuteAsync("activate", JsonSerializer.SerializeToElement(new { run_id = DualRunA.Id, operation_id = "dual-act-a" }), FormationCaller.Operator(), CancellationToken.None);
            await DualEnteredA.WaitAsync(TimeSpan.FromSeconds(5));
            var DualRouteA = new RelayChannel { MainInstance = SecondProfile, MainThreadId = "main-dual-a", WorkerInstance = PrimaryProfile, WorkerThreadId = "dual-session-a", CallbackCliPath = "stub.exe" };
            bool workerBlockedBySendLease = false;
            try { await DualCoordinator.DispatchAsync("second", "main-dual-a", "dual-worker-a-1", "争抢编队短租", "要求", "验收", DualRouteA); }
            catch (WorkbenchSessionBusyException Error) when (Error.ConflictHolder.StartsWith("formation-activate:", StringComparison.Ordinal)) { workerBlockedBySendLease = true; }
            Check(workerBlockedBySendLease && DualRelayBridge.SendCount == 0, "M1 Relay worker dispatch blocked while formation holds short send lease");
            DualFormationBridge.ReleasePausedSend();
            await DualActTaskA;
            var DualDispatchedA = await DualCoordinator.DispatchAsync("second", "main-dual-a", "dual-worker-a-2", "释放后派发", "要求", "验收", DualRouteA);
            Check(DualDispatchedA.State == eRelayState.Running && DualRelayBridge.SendCount == 1, "M1 Relay worker dispatch succeeds after formation short send lease releases");

            // 顺序 B：Relay worker 预约先占 -> 编队通知同一会话必须退避且不落 DeliveryUnknown，Relay 结束后自动重投一次
            var DualRunB = DualFormationStore.Create(new()
            {
                Theme = "M1 双向短租 B",
                Requirement = "需求 B",
                Context = "上下文 B",
                MemberList =
                [
                    new FormationMember { Id = "coord", Role = eFormationRole.Coordinator, DispatchMode = eFormationDispatchMode.Coordinator, DisplayName = "统筹", InstanceId = "primary", SessionId = "dual-session-b", Model = "gpt-6.2-sol", Effort = "high" },
                    new FormationMember { Id = "exec1", Role = eFormationRole.Executor, DispatchMode = eFormationDispatchMode.Session, DisplayName = "执行者", InstanceId = "second", Model = "gpt-6.2-sol", Effort = "high" }
                ]
            });
            await DualFormation.ExecuteAsync("activate", JsonSerializer.SerializeToElement(new { run_id = DualRunB.Id, operation_id = "dual-act-b" }), FormationCaller.Operator(), CancellationToken.None);
            int sendsBeforeB = DualFormationBridge.SendToRunningCount;
            var DualRouteB = new RelayChannel { MainInstance = SecondProfile, MainThreadId = "main-dual-b", WorkerInstance = PrimaryProfile, WorkerThreadId = "dual-session-b", CallbackCliPath = "stub.exe" };
            var WorkerHoldingB = await DualCoordinator.DispatchAsync("second", "main-dual-b", "dual-worker-b-1", "先占 worker", "要求", "验收", DualRouteB);
            await DualFormation.ExecuteAsync("context", JsonSerializer.SerializeToElement(new { run_id = DualRunB.Id, requirement = "更新 B", context = "更新上下文 B", operation_id = "dual-ctx-b2" }), FormationCaller.Operator(), CancellationToken.None);
            await DualFormation.ProcessResultsAsync(CancellationToken.None);
            Check(DualFormationBridge.SendToRunningCount == sendsBeforeB, "M1 formation notify blocked while Relay holds active worker reservation");
            Check(!DualFormationStore.Get(DualRunB.Id).NotificationList.Any(Item => Item.Id == "revision/2" && Item.State == eFormationDeliveryState.DeliveryUnknown),
                "M1 formation notify deferred cleanly by Relay worker reservation without DeliveryUnknown");
            await DualCoordinator.CancelAsync(WorkerHoldingB.Id);
            for (int i = 0; i < 40; i++)
            {
                if (DualFormationStore.Get(DualRunB.Id).NotificationList.Any(Item => Item.Id == "revision/2" && Item.State == eFormationDeliveryState.Delivered)) break;
                await Task.Delay(50);
            }
            Check(DualFormationStore.Get(DualRunB.Id).NotificationList.Any(Item => Item.Id == "revision/2" && Item.State == eFormationDeliveryState.Delivered) &&
                  DualFormationBridge.SendToRunningCount == sendsBeforeB + 1,
                "M1 formation notify auto-delivered exactly once after Relay worker finishes");
        }
        finally { WorkbenchLeaseRegistry.LeaseReleased -= OnDualLeaseReleased; }

        // 5. M1 Codex CreateAsync 真实 ID 交接保护：原生已公布 ID 但创建响应尚未返回时，工作台无法抢占
        var CodexCreateStore = new RelayStore(Path.Combine(Root, "m1-codex-create"));
        var CodexCreateLeases = new WorkbenchLeaseRegistry(CodexCreateStore);
        using var CodexCreateCoord = new RelayCoordinator(CodexCreateStore, new StubRelayBridge());
        string publishedCodexId = "codex-new-" + Guid.NewGuid().ToString("N");
        var PublishedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ReleaseCreateResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var CodexCreateRoute = new RelayChannel
        {
            MainInstance = SecondProfile, MainThreadId = "main-codex-create",
            WorkerInstance = PrimaryProfile, WorkerThreadId = "", WorkerTitle = "新建 Codex", CreateTitle = "新建 Codex",
            CallbackCliPath = "stub.exe"
        };
        var CodexCreateTask = CodexCreateCoord.DispatchAsync("second", "main-codex-create", "m1-codex-new-1", "Codex 新建交接", "要求", "验收", CodexCreateRoute,
            CreateAsync: async _ =>
            {
                PublishedSignal.TrySetResult(true);
                await ReleaseCreateResponse.Task;
                return new RelayThread(publishedCodexId, "新建 Codex", "active");
            });
        await PublishedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", publishedCodexId, "wb-codex-preempt", out string createConflict) &&
              createConflict.StartsWith("relay-create:", StringComparison.Ordinal),
            "M1 workbench blocked while Codex CreateAsync is in-flight after ID became visible");
        // 编队真实发送入口在 CreateAsync 尚未返回时也必须拦截该新线程（桥发送次数为 0）
        var CreateFormBridge = new PausableRelayBridge();
        var CreateFormStore = new FormationStore(Path.Combine(Root, "m1-codex-create-form"));
        var CreateFormService = new FormationService(CreateFormStore, () => Settings,
            Notify: (Run, Prompt) => CodexInstanceManager.Program.SendFormationMessageAsync(CreateFormBridge, () => Settings, Run, Prompt, false, CancellationToken.None),
            Activate: (Run, Prompt, Token) => CodexInstanceManager.Program.SendFormationMessageAsync(CreateFormBridge, () => Settings, Run, Prompt, true, Token));
        var InFlightFormRun = CreateFormStore.Create(new()
        {
            Theme = "在建新线程编队拦截", Requirement = "R", Context = "C",
            MemberList =
            [
                new FormationMember { Id = "coord", Role = eFormationRole.Coordinator, DispatchMode = eFormationDispatchMode.Coordinator, DisplayName = "统筹", InstanceId = "primary", SessionId = publishedCodexId, Model = "gpt-6.2-sol", Effort = "high" },
                new FormationMember { Id = "exec1", Role = eFormationRole.Executor, DispatchMode = eFormationDispatchMode.Session, DisplayName = "执行者", InstanceId = "second", Model = "gpt-6.2-sol", Effort = "high" }
            ]
        });
        bool formBlockedInFlight = false;
        try { await CreateFormService.ExecuteAsync("activate", JsonSerializer.SerializeToElement(new { run_id = InFlightFormRun.Id, operation_id = "cf-1" }), FormationCaller.Operator(), CancellationToken.None); }
        catch (WorkbenchSessionBusyException Error) when (Error.ConflictHolder.StartsWith("relay-create:", StringComparison.Ordinal)) { formBlockedInFlight = true; }
        Check(formBlockedInFlight && CreateFormBridge.SendToRunningCount == 0, "M1 formation activate blocked while Codex CreateAsync is in-flight (bridge sends=0)");
        ReleaseCreateResponse.TrySetResult(true);
        var CodexCreatedItem = await CodexCreateTask;
        Check(CodexCreatedItem.Channel.WorkerThreadId == publishedCodexId && CodexCreatedItem.State == eRelayState.Running, "M1 Codex CreateAsync completed with real ID");
        Check(!CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", publishedCodexId, "wb-codex-after", out string afterCreateConflict) &&
              afterCreateConflict.StartsWith("relay:", StringComparison.Ordinal),
            "M1 workbench stays blocked seamlessly by real WorkerThreadId after CreateAsync handoff");
        Check(CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "unrelated-codex-thread", "wb-unrelated", out _),
            "M1 unrelated Codex thread is writable once CreateAsync handoff finishes");
        CodexCreateLeases.Release(eWorkbenchProviderKind.Codex, "primary", "unrelated-codex-thread", "wb-unrelated");

        // 5b. M1-2 Codex CreateAsync 受理后丢应答（DispatchUncertain 且 WorkerThreadId 为空）：新线程禁写，既有会话仍可用，核对绑定后恢复其他新线程
        string existingPreCreateId = "codex-pre-existing-1";
        string lostReplyThreadId = "codex-lost-reply-" + Guid.NewGuid().ToString("N");
        string preExistDb = Path.Combine(Root, "m1-preexist-wb.sqlite");
        using (var PreExistStore = new WorkbenchSessionStore(preExistDb))
        {
            var Now = DateTimeOffset.UtcNow;
            PreExistStore.SaveWorkspace(new("ws-pre", "Pre", Root, false, null, Now, Now));
            PreExistStore.SaveGroup(new("grp-pre", "ws-pre", eWorkbenchGroupKind.Single, "Pre", null, false, Now, Now));
            PreExistStore.SaveSeat(new("seat-pre", "grp-pre", "ws-pre", eWorkbenchProviderKind.Codex, "primary", existingPreCreateId, "既有会话", "", "", eWorkbenchSeatOwner.External, null, false, 0, Now, Now));
            var LostRoute = new RelayChannel
            {
                MainInstance = SecondProfile, MainThreadId = "main-codex-lost",
                WorkerInstance = PrimaryProfile, WorkerThreadId = "", WorkerTitle = "丢应答新建", CreateTitle = "丢应答新建",
                CallbackCliPath = "stub.exe"
            };
            bool lostThrew = false;
            try
            {
                await CodexCreateCoord.DispatchAsync("second", "main-codex-lost", "m1-codex-lost-1", "Codex 丢应答", "要求", "验收", LostRoute,
                    CreateAsync: _ => throw new IOException("模拟桌面已创建但应答丢失"));
            }
            catch (IOException) { lostThrew = true; }
            var LostTask = CodexCreateStore.FindRequest("m1-codex-lost-1")!;
            Check(lostThrew && LostTask.State == eRelayState.DispatchUncertain && LostTask.Channel.WorkerThreadId.Length == 0,
                "M1 lost-reply CreateAsync lands in DispatchUncertain with empty WorkerThreadId");
            Check(!CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", lostReplyThreadId, "wb-lost-target", out string lostConflict) &&
                  lostConflict.StartsWith("relay-uncertain-create:", StringComparison.Ordinal),
                "M1 lost-reply new thread blocked from Workbench before reconcile");
            // 编队真实发送入口在丢应答后也必须拦截该新线程（桥发送次数为 0），但对既有会话放行
            var LostFormRun = CreateFormStore.Create(new()
            {
                Theme = "丢应答新线程编队拦截", Requirement = "R", Context = "C",
                MemberList =
                [
                    new FormationMember { Id = "coord", Role = eFormationRole.Coordinator, DispatchMode = eFormationDispatchMode.Coordinator, DisplayName = "统筹", InstanceId = "primary", SessionId = lostReplyThreadId, Model = "gpt-6.2-sol", Effort = "high" },
                    new FormationMember { Id = "exec1", Role = eFormationRole.Executor, DispatchMode = eFormationDispatchMode.Session, DisplayName = "执行者", InstanceId = "second", Model = "gpt-6.2-sol", Effort = "high" }
                ]
            });
            bool formBlockedLost = false;
            try { await CreateFormService.ExecuteAsync("activate", JsonSerializer.SerializeToElement(new { run_id = LostFormRun.Id, operation_id = "cf-lost" }), FormationCaller.Operator(), CancellationToken.None); }
            catch (WorkbenchSessionBusyException Error) when (Error.ConflictHolder.StartsWith("relay-uncertain-create:", StringComparison.Ordinal)) { formBlockedLost = true; }
            Check(formBlockedLost && CreateFormBridge.SendToRunningCount == 0, "M1 formation activate blocked on lost-reply Codex thread before reconcile (bridge sends=0)");
            Check(CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", existingPreCreateId, "wb-preexisting-ok", out _),
                "M1 unrelated pre-existing session remains writable during uncertain CreateAsync");
            CodexCreateLeases.Release(eWorkbenchProviderKind.Codex, "primary", existingPreCreateId, "wb-preexisting-ok");

            await CodexCreateCoord.ReconcileAsync("second", "main-codex-lost", LostTask.Id, lostReplyThreadId, "核对绑定新线程");
            Check(!CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", lostReplyThreadId, "wb-after-reconcile", out string recConflict) &&
                  recConflict.StartsWith("relay:", StringComparison.Ordinal),
                "M1 reconciled thread stays locked by exact relay reservation");
            Check(CodexCreateLeases.TryAcquire(eWorkbenchProviderKind.Codex, "primary", "brand-new-after-reconcile", "wb-new-ok", out _),
                "M1 other new threads become writable once uncertain CreateAsync is reconciled");
            CodexCreateLeases.Release(eWorkbenchProviderKind.Codex, "primary", "brand-new-after-reconcile", "wb-new-ok");
        }

        // 6. M1-1 嵌套协作链 R -> W -> C：直属子任务 C 回传给 Running 中的父任务 W 必须成功唤醒一次，同时无关编队通知到 W 仍被互斥阻断
        var NestedStore = new RelayStore(Path.Combine(Root, "m1-nested-rwc"));
        var NestedBridge = new PausableRelayBridge();
        using var NestedCoord = new RelayCoordinator(NestedStore, NestedBridge);
        var RouteRW = new RelayChannel { MainInstance = PrimaryProfile, MainThreadId = "root-R", WorkerInstance = SecondProfile, WorkerThreadId = "worker-W", CallbackCliPath = "stub.exe" };
        var TaskRW = await NestedCoord.DispatchAsync("primary", "root-R", "rwc-rw", "父任务 RW", "要求", "验收", RouteRW,
            CrossAgentMax: 2, SessionMax: 2, WorkerLimits: new() { SessionMax = 2, CrossAgentMax = 2, SubagentMax = 1 });
        var RouteWC = new RelayChannel { MainInstance = SecondProfile, MainThreadId = "worker-W", WorkerInstance = PrimaryProfile, WorkerThreadId = "child-C", CallbackCliPath = "stub.exe" };
        var TaskWC = await NestedCoord.DispatchAsync("second", "worker-W", "rwc-wc", "子任务 WC", "要求", "验收", RouteWC,
            CrossAgentMax: 2, SessionMax: 2, SubagentMax: 1, WorkerLimits: new() { SessionMax = 1, CrossAgentMax = 1, SubagentMax = 1 });
        Check(TaskWC.ParentTaskId == TaskRW.Id, "M1 nested chain linked C.ParentTaskId == RW.Id");
        // 无关写入到 W 仍必须被 worker 预约阻断
        Check(!WorkbenchLeaseRegistry.TryAcquireExternalSend("second", "worker-W", "unrelated-formation-to-W", out string unrelatedWConflict) &&
              unrelatedWConflict == "relay-worker:" + TaskRW.Id,
            "M1 unrelated external send to running worker W still blocked");
        // 直属子任务 C 回传给 W 必须成功通过桥接发送一次
        var ReturnedWC = await NestedCoord.ReportAsync("primary", "child-C", TaskWC.Id, "completed", "子任务完成", [], WaitForNotification: true);
        Check(ReturnedWC.State == eRelayState.Returned && NestedBridge.SendToRunningCount == 1,
            $"M1 direct child C return wakes running parent W exactly once (state={ReturnedWC.State}, sends={NestedBridge.SendToRunningCount})");
    }

    private static async Task TestM2DshCancelObservationAsync(string Root, Action<bool, string> Check)
    {
        // 用本机回环假 DSH 服务验证：CancelTurnAsync 收到取消应答后继续观察，稍晚到达的原生 turn/end(cancelled) 正常收敛为 Cancelled
        HttpListener Listener;
        int port;
        for (int attempt = 0; ; attempt++)
        {
            var Tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            Tcp.Start();
            port = ((IPEndPoint)Tcp.LocalEndpoint).Port;
            Tcp.Stop();
            Listener = new HttpListener();
            Listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { Listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 10) { Listener.Close(); }
        }

        string dshHome = Path.Combine(Root, "dsh-cancel-home");
        string cwd = Path.Combine(Root, "dsh-cancel-cwd");
        Directory.CreateDirectory(Path.Combine(dshHome, "storages"));
        Directory.CreateDirectory(cwd);
        string sessionId = "session-dsh-cancel-1";
        string reqId = "req-dsh-cancel-1";
        string secretBase64Url = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        File.WriteAllText(Path.Combine(dshHome, ".credentials.yaml"),
            $"version: 1\nrecords:\n  client-connection/browser-session:\n    kind: grant\n    payload:\n      version: 1\n      secret: {secretBase64Url}\n",
            new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dshHome, "storages", "workspace.json"),
            JsonSerializer.Serialize(new
            {
                unit = new { version = 2 },
                global = new { defaultWorkspaceId = "ws-dsh-1", workspaceIds = new[] { "ws-dsh-1" }, archivedSessionIds = Array.Empty<string>() },
                tables = new { workspaces = new Dictionary<string, object> { ["ws-dsh-1"] = new { title = "Test", path = cwd, sessionIds = new[] { sessionId } } } }
            }),
            new UTF8Encoding(false));

        var EventList = new List<object>();
        var EventGate = new object();
        int asOfSeq = -1;
        bool queueOnlyMode = false;
        string? queuedItemId = null;
        string? queuedReqId = null;
        int updateQueueRemoveCount = 0;
        var PromptReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var CancelReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var QueuedPromptReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonElement QueuedContent = default;
        using var ServerCts = new CancellationTokenSource();
        var ServerTask = Task.Run(async () =>
        {
            while (!ServerCts.IsCancellationRequested)
            {
                HttpListenerContext Context;
                try { Context = await Listener.GetContextAsync().WaitAsync(ServerCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string path = Context.Request.Url?.AbsolutePath ?? "";
                        if (path == "/api/remote.mux" && Context.Request.IsWebSocketRequest)
                        {
                            var WsCtx = await Context.AcceptWebSocketAsync(null);
                            var Socket = WsCtx.WebSocket;
                            byte[] buf = new byte[8192];
                            var Receive = await Socket.ReceiveAsync(buf, ServerCts.Token);
                            using var OpenDoc = JsonDocument.Parse(buf.AsMemory(0, Receive.Count));
                            string streamId = OpenDoc.RootElement.GetProperty("streamId").GetString()!;
                            async Task SendItem(object Value)
                            {
                                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "item", streamId, value = Value });
                                await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ServerCts.Token);
                            }
                            int snapCursor;
                            object[] snapRecords;
                            lock (EventGate)
                            {
                                snapCursor = asOfSeq;
                                snapRecords = EventList.Select(Ev => (object)new { type = "event", @event = Ev }).ToArray();
                            }
                            await SendItem(new
                            {
                                type = "snapshot",
                                cursor = snapCursor,
                                records = snapRecords,
                                assistantStream = new { revision = 0 }
                            });
                            if (queueOnlyMode)
                            {
                                await Task.Delay(Timeout.Infinite, ServerCts.Token);
                                return;
                            }
                            await PromptReceived.Task.WaitAsync(ServerCts.Token);
                            object[] openingEvents;
                            lock (EventGate) { openingEvents = EventList.ToArray(); }
                            foreach (var OpeningEvent in openingEvents) await SendItem(new { type = "event", @event = OpeningEvent });
                            await CancelReceived.Task.WaitAsync(ServerCts.Token);
                            // 故意在取消 RPC 应答返回 250ms 后才发送原生 turn/end
                            await Task.Delay(250, ServerCts.Token);
                            var ev2 = new { seq = openingEvents.Length, time = DateTimeOffset.UtcNow.ToString("O"), type = "turn/end", data = new { turn = 1, reason = new { kind = "cancelled" } } };
                            lock (EventGate) { EventList.Add(ev2); asOfSeq = ev2.seq; }
                            await SendItem(new { type = "event", @event = ev2 });
                            await Task.Delay(300, ServerCts.Token);
                            if (Socket.State == WebSocketState.Open)
                                await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                            return;
                        }

                        using var Reader = new StreamReader(Context.Request.InputStream, Encoding.UTF8);
                        string body = await Reader.ReadToEndAsync();
                        using var Doc = JsonDocument.Parse(body);
                        string rpcId = Doc.RootElement.GetProperty("rpcId").GetString()!;
                        string method = Doc.RootElement.GetProperty("method").GetString()!;
                        object value;
                        switch (method)
                        {
                            case "session/list":
                                lock (EventGate)
                                    value = new { items = new[] { new { sessionId, cwd, running = false, projections = new { kind = "sequenced", asOfSeq, values = new { title = "DSH Cancel Test", inbox = new Dictionary<string, object>() } } } } };
                                break;
                            case "session/projections":
                                lock (EventGate)
                                {
                                    var Inbox = new Dictionary<string, object>();
                                    if (queuedItemId is not null && queuedReqId is not null)
                                        Inbox["queue"] = new[] { new { id = queuedItemId, source = new { rpcId = queuedReqId } } };
                                    value = new { kind = "sequenced", asOfSeq, values = new { title = "DSH Cancel Test", inbox = Inbox } };
                                }
                                break;
                            case "session/updateQueue":
                                lock (EventGate)
                                {
                                    queuedItemId = null;
                                    queuedReqId = null;
                                    updateQueueRemoveCount++;
                                }
                                value = new { updated = true };
                                break;
                            case "session/page":
                                lock (EventGate)
                                    value = new { records = EventList.Select(Ev => new { type = "event", @event = Ev }).ToArray(), hasMore = false };
                                break;
                            case "session/state":
                                value = new { running = false, active = true, queue = Array.Empty<object>(), pendingInput = Array.Empty<string>() };
                                break;
                            case "session/prompt":
                                if (queueOnlyMode)
                                {
                                    lock (EventGate)
                                    {
                                        queuedItemId = "q-item-1";
                                        var Request = Doc.RootElement.GetProperty("payload").GetProperty("args").GetProperty("request");
                                        queuedReqId = Request.GetProperty("requestId").GetString()!;
                                        QueuedContent = Request.GetProperty("content").Clone();
                                    }
                                    QueuedPromptReceived.TrySetResult(true);
                                    value = new { accepted = true };
                                    break;
                                }
                                lock (EventGate)
                                {
                                    string now = DateTimeOffset.UtcNow.ToString("O");
                                    EventList.Add(new { seq = 0, time = now, type = "turn/start", data = new { turn = 1 } });
                                    EventList.Add(new { seq = 1, time = now, type = "user/message", data = new { turn = 1, id = "u1", source = new { rpcId = reqId }, content = new[] { new { type = "text", text = "hi" } } } });
                                    foreach (string source in new[] { "agent-instructions", "runtime-context", "skill-catalog", "time-context" })
                                        EventList.Add(new { seq = EventList.Count, time = now, type = "user/message", data = new { turn = 1, source = new { kind = source } } });
                                    asOfSeq = EventList.Count - 1;
                                }
                                PromptReceived.TrySetResult(true);
                                value = new { accepted = true };
                                break;
                            case "session/cancel":
                                CancelReceived.TrySetResult(true);
                                value = new { cancelled = true };
                                break;
                            default:
                                value = new { ok = true };
                                break;
                        }
                        byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "server-response", rpcId, result = new { ok = true, value } });
                        Context.Response.ContentType = "application/json";
                        Context.Response.ContentLength64 = respBytes.Length;
                        await Context.Response.OutputStream.WriteAsync(respBytes);
                        Context.Response.Close();
                    }
                    catch { try { Context.Response.Abort(); } catch { } }
                });
            }
        });

        try
        {
            using var Provider = new DshWorkbenchProvider();
            var Settings = new ManagerSettings { Dsh = new DshSettings { HomePath = dshHome, ServerUrl = $"http://127.0.0.1:{port}" } };
            var Seat = new WorkbenchSeatSession("seat-dsh-c", "grp-dsh-c", "ws-dsh-c", eWorkbenchProviderKind.Dsh, DshRelayRunner.InstanceId,
                sessionId, "DSH 测试", "", "", eWorkbenchSeatOwner.Workbench, null, false, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var Request = new WorkbenchSendRequest(Seat.Id, reqId, "hi", "", "", cwd);
            var SendTask = Provider.SendMessageAsync(Settings, Seat, Request, _ => Task.CompletedTask, CancellationToken.None);
            await PromptReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Provider.CancelTurnAsync(Settings, Seat, reqId, CancellationToken.None);
            var Receipt = await SendTask.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Receipt.State == eWorkbenchCommandState.Cancelled, $"M2 DSH cancel continues observing native turn/end and converges to Cancelled (got {Receipt.State}: {Receipt.ErrorMessage})");

            // 同步验证：已入队尚未开始执行时，CancelRequestWithOutcomeAsync 通过 session/updateQueue 移出队列后立即返回 Cancelled（无需 turn/end）
            queueOnlyMode = true;
            string queuedId = "req-dsh-queued-cancel";
            byte[] GifList = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
            string imageId = new string('f', 32);
            string imageFolder = Path.Combine(dshHome, "attachments", Seat.Id);
            string imagePath = Path.Combine(imageFolder, imageId + ".gif");
            Directory.CreateDirectory(imageFolder);
            File.WriteAllBytes(imagePath, GifList);
            var QueuedReq = new WorkbenchSendRequest(Seat.Id, queuedId, "", "", "", cwd)
            {
                Attachments = [new(imageId, Seat.Id, "pixel.gif", "image/gif", imagePath, GifList.Length, "/attachments/" + imageId)]
            };
            var QueuedSendTask = Provider.SendMessageAsync(Settings, Seat, QueuedReq, _ => Task.CompletedTask, CancellationToken.None);
            await QueuedPromptReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(QueuedContent.GetArrayLength() == 1 && QueuedContent[0].GetProperty("type").GetString() == "image" &&
                QueuedContent[0].GetProperty("mediaType").GetString() == "image/gif" && QueuedContent[0].GetProperty("name").GetString() == "pixel.gif" &&
                Convert.FromBase64String(QueuedContent[0].GetProperty("data").GetString()!).SequenceEqual(GifList),
                "V2.1 DSH sends image-only native content with raw Base64 and MIME");
            await Provider.CancelTurnAsync(Settings, Seat, queuedId, CancellationToken.None);
            var QueuedReceipt = await QueuedSendTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(QueuedReceipt.State == eWorkbenchCommandState.Cancelled && updateQueueRemoveCount == 1,
                $"M2 DSH queued-before-start cancel removes from queue and completes immediately as Cancelled (got {QueuedReceipt.State})");
        }
        finally
        {
            ServerCts.Cancel();
            Listener.Close();
            try { await ServerTask; } catch { }
        }
    }

    private sealed class FakeWorkbenchProvider(string ValidCwd, string OtherCwd, string? ExtraValidExternalId = null, bool AutoApprove = false) : IWorkbenchProvider
    {
        private readonly TaskCompletionSource<eWorkbenchApprovalDecision> ApprovalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SendCallCount;
        public bool FailNextCreate;
        public eWorkbenchProviderKind Kind => eWorkbenchProviderKind.Codex;

        public Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation)
            => Task.FromResult(new List<WorkbenchAgentTarget>
            {
                new("codex:primary", Kind, "primary", "Fake Codex", "1", "#159C86", eWorkbenchAvailability.Ready, "在线", "gpt-6.2-sol", new() { "gpt-6.2-sol" }, new() { "high" },
                    new(eWorkbenchStreamMode.Delta, true, true, true, true, true, true, "本地测试", false))
            });

        public Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(ManagerSettings Settings, string InstanceId, string? CwdFilter, CancellationToken Cancellation)
        {
            var List = new List<WorkbenchExternalSession>
            {
                new("ext-other-project", "其他项目会话", OtherCwd, false, DateTimeOffset.UtcNow),
                new("ext-empty-cwd", "未知目录会话", "", false, DateTimeOffset.UtcNow)
            };
            if (!string.IsNullOrEmpty(ExtraValidExternalId))
                List.Add(new(ExtraValidExternalId, "目标同目录会话", ValidCwd, false, DateTimeOffset.UtcNow));
            return Task.FromResult(List);
        }

        public Task<WorkbenchExternalSession> CreateSessionAsync(ManagerSettings Settings, string InstanceId, string Title, string Cwd, string Model, string Thinking, CancellationToken Cancellation)
        {
            if (FailNextCreate)
            {
                FailNextCreate = false;
                throw new InvalidOperationException("模拟创建失败：原生服务不可用");
            }
            return Task.FromResult(new WorkbenchExternalSession("fake-ext-" + Guid.NewGuid().ToString("N"), Title, ValidCwd, false, DateTimeOffset.UtcNow));
        }

        public Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, CancellationToken Cancellation)
            => Task.FromResult(new List<WorkbenchTranscriptItem>());

        public async Task<WorkbenchCommandReceipt> SendMessageAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request, Func<WorkbenchProviderEvent, Task> OnEvent, CancellationToken Cancellation)
        {
            Interlocked.Increment(ref SendCallCount);
            string turnId = "turn-" + Request.ClientRequestId;
            await OnEvent(new(turnId, "", WorkbenchEventTypes.TurnStarted, new { }));
            await OnEvent(new(turnId, "msg-1", WorkbenchEventTypes.TextDelta, new { delta = "正在处理，" }));
            await OnEvent(new(turnId, "tool-1", WorkbenchEventTypes.ToolUpdate, new { callId = "call-1", name = "shell", inputJson = "{}", outputDelta = "chunk-A|", isError = false, status = "running" }));
            await OnEvent(new(turnId, "appr-1", WorkbenchEventTypes.ApprovalRequested, new WorkbenchApprovalDetail("appr-1", "command", "执行命令", "确认运行", "echo ok", Request.Cwd, false, null)));
            var eDecision = AutoApprove ? eWorkbenchApprovalDecision.Approve : await ApprovalGate.Task.WaitAsync(Cancellation);
            await OnEvent(new(turnId, "appr-1", WorkbenchEventTypes.ApprovalResolved, new WorkbenchApprovalDetail("appr-1", "command", "执行命令", "已处理", "echo ok", Request.Cwd, true, eDecision)));
            await OnEvent(new(turnId, "tool-1", WorkbenchEventTypes.ToolUpdate, new { callId = "call-1", name = "shell", inputJson = "{}", outputDelta = "chunk-B", isError = false, status = "completed" }));
            await OnEvent(new(turnId, "msg-1", WorkbenchEventTypes.TextDelta, new { delta = "回执完成" }));
            await OnEvent(new(turnId, "", WorkbenchEventTypes.TurnCompleted, new { }));
            return new(Request.ClientRequestId, Seat.Id, turnId, eWorkbenchCommandState.Completed, "", 0, DateTimeOffset.UtcNow);
        }

        public Task CancelTurnAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
        {
            ApprovalGate.TrySetCanceled(Cancellation);
            return Task.CompletedTask;
        }

        public Task RespondApprovalAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ApprovalId, eWorkbenchApprovalDecision Decision, CancellationToken Cancellation)
        {
            ApprovalGate.TrySetResult(Decision);
            return Task.CompletedTask;
        }

        public Task EnsureDesktopLaunchedAsync(ManagerSettings Settings, string InstanceId, CancellationToken Cancellation) => Task.CompletedTask;
        public void Dispose() { }
    }
}
