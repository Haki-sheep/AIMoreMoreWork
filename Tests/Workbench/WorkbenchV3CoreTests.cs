using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestV3PreferencesPermissionAndNoiseAsync(string Root, Action<bool, string> Check)
    {
        const string CodexSeatId = "v3-codex";
        const string AntigravitySeatId = "v3-antigravity";
        string dbPath = Path.Combine(Root, "v3-core.sqlite");
        string messagePath = $"api/v1/seats/{CodexSeatId}/messages";
        var Now = DateTimeOffset.UtcNow;
        using (var Store = new WorkbenchSessionStore(dbPath))
        using (var Codex = new ReviewProvider(Root) { SupportsPermissionMode = true })
        using (var Antigravity = new ReviewProvider(Root, eWorkbenchProviderKind.Antigravity, AntigravityRelayRunner.InstanceId))
        {
            var Leases = new WorkbenchLeaseRegistry();
            using var Gateway = new WorkbenchGatewayServer(Store, Leases, new WorkbenchGitService(), new WorkbenchTerminalService(),
                [Codex, Antigravity], () => new ManagerSettings());
            Store.SaveWorkspace(new("v3-ws", "V3", Root, false, null, Now, Now));
            SeedSeat(CodexSeatId, eWorkbenchProviderKind.Codex, "primary", "review-native-2");
            SeedSeat(AntigravitySeatId, eWorkbenchProviderKind.Antigravity, AntigravityRelayRunner.InstanceId, "review-native-3");
            Store.SaveTheme("light");
            await Gateway.StartAsync(CancellationToken.None);
            using var Http = ReviewHttp(Gateway);

            var Initial = await GetJsonAsync(Http, "api/v1/preferences");
            Check(SamePreferences(Initial.Deserialize<WorkbenchPreferences>(WorkbenchWireJson.Options), new WorkbenchPreferences(Theme: "light")),
                "V3 inherits legacy theme and supplies other defaults");
            var Bootstrap = await GetJsonAsync(Http, "api/v1/bootstrap");
            Check(Bootstrap.GetProperty("theme").GetString() == "light" && Bootstrap.GetProperty("preferences").GetProperty("theme").GetString() == "light",
                "V3 bootstrap exposes matching legacy and new preference theme");
            var TargetList = Bootstrap.GetProperty("targets").EnumerateArray().ToList();
            Check(TargetList.Single(Item => Item.GetProperty("provider").GetString() == "codex").GetProperty("capabilities").GetProperty("supportsPermissionMode").GetBoolean() &&
                !TargetList.Single(Item => Item.GetProperty("provider").GetString() == "antigravity").GetProperty("capabilities").GetProperty("supportsPermissionMode").GetBoolean(),
                "V3 targets distinguish native permission-mode support");

            var Saved = await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new
            {
                defaultPermissionMode = "ask", theme = "dark", collapseStepsByDefault = false, typewriterStreaming = false, sidebarWidth = 420, inspectorWidth = 240
            }, HttpStatusCode.OK);
            Check(SamePreferences(Saved.Deserialize<WorkbenchPreferences>(WorkbenchWireJson.Options), new WorkbenchPreferences("dark", eWorkbenchPermissionMode.Ask, false, false, 420, 240)),
                "V3 saves each preference with inclusive width boundaries");
            foreach (object Invalid in new object[]
            {
                new { theme = "light", sidebarWidth = 421 }, new { sidebarWidth = 199 }, new { inspectorWidth = 239 }, new { inspectorWidth = 561 },
                new { inspectorWidth = 333.5 }, new { defaultPermissionMode = "admin" }, new { collapseStepsByDefault = "false" }, new { typewriterStreaming = (bool?)null }
            })
                await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", Invalid, HttpStatusCode.BadRequest);
            Check(SamePreferences(Store.ReadPreferences(), Saved.Deserialize<WorkbenchPreferences>(WorkbenchWireJson.Options)), "V3 rejects invalid and partially invalid preference updates atomically");
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences", new { sidebarWidth = 275, inspectorWidth = 510 }, HttpStatusCode.OK);
            await SendReviewJsonAsync(Http, HttpMethod.Put, "api/v1/preferences/theme", new { theme = "light" }, HttpStatusCode.OK);

            string renamePath = $"api/v1/seats/{CodexSeatId}";
            var Renamed = await SendReviewJsonAsync(Http, HttpMethod.Patch, renamePath, new { title = "测试AA" }, HttpStatusCode.OK);
            Check(Renamed.GetProperty("title").GetString() == "测试AA" && Codex.RenamedList.Single() == ("review-native-2", "测试AA") &&
                Leases.CurrentHolder(eWorkbenchProviderKind.Codex, "primary", "review-native-2") is null,
                "V3 PATCH renames the bound native thread and releases the temporary lease");
            Codex.RejectRename = true;
            await SendReviewJsonAsync(Http, HttpMethod.Patch, renamePath, new { title = "未提交标题" }, HttpStatusCode.Conflict);
            Check(Store.FindSeat(CodexSeatId)!.Title == "测试AA" && Leases.CurrentHolder(eWorkbenchProviderKind.Codex, "primary", "review-native-2") is null,
                "V3 failed native rename retains local title and releases lease");
            Codex.RejectRename = false;

            foreach (var (Mode, State) in new[] { ("ask", eWorkbenchPermissionMode.Ask), ("auto", eWorkbenchPermissionMode.Auto), ("full", eWorkbenchPermissionMode.Full) })
            {
                await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath,
                    new { clientRequestId = Mode, prompt = "测试", permissionMode = Mode }, HttpStatusCode.Accepted);
                await WaitReviewCompletedAsync(Store, CodexSeatId, Mode);
                Check(Codex.LastRequest?.PermissionMode == State, "V3 forwards explicit permission mode to provider " + Mode);
            }
            await SendReviewJsonAsync(Http, HttpMethod.Post, messagePath, new { clientRequestId = "default", prompt = "默认权限" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, CodexSeatId, "default");
            Check(Codex.LastRequest?.PermissionMode == eWorkbenchPermissionMode.Full && Store.FindSeat(CodexSeatId)?.PermissionMode == eWorkbenchPermissionMode.Full,
                "V3 applies the persisted seat mode when the caller omits it");
            string antigravityPath = $"api/v1/seats/{AntigravitySeatId}/messages";
            var Unsupported = await SendReviewJsonAsync(Http, HttpMethod.Post, antigravityPath,
                new { clientRequestId = "unsupported", prompt = "测试", permissionMode = "full" }, HttpStatusCode.BadRequest);
            Check(Unsupported.GetProperty("code").GetString() == "permission_mode_not_supported" &&
                Store.FindReceipt(AntigravitySeatId, "unsupported") is null && Antigravity.SentList.Count == 0,
                "V3 desktop-managed target rejects explicit override before queue");
            await SendReviewJsonAsync(Http, HttpMethod.Post, antigravityPath, new { clientRequestId = "native-default", prompt = "测试" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, AntigravitySeatId, "native-default");
            Check(Antigravity.LastRequest?.PermissionMode is null, "V3 does not apply global permission mode to desktop-managed target");

            CheckAntigravityNoise(Check);
            Store.UpsertItem(new("legacy-noise", AntigravitySeatId, "fixture", eWorkbenchItemKind.SystemNotice,
                eWorkbenchItemStatus.Completed, "[Message] timestamp=123 sender=system", null, null, 1, Now));
            var History = await GetJsonAsync(Http, $"api/v1/seats/{AntigravitySeatId}/history");
            Check(History.GetProperty("items").EnumerateArray().Single(Item => Item.GetProperty("itemId").GetString() == "legacy-noise")
                .GetProperty("kind").GetString() == "reasoning", "V3 previously stored desktop envelopes are folded on history read");

            void SeedSeat(string Id, eWorkbenchProviderKind Provider, string InstanceId, string SessionId)
            {
                Store.SaveGroup(new(Id, "v3-ws", eWorkbenchGroupKind.Single, "分组", null, false, Now, Now));
                Store.SaveSeat(new(Id, Id, "v3-ws", Provider, InstanceId, SessionId, "原标题", "", "",
                    eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
            }
        }
        using var Reopened = new WorkbenchSessionStore(dbPath);
        Check(SamePreferences(Reopened.ReadPreferences(), new WorkbenchPreferences("light", eWorkbenchPermissionMode.Ask, false, false, 275, 510)),
            "V3 partial updates and legacy theme PUT persist all settings across restart");
    }

    private static bool SamePreferences(WorkbenchPreferences? Left, WorkbenchPreferences? Right) =>
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(Left, WorkbenchWireJson.Options),
            JsonSerializer.SerializeToNode(Right, WorkbenchWireJson.Options));

    private static void CheckAntigravityNoise(Action<bool, string> Check)
    {
        using var Steps = JsonDocument.Parse("""
            [
              {"systemMessage":{"message":"[Message] timestamp=123 sender=system priority=low\n子代理汇总正文"}},
              {"systemMessage":{"message":"Reminder: work efficiently"}},
              {"systemMessage":{"message":" <SYSTEM_MESSAGE>内部唤醒</SYSTEM_MESSAGE>"}},
              {"systemMessage":{"message":"真实状态通知"}},
              {"status":"CORTEX_STEP_STATUS_ERROR","errorMessage":{"error":{"message":"真实运行错误"}}},
              {"type":"CORTEX_STEP_TYPE_INVOKE_SUBAGENT","invokeSubagent":{"result":"真实子代理汇总"}}
            ]
            """);
        var Method = WorkbenchInternalType("AntigravityWorkbenchHistory").GetMethod("Project")!;
        var Items = (List<WorkbenchTranscriptItem>)Method.Invoke(null, ["seat", Steps.RootElement.EnumerateArray().ToList()])!;
        Check(Items.Take(3).All(Item => Item.Kind == eWorkbenchItemKind.Reasoning) && Items[0].Text.Contains("子代理汇总正文"),
            "V3 official desktop projection folds internal envelopes while preserving their contents");
        Check(Items[3] is { Kind: eWorkbenchItemKind.SystemNotice, Text: "真实状态通知" } &&
            Items[4] is { Kind: eWorkbenchItemKind.SystemNotice, Status: eWorkbenchItemStatus.Failed, Text: "真实运行错误" } &&
            Items[5].Tool?.OutputText == "真实子代理汇总", "V3 robot wakeup filtering preserves real notices, errors and child output");
    }
}
