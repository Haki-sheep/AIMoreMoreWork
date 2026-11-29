using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    #region Target cache and Git

    private static async Task TestV22TargetsAsync(string Root, Action<bool, string> Check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Root, "v22-no-git")).FullName;
        var Now = DateTimeOffset.UtcNow;
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "v22-targets.sqlite"));
        Store.SaveWorkspace(new("v22-ws", "无 Git 目录", folder, false, null, Now, Now));
        using var Provider = new ReviewProvider(folder) { TargetDetail = "cold" };
        var ProbeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ReleaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Provider.BeforeProbe = async Cancellation =>
        {
            ProbeEntered.TrySetResult(true);
            await ReleaseProbe.Task.WaitAsync(Cancellation);
        };
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [Provider], () => new ManagerSettings());
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var LoadList = Enumerable.Range(0, 6).Select(_ => GetJsonAsync(Http, "api/v1/bootstrap")).ToArray();
        await ProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(75);
        Check(Provider.ProbeCount == 1 && LoadList.All(Load => !Load.IsCompleted), "V2.2 concurrent cold bootstrap shares in-flight target probe");
        ReleaseProbe.SetResult(true);
        var ColdList = await Task.WhenAll(LoadList);
        Check(Provider.ProbeCount == 1 && ColdList.All(Item => TargetDetail(Item.GetProperty("targets")) == "cold"), "V2.2 cold listeners get the same target probe");
        Provider.BeforeProbe = null;
        Provider.TargetDetail = "changed";
        var Timer = Stopwatch.StartNew();
        var Warm = await GetJsonAsync(Http, "api/v1/bootstrap");
        Timer.Stop();
        Console.WriteLine($"[wb-cache] warm bootstrap {Timer.Elapsed.TotalMilliseconds:F1} ms");
        Check(Provider.ProbeCount == 1 && TargetDetail(Warm.GetProperty("targets")) == "cold", "V2.2 warm bootstrap reads cache");

        using var Ws = new ClientWebSocket();
        Ws.Options.Proxy = null;
        await Ws.ConnectAsync(new($"ws://127.0.0.1:{Gateway.BaseUri.Port}/ws/v1?token={Gateway.SessionToken}"), CancellationToken.None);
        var Fresh = await GetJsonAsync(Http, "api/v1/targets");
        Check(Provider.ProbeCount == 2 && TargetDetail(Fresh) == "changed", "V2.2 explicit target request refreshes cache");
        var Update = await ReadTargetUpdateAsync(Ws);
        Check(TargetDetail(Update.GetProperty("targets")) == "changed", "V2.2 explicit target request broadcasts updated targets");
        Provider.TargetDetail = "force-bootstrap";
        var Force = await GetJsonAsync(Http, "api/v1/bootstrap?refreshTargets=true");
        Check(Provider.ProbeCount == 3 && TargetDetail(Force.GetProperty("targets")) == "force-bootstrap", "V2.2 bootstrap opt-in forces a refresh");
        await ReadTargetUpdateAsync(Ws);
        using (var Content = new StringContent("""{"provider":"codex","instanceId":"primary"}""", Encoding.UTF8, "application/json"))
        using (var Launched = await Http.PostAsync("api/v1/targets/launch", Content))
            Check(Launched.StatusCode == HttpStatusCode.NoContent && Provider.ProbeCount == 4, "V2.2 target launch runs a fresh probe");
        var LaunchUpdate = await ReadTargetUpdateAsync(Ws);
        var AfterLaunch = await GetJsonAsync(Http, "api/v1/bootstrap");
        Check(TargetDetail(LaunchUpdate.GetProperty("targets")) == "launched" &&
            TargetDetail(AfterLaunch.GetProperty("targets")) == "launched", "V2.2 launch updates both WebSocket and cache");

        var Git = await GetJsonAsync(Http, "api/v1/workspaces/v22-ws/git/status");
        Check(!Git.GetProperty("isGitRepository").GetBoolean() && Git.GetProperty("fileList").GetArrayLength() == 0,
            "V2.2 non-Git workspace returns a normal empty HTTP snapshot");

        static string? TargetDetail(JsonElement Targets) => Targets[0].GetProperty("statusDetail").GetString();
        static Task<JsonElement> ReadTargetUpdateAsync(ClientWebSocket Ws) =>
            ReadWsUntilAsync(Ws, Value => Value.GetProperty("type").GetString() == "targets.updated", TimeSpan.FromSeconds(5));
    }

    #endregion

    #region Seat subagents

    private static async Task TestV22SubagentsAsync(string Root, Action<bool, string> Check)
    {
        var Now = DateTimeOffset.UtcNow;
        var Relay = new RelayStore(Path.Combine(Root, "v22-relay"));
        var Formation = new FormationStore(Path.Combine(Root, "v22-formation"));
        var Run = Formation.Create(new()
        {
            SetupOnly = true, Theme = "会话级子智能体",
            MemberList =
            [
                new() { InstanceId = "primary", DisplayName = "统筹", Role = eFormationRole.Coordinator },
                new() { InstanceId = "claude", DisplayName = "写文档", Role = eFormationRole.Executor }
            ]
        });
        using var Store = new WorkbenchSessionStore(Path.Combine(Root, "v22-seats.sqlite"));
        Store.SaveWorkspace(new("v22-ws", "子智能体", Root, false, null, Now, Now));
        Store.SaveGroup(new("v22-formation", "v22-ws", eWorkbenchGroupKind.Formation, "会话级编队", Run.Id, false, Now, Now));
        Store.SaveGroup(new("v22-single", "v22-ws", eWorkbenchGroupKind.Single, "旁边会话", null, false, Now, Now));
        const string SeatId = "v22-seat-a";
        Store.SaveSeat(new(SeatId, "v22-formation", "v22-ws", eWorkbenchProviderKind.Codex, "primary", "thread-a", "统筹", "", "",
            eWorkbenchSeatOwner.Workbench, Run.MemberList.Single(Member => Member.Role == eFormationRole.Coordinator).Id, false, 0, Now, Now));
        Store.SaveSeat(new("v22-member", "v22-formation", "v22-ws", eWorkbenchProviderKind.Claude, "claude", "member-thread", "执行 · 写文档", "", "",
            eWorkbenchSeatOwner.Formation, Run.MemberList.Single(Member => Member.Role == eFormationRole.Executor).Id, false, 0, Now, Now));
        Store.SaveSeat(new("v22-seat-b", "v22-single", "v22-ws", eWorkbenchProviderKind.Codex, "primary", "thread-b", "另一个会话", "", "",
            eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        Store.SaveSeat(new("v22-seat-unbound", "v22-single", "v22-ws", eWorkbenchProviderKind.Codex, "primary", null, "尚未绑定", "", "",
            eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now));
        SaveRelay("ours", "primary", "thread-a", eRelayState.Running);
        SaveRelay("ours-finished", "primary", "thread-a", eRelayState.Accepted, "completed");
        SaveRelay("other-thread", "primary", "thread-b", eRelayState.Accepted, "completed");
        SaveRelay("other-instance-same-thread", "another", "thread-a", eRelayState.Running);
        SaveRelay("empty-thread", "primary", "", eRelayState.Running);
        var Spawn = CodexItem("""
            {"type":"collabAgentToolCall","id":"spawn-1","tool":"spawnAgent","status":"completed","prompt":"核对后端接口","senderThreadId":"thread-a","receiverThreadIds":["child-a"],"agentsStates":{"child-a":{"status":"running"}}}
            """, 1);
        Check(Spawn.Tool?.Name == "spawn_agent" && Spawn.Tool.InputJson.Contains("senderThreadId") && Spawn.Tool.OutputText.Length == 0,
            "V2.2 Codex spawn preserves child link and prompt");
        Store.UpsertItem(Spawn);
        Store.UpsertItem(CodexItem("""
            {"type":"collabAgentToolCall","id":"foreign-spawn","tool":"spawnAgent","status":"completed","prompt":"其他根线程","senderThreadId":"thread-b","receiverThreadIds":["child-b"],"agentsStates":{"child-b":{"status":"running"}}}
            """, 2));
        Store.UpsertItem(new("v22-task-create", SeatId, "turn-a", eWorkbenchItemKind.ToolCall, eWorkbenchItemStatus.Completed,
            "普通工具", new("v22-task-create", "commandExecution", "{}", "shell", false), null, 3, Now));
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(Relay), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [], () => new ManagerSettings(), Relay: Relay, Formations: Formation);
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        var Before = await ReadCardsAsync(SeatId);
        Check(Before.SeatId == SeatId && Before.TotalCount == 4 && Before.RunningCount == 2 &&
            Before.Cards.Select(Card => Card.Id).ToHashSet(StringComparer.Ordinal).SetEquals(["native:spawn-1", "relay:ours", "relay:ours-finished", "formation:v22-member"]),
            "V2.2 subagents require exact seat, instance and native session keys");
        var Child = Before.Cards.Single(Card => Card.Source == eWorkbenchSubagentSource.Native);
        Check(Child.State == eWorkbenchSubagentCardState.Running && Child.Detail == "核对后端接口",
            "V2.2 completed spawn tool leaves child running");
        var MemberCard = Before.Cards.Single(Card => Card.Source == eWorkbenchSubagentSource.Formation);
        Check(MemberCard.SeatId == "v22-member" && MemberCard.AgentName == "写文档" && MemberCard.AvatarUrl == "/avatars/claude.png" &&
            MemberCard.Detail.Contains("执行"), "V2.2 formation member is linked to exact peer seat and role");
        var Wait = CodexItem("""
            {"type":"collabAgentToolCall","id":"wait-1","tool":"wait","status":"completed","senderThreadId":"thread-a","receiverThreadIds":["child-a"],"agentsStates":{"child-a":{"status":"completed","message":"接口验证通过"}}}
            """, 4);
        Check(Wait.Tool?.OutputText == "接口验证通过", "V2.2 Codex collab result becomes tool output");
        Store.UpsertItem(Wait);
        var After = await ReadCardsAsync(SeatId);
        Check(After.TotalCount == 4 && After.RunningCount == 1 &&
            After.Cards.Single(Card => Card.Id == Child.Id) is { State: eWorkbenchSubagentCardState.Completed, OutputPreview: "接口验证通过" },
            "V2.2 wait updates the same agent card and preserves output");
        var Other = await ReadCardsAsync("v22-seat-b");
        Check(Other.Cards.Single().Id == "relay:other-thread" && (await ReadCardsAsync("v22-seat-unbound")).TotalCount == 0,
            "V2.2 unrelated and unbound seats get only their own cards");

        async Task<WorkbenchSeatSubagentsResponse> ReadCardsAsync(string Id) =>
            (await GetJsonAsync(Http, $"api/v1/seats/{Id}/subagents")).Deserialize<WorkbenchSeatSubagentsResponse>(WorkbenchWireJson.Options)!;

        WorkbenchTranscriptItem CodexItem(string Source, long Seq)
        {
            using var Document = JsonDocument.Parse(Source);
            var Type = typeof(WorkbenchRuntime).Assembly.GetType("CodexInstanceManager.Workbench.CodexWorkbenchStream", true)!;
            var Item = (WorkbenchTranscriptItem)Type.GetMethod("ReadItem")!.Invoke(null,
                [Document.RootElement, SeatId, "turn-a", true, Now.AddSeconds(Seq)])!;
            return Item with { Seq = Seq };
        }

        void SaveRelay(string Id, string InstanceId, string ThreadId, eRelayState State, string Outcome = "")
            => Relay.Save(new()
            {
                Id = Id, RequestKey = Id, Title = Id, State = State, Outcome = Outcome,
                Channel = new() { MainInstance = new() { Id = InstanceId }, MainThreadId = ThreadId, WorkerInstance = new() { Id = "dsh", Name = "DSH" } }
            });
    }

    #endregion

    #region Quota projection

    private static void TestV22Quota(Action<bool, string> Check)
    {
        var Now = DateTimeOffset.UtcNow;
        var Type = typeof(WorkbenchRuntime).Assembly.GetType("CodexInstanceManager.Workbench.WorkbenchQuotaReader", true)!;
        var Codex = (WorkbenchTargetQuota)Type.GetMethod("ReadCodex")!.Invoke(null,
        [
            Read("""{"account":{"type":"chatgpt","planType":"prolite","email":"fixture@example.invalid"}}"""),
            Read("""
                {"rateLimits":{"primary":{"usedPercent":5,"windowDurationMins":300}},
                 "rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":72,"windowDurationMins":10080,"resetsAt":1796181931},
                 "secondary":{"usedPercent":90,"windowDurationMins":300}}}}
                """), Now
        ])!;
        Check(Codex.PlanName == "Pro" && Codex.PrimaryPercent == 28 && Codex.Windows.Count == 2 &&
            Codex.Windows.Single(Window => Window.Label == "5h").RemainingPercent == 10 &&
            Codex.Windows.Single(Window => Window.Label == "Weekly").ResetAt == DateTimeOffset.FromUnixTimeSeconds(1796181931) &&
            !JsonSerializer.Serialize(Codex, WorkbenchWireJson.Options).Contains("fixture@example"), "V2.2 Codex duration, remaining percent, epoch and safe quota shape");
        var Ag = (WorkbenchTargetQuota)Type.GetMethod("ReadAntigravity")!.Invoke(null,
        [
            Read("""{"userTier":{"name":"Google AI Pro"},"planStatus":{"planInfo":{"planName":"Pro"}}}"""),
            Read("""
                {"response":{"groups":[{"displayName":"Gemini Models","buckets":[
                  {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.51737195,"resetTime":"2026-12-03T07:09:42Z"},
                  {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.826092},
                  {"bucketId":"disabled","window":"weekly","remainingFraction":0,"disabled":true},
                  {"bucketId":"monetary","window":"weekly","remainingAmount":0}]}],
                  "buckets":[{"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.51737195},
                  {"bucketId":"legacy","window":"5h","remainingFraction":0}]}}
                """), default(JsonElement), Now
        ])!;
        Check(Ag.PlanName == "Google AI Pro" && Ag.PrimaryPercent == 52 && Ag.Windows.Count == 3 &&
            Ag.Windows.Single(Window => Window.Label == "Weekly") is { RemainingPercent: 52, Group: "Gemini Models" } &&
            Ag.Windows.Any(Window => Window is { Label: "5h", RemainingPercent: 83 }) &&
            Ag.Windows.Any(Window => Window.RemainingPercent == 0), "V2.2 Antigravity groups real windows, deduplicates, and keeps explicit zero");
        var Fallback = (WorkbenchTargetQuota)Type.GetMethod("ReadAntigravity")!.Invoke(null,
        [
            Read("""{"planStatus":{"planInfo":{"planName":"Pro"}}}"""), default(JsonElement),
            Read("""
                {"clientModelConfigs":[{"modelId":"model-high","label":"Model High","quotaInfo":{"remainingFraction":0.45}},
                 {"modelId":"model-low","label":"Model Low","quotaInfo":{"remainingFraction":0.45}}],
                 "groupedModels":{"model":{"displayName":"Model","supportedThinkingLevels":[{"thinkingSuffix":"high"},{"thinkingSuffix":"low"}]}}}
                """), Now
        ])!;
        Check(Fallback.PlanName == "Pro" && Fallback.PrimaryPercent == 45 &&
            Fallback.Windows.Single() is { Label: "模型额度", Group: "Model" }, "V2.2 Antigravity fallback does not infer an undocumented period");
        Check(Type.GetMethod("ReadCodex")!.Invoke(null, [default(JsonElement), default(JsonElement), Now]) is null,
            "V2.2 missing quota data stays absent");

        static JsonElement Read(string Source)
        {
            using var Document = JsonDocument.Parse(Source);
            return Document.RootElement.Clone();
        }
    }
    private static string ReadQuotaLabel(JsonElement Value, string Name) =>
        Value.TryGetProperty(Name, out var Field) && Field.ValueKind == JsonValueKind.String ? Field.GetString()! : "";

    #endregion
}
