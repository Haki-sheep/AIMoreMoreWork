using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestV3CodexAsync(string Root, Action<bool, string> Check)
    {
        string home = Directory.CreateDirectory(Path.Combine(Root, "v3-codex")).FullName;
        string localAppData = Path.Combine(home, "local-app-data");
        string cache = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        var FindDesktopCliList = typeof(CodexWorkbenchProvider).GetMethod("GetDesktopCachedCliPaths", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, IEnumerable<string>>>();
        Check(!FindDesktopCliList(localAppData).Any(), "V3 Codex works without a desktop CLI cache");
        string oldCli = Path.Combine(Directory.CreateDirectory(Path.Combine(cache, "old")).FullName, "codex.exe");
        string currentCli = Path.Combine(Directory.CreateDirectory(Path.Combine(cache, "current")).FullName, "codex.exe");
        Directory.CreateDirectory(Path.Combine(cache, "incomplete"));
        File.WriteAllText(oldCli, "");
        File.WriteAllText(currentCli, "");
        File.SetLastWriteTimeUtc(oldCli, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(currentCli, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        Check(FindDesktopCliList(localAppData).SequenceEqual(new[] { currentCli, oldCli }),
            "V3 Codex discovers desktop CLI installations newest first and skips incomplete cache entries");
        string script = Path.Combine(home, "mock-app-server.ps1");
        string log = Path.Combine(home, "rpc.jsonl");
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        File.WriteAllText(script, """
            $ErrorActionPreference = 'Stop'
            [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            $logPath = Join-Path $env:CODEX_HOME 'rpc.jsonl'
            $titlePath = Join-Path $env:CODEX_HOME 'thread-name.txt'
            $idPath = Join-Path $env:CODEX_HOME 'thread-id.txt'
            $startupMarker = Join-Path $env:CODEX_HOME 'steer-startup'
            $releaseMarker = Join-Path $env:CODEX_HOME 'steer-release'
            function Note([string]$method, $details) {
                [IO.File]::AppendAllText($logPath, ((@{method=$method; process=$PID; details=$details} | ConvertTo-Json -Compress -Depth 20) + [Environment]::NewLine))
            }
            function Send($message) {
                [Console]::WriteLine(($message | ConvertTo-Json -Compress -Depth 20))
            }
            function EndTurn([string]$thread, [string]$id, [string]$status) {
                $turn = @{id=$id; status=$status; items=@()}
                if ($status -eq 'failed') { $turn.error = @{message='expected test failure'} }
                Send @{method='turn/completed'; params=@{threadId=$thread;turn=$turn}}
            }
            $threadId = $null
            $withoutTerminal = $false
            $interruptFails = $false
            try {
                while ($null -ne ($row = [Console]::ReadLine())) {
                    $rpc = $row | ConvertFrom-Json
                    $data = $rpc.params
                    Note $rpc.method $data
                    if ($null -eq $rpc.id) { continue }
                    if ($rpc.id -eq 'fixture-user-input' -and $null -eq $rpc.method) {
                        Note 'userInput/answer' $rpc.result
                        Send @{method='serverRequest/resolved';params=@{threadId=$threadId;requestId=$rpc.id}}
                        EndTurn $threadId $turnId 'completed'
                        continue
                    }
                    $result = @{}
                    switch ($rpc.method) {
                        'initialize' { $result = @{codexHome=$env:CODEX_HOME} }
                        'model/list' { $result = @{data=@();nextCursor=$null} }
                        'account/read' {}
                        'account/rateLimits/read' {}
                        'thread/start' {
                            $threadId = 'fixture-' + $PID
                            [IO.File]::WriteAllText($idPath, $threadId)
                            $result = @{thread=@{id=$threadId;name='';cwd=$data.cwd}}
                        }
                        'thread/name/set' { [IO.File]::WriteAllText($titlePath, [string]$data.name) }
                        'thread/list' {
                            $result = @{data=@(@{id=[IO.File]::ReadAllText($idPath);name=[IO.File]::ReadAllText($titlePath);cwd=$env:CODEX_HOME});nextCursor=$null}
                        }
                        'thread/resume' {
                            $threadId = $data.threadId
                            $result = @{thread=@{id=$threadId;name=[IO.File]::ReadAllText($titlePath);cwd=$env:CODEX_HOME}}
                        }
                        'thread/read' {
                            $result = @{thread=@{id=$data.threadId;name=[IO.File]::ReadAllText($titlePath);cwd=$env:CODEX_HOME;turns=@()}}
                        }
                        'turn/start' {
                            $turnId = 'turn-' + $PID
                            $withoutTerminal = $data.input[0].text -eq 'interrupt-without-terminal'
                            $interruptFails = $data.input[0].text -eq 'cancel-failed'
                            if ($data.input[0].text -eq 'pause-before-start') {
                                [IO.File]::WriteAllText($startupMarker, $turnId)
                                while (!(Test-Path -LiteralPath $releaseMarker)) { Start-Sleep -Milliseconds 20 }
                            }
                            Send @{id=$rpc.id;result=@{turn=@{id=$turnId;status='inProgress'}}}
                            switch ($data.input[0].text) {
                                { $_ -in @('complete', 'show plan card') } {
                                    Send @{method='thread/tokenUsage/updated';params=@{threadId=$threadId;turnId=$turnId;tokenUsage=@{total=@{totalTokens=900000};last=@{totalTokens=426000;inputTokens=420000;cachedInputTokens=200000;outputTokens=6000;reasoningOutputTokens=900};modelContextWindow=1000000}}}
                                    $plan = @(@{step='Inspect project';status='inProgress'}, @{step='Run tests';status='pending'})
                                    Send @{method='turn/plan/updated';params=@{threadId=$threadId;turnId=$turnId;explanation=$null;plan=$plan}}
                                    $plan[0].status = 'completed'
                                    $plan[1].status = 'inProgress'
                                    Send @{method='turn/plan/updated';params=@{threadId=$threadId;turnId=$turnId;explanation=$null;plan=$plan}}
                                    foreach ($phase in @('commentary','final_answer')) {
                                        $answer = @{type='agentMessage';id=$phase;text='';phase=$phase}
                                        Send @{method='item/started';params=@{threadId=$threadId;turnId=$turnId;item=$answer}}
                                        Send @{method='item/agentMessage/delta';params=@{threadId=$threadId;turnId=$turnId;itemId=$phase;delta=$phase}}
                                        $answer.text = $phase
                                        Send @{method='item/completed';params=@{threadId=$threadId;turnId=$turnId;item=$answer}}
                                    }
                                    EndTurn $threadId $turnId 'completed'
                                }
                                'clear-plan' {
                                    Send @{method='turn/plan/updated';params=@{threadId=$threadId;turnId=$turnId;explanation=$null;plan=@()}}
                                    EndTurn $threadId $turnId 'completed'
                                }
                                'fail' { EndTurn $threadId $turnId 'failed' }
                                { $_ -in @('ask-choices', 'ask-and-close') } {
                                    $blocking = $_ -eq 'ask-choices'
                                    $questionId = if ($blocking) { 'fixture-user-input' } else { 987 }
                                    $questions = @(
                                        @{id='order';header='Execution';question='Which order?';options=@(@{label='In order';description='One at a time'})},
                                        @{id='secret';header='Value';question='Private input?';options=$null;isSecret=$true}
                                    )
                                    Send @{id=$questionId;method='item/tool/requestUserInput';params=@{threadId=$threadId;turnId=$turnId;itemId='native-input';questions=$questions;isBlocking=$blocking}}
                                    if (!$blocking) {
                                        Send @{method='serverRequest/resolved';params=@{threadId=$threadId;requestId=$questionId}}
                                        EndTurn $threadId $turnId 'completed'
                                    }
                                }
                            }
                            continue
                        }
                        'turn/interrupt' {
                            $tool = @{type='commandExecution';id='late-tool';status='failed';exitCode=19;aggregatedOutput='output before interruption'}
                            Send @{method='item/completed';params=@{threadId=$data.threadId;turnId=$data.turnId;item=$tool}}
                            Send @{id=$rpc.id;result=@{}}
                            if (!$withoutTerminal) {
                                $status = if ($interruptFails) { 'failed' } else { 'interrupted' }
                                EndTurn $data.threadId $data.turnId $status
                            }
                            continue
                        }
                        'turn/steer' {
                            if ($data.threadId -ne $threadId -or $data.expectedTurnId -ne $turnId) { throw 'incorrect turn/steer binding' }
                            if ($data.input[0].text -eq 'no-steer-reply') { continue }
                            Send @{id=$rpc.id;result=@{turnId=$turnId}}
                            EndTurn $threadId $turnId 'completed'
                            continue
                        }
                        'thread/unsubscribe' {
                            $result = @{status='unsubscribed'}
                            if ($withoutTerminal) {
                                Send @{id=$rpc.id;result=$result}
                                while ($true) { Start-Sleep -Seconds 1 }
                            }
                        }
                        default { throw ('unexpected mock RPC ' + $rpc.method) }
                    }
                    Send @{id=$rpc.id;result=$result}
                }
            }
            finally { Note 'stdio.closed' @{} }
            """);
        var Settings = new ManagerSettings { InstanceList = [new() { Id = "primary", Name = "Fixture", HomePath = home, IsPrimary = true }] };
        using var Provider = new CodexWorkbenchProvider(PrepareAppServer);
        ProcessStartInfo PrepareAppServer(string Home)
        {
            var Info = new ProcessStartInfo(powershell) { WorkingDirectory = Home };
            foreach (string Argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
                Info.ArgumentList.Add(Argument);
            return Info;
        }
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var Session = await Provider.CreateSessionAsync(Settings, "primary", "测试AA", home, "", "", Deadline.Token);
        var Seat = new WorkbenchSeatSession("v3-codex-seat", "v3-codex-group", "v3-codex-ws", eWorkbenchProviderKind.Codex, "primary", Session.ExternalSessionId,
            Session.Title, "", "", eWorkbenchSeatOwner.Workbench, null, false, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Check(Session.Title == "测试AA" && ReadLog().Any(Row => Method(Row) == "thread/name/set" &&
            Details(Row).GetProperty("name").GetString() == "测试AA"), "V3 Codex creates then writes native title");
        var PhaseList = new List<string?>();
        var First = await SendAsync("complete", eWorkbenchPermissionMode.Ask, Event =>
        {
            if (Event.Payload is WorkbenchTranscriptItem { Status: eWorkbenchItemStatus.Completed } Item) PhaseList.Add(Item.Phase);
            return Task.CompletedTask;
        });
        Check(PhaseList.SequenceEqual(new[] { "commentary", "final" }),
            $"Codex preserves phase markers of progress updates and final answers (got {string.Join(", ", PhaseList)}; {First.State}: {First.ErrorMessage})");
        var FirstLog = ReadLog();
        var Create = FirstLog.Single(Row => Method(Row) == "thread/start");
        var FirstTurn = FirstLog.Single(Row => Method(Row) == "turn/start");
        Check(!Details(FirstTurn).TryGetProperty("additionalContext", out _), "ordinary Codex prompts carry no MieDeck plan guidance");
        Check(First.State == eWorkbenchCommandState.Completed && ProcessId(Create) == ProcessId(FirstTurn) &&
            FirstLog.Count(Row => ProcessId(Row) == ProcessId(Create) && Method(Row) == "thread/name/set") == 2,
            "V3 Codex first send keeps blank-thread process and rewrites title after materialization");
        CheckReleased(FirstLog, ProcessId(FirstTurn));
        CheckPermissions(FirstTurn, "on-request", "user", "workspaceWrite", false);

        await Provider.RenameSessionAsync(Settings, Seat, "测试BB", Deadline.Token);
        var NativeList = await Provider.ListExternalSessionsAsync(Settings, "primary", home, Deadline.Token);
        Check(NativeList.Single() is { Title: "测试BB" } Renamed && Renamed.ExternalSessionId == Session.ExternalSessionId &&
            ReadLog().Any(Row => Method(Row) == "thread/name/set" &&
            Details(Row).GetProperty("name").GetString() == "测试BB"), "V3 native query sees renamed title");

        var Failed = await SendAsync("fail", eWorkbenchPermissionMode.Auto);
        var FailedLog = ReadLog();
        var FailedTurn = FailedLog.Last(Row => Method(Row) == "turn/start");
        Check(Failed.State == eWorkbenchCommandState.Failed && Failed.ErrorMessage == "expected test failure" &&
            ProcessId(FailedTurn) != ProcessId(FirstTurn) && FailedLog.Any(Row => ProcessId(Row) == ProcessId(FailedTurn) && Method(Row) == "thread/resume"),
            "V3 Codex later send resumes native thread in separate process and surfaces terminal failure");
        CheckReleased(FailedLog, ProcessId(FailedTurn));
        CheckPermissions(FailedTurn, "on-request", "auto_review", "workspaceWrite", false);

        var Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkbenchTranscriptItem? LateTool = null;
        var Cancellation = SendAsync("cancel", eWorkbenchPermissionMode.Full, Event =>
        {
            if (Event.EventType == WorkbenchEventTypes.TurnStarted) Started.TrySetResult();
            if (Event.Payload is WorkbenchTranscriptItem { ItemId: "late-tool" } Item) LateTool = Item;
            return Task.CompletedTask;
        });
        await Started.Task.WaitAsync(Deadline.Token);
        await Provider.CancelTurnAsync(Settings, Seat, "cancel", Deadline.Token);
        var Cancelled = await Cancellation;
        var CancelLog = ReadLog();
        var CancelTurn = CancelLog.Last(Row => Method(Row) == "turn/start");
        Check(Cancelled.State == eWorkbenchCommandState.Cancelled &&
            CancelLog.Any(Row => ProcessId(Row) == ProcessId(CancelTurn) && Method(Row) == "turn/interrupt"), "V3 Codex observes native interruption");
        Check(LateTool is { Status: eWorkbenchItemStatus.Failed, Tool.OutputText: "output before interruption" },
            "Codex preserves the tool result emitted while interrupting");
        CheckReleased(CancelLog, ProcessId(CancelTurn));
        CheckPermissions(CancelTurn, "never", "user", "dangerFullAccess", null);

        var FailingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var FailingCancellation = SendAsync("cancel-failed", eWorkbenchPermissionMode.Full, Event =>
        {
            if (Event.EventType == WorkbenchEventTypes.TurnStarted) FailingStarted.TrySetResult();
            return Task.CompletedTask;
        });
        await FailingStarted.Task.WaitAsync(Deadline.Token);
        await Provider.CancelTurnAsync(Settings, Seat, "cancel-failed", Deadline.Token);
        var FailedWhileStopping = await FailingCancellation;
        Check(FailedWhileStopping.State == eWorkbenchCommandState.Failed && FailedWhileStopping.ErrorMessage == "expected test failure",
            "Codex preserves a confirmed native failure reason while interrupting");

        var Unused = await Provider.CreateSessionAsync(Settings, "primary", "未绑定", home, "", "", Deadline.Token);
        await Provider.ReleaseUnusedSessionAsync(Settings, "primary", Unused.ExternalSessionId);
        var UnusedLog = ReadLog();
        CheckReleased(UnusedLog, ProcessId(UnusedLog.Last(Row => Method(Row) == "thread/start")));
        await CheckMissingTerminalAsync();
        await CheckSteeringAndEagerSessionAsync();
        await CheckUserInputAsync();

        async Task CheckUserInputAsync()
        {
            using var Store = new WorkbenchSessionStore(Path.Combine(home, "user-input.sqlite"));
            using var InputProvider = new CodexWorkbenchProvider(PrepareAppServer);
            using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
                new WorkbenchTerminalService(), [InputProvider], () => Settings);
            var Now = DateTimeOffset.UtcNow;
            Store.SaveWorkspace(new("input-ws", "Fixture", home, false, null, Now, Now));
            await Gateway.StartAsync(Deadline.Token);
            using var Http = ReviewHttp(Gateway);
            var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "input-ws", provider = "codex", instanceId = "primary", deferNativeSession = true }, HttpStatusCode.Created);
            string seatId = Created.GetProperty("seat").GetProperty("id").GetString()!;
            string path = $"api/v1/seats/{seatId}";
            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "ask", prompt = "ask-choices" }, HttpStatusCode.Accepted);
            using var AskDeadline = CancellationTokenSource.CreateLinkedTokenSource(Deadline.Token);
            AskDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            WorkbenchTranscriptItem? Question;
            while ((Question = Store.ListItems(seatId).FirstOrDefault(Item => Item.UserInput is not null)) is null)
                await Task.Delay(20, AskDeadline.Token);
            var Snapshot = await GetJsonAsync(Http, path + "/history");
            var Card = Snapshot.GetProperty("items").EnumerateArray().Single(Item => Item.GetProperty("kind").GetString() == "userInput");
            Check(Card.GetProperty("status").GetString() == "pending" && Question.UserInput is { FollowUp: false, Questions.Count: 2 },
                "Codex native question is available in the same turn and survives a history reload");
            string inputPath = path + "/user-inputs/" + Uri.EscapeDataString(Question.ItemId);
            await SendReviewJsonAsync(Http, HttpMethod.Post, inputPath, new { answers = new { order = "unlisted", secret = "fixture secret" } }, HttpStatusCode.BadRequest);
            var Answer = new { answers = new { order = "In order", secret = "fixture secret" } };
            using (var Response = await Http.PostAsJsonAsync(inputPath, Answer, Deadline.Token))
                Check(Response.StatusCode == HttpStatusCode.NoContent, "Codex native answer is accepted by the gateway");
            await WaitReviewCompletedAsync(Store, seatId, "ask");
            var Reply = Details(ReadLog().Last(Row => Method(Row) == "userInput/answer")).GetProperty("answers");
            Check(Reply.GetProperty("order").GetProperty("answers")[0].GetString() == "In order" &&
                Reply.GetProperty("secret").GetProperty("answers")[0].GetString() == "fixture secret" &&
                Store.ListItems(seatId).All(Item => !Item.Text.Contains("fixture secret", StringComparison.Ordinal)),
                "Codex receives exact native answer JSON and the private answer is absent from transcript");
            await SendReviewJsonAsync(Http, HttpMethod.Post, inputPath, Answer, HttpStatusCode.Conflict);

            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "close-question", prompt = "ask-and-close" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, seatId, "close-question");
            Check(Store.ListItems(seatId).Last(Item => Item.UserInput is not null).Status == eWorkbenchItemStatus.Cancelled,
                "Codex non-blocking cancellation is consumed while the user-input card is pending");

            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "with-plan", prompt = "show plan card" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, seatId, "with-plan");
            var PlanRequest = Details(ReadLog().Last(Row => Method(Row) == "turn/start"));
            var Application = PlanRequest.GetProperty("additionalContext").GetProperty("miedeck_plan");
            Check(Application.GetProperty("kind").GetString() == "application" && Application.GetProperty("value").GetString()!.Contains("结构化计划工具") &&
                PlanRequest.GetProperty("input")[0].GetProperty("text").GetString() == "show plan card" &&
                Store.ListItems(seatId).Any(Item => Item.Kind == eWorkbenchItemKind.UserMessage && Item.Text == "show plan card"),
                "explicit plan requests provide MieDeck application context and preserve the user's message");
            var PlanList = Store.ListEventsAfter(seatId, 0).Where(Event => Event.EventType == WorkbenchEventTypes.PlanUpdated)
                .Select(Event => Event.Payload.Deserialize<WorkbenchPlan>(WorkbenchWireJson.Options)!).ToList();
            Check(PlanList.Count == 2 && PlanList[0].Steps.Select(Step => Step.Id).SequenceEqual(PlanList[1].Steps.Select(Step => Step.Id)) &&
                PlanList[0].Steps.Select(Step => Step.Status).SequenceEqual(new[] { "in_progress", "pending" }) &&
                PlanList[1].Steps.Select(Step => Step.Status).SequenceEqual(new[] { "completed", "in_progress" }),
                "Codex native plan frames retain step identity while normalizing the status updates");
            var PlanHistory = await GetJsonAsync(Http, path + "/history");
            Check(PlanHistory.GetProperty("contextUsage").GetProperty("usedTokens").GetInt64() == 426000 &&
                PlanHistory.GetProperty("contextUsage").GetProperty("windowTokens").GetInt64() == 1000000,
                "context meter uses the latest native sample instead of accumulated usage");
            var DetailList = PlanHistory.GetProperty("contextUsage").GetProperty("details").EnumerateArray().ToList();
            Check(DetailList.All(Row => Row.GetProperty("group").GetString() == "最近一次请求") &&
                DetailList.Select(Row => Row.GetProperty("tokens").GetInt64()).SequenceEqual(new long[] { 420000, 200000, 6000, 900 }),
                "history preserves input and output counts with their native cache and reasoning subsets");
            Check(PlanHistory.GetProperty("plan").GetProperty("steps")[1].GetProperty("text").GetString() == "Run tests",
                "history snapshots return the latest plan after the round finishes");
            using (var Ws = new ClientWebSocket())
            {
                await Ws.ConnectAsync(new($"ws://127.0.0.1:{Gateway.BaseUri.Port}/ws/v1?token={Gateway.SessionToken}"), Deadline.Token);
                await SendWsAsync(Ws, new { type = "subscribe", seatId, afterSeq = 0 });
                var PlanSnapshot = await ReadWsUntilAsync(Ws, Frame => Frame.GetProperty("type").GetString() == "seat.snapshot", TimeSpan.FromSeconds(5));
                Check(PlanSnapshot.GetProperty("contextUsage").GetProperty("usedPercentage").GetDouble() == 42.6,
                    "reconnected inspector receives the stored context percentage");
                Check(PlanSnapshot.GetProperty("plan").Deserialize<WorkbenchPlan>(WorkbenchWireJson.Options)?.Steps.SequenceEqual(PlanList[1].Steps) == true,
                    "WebSocket snapshot restores the persisted plan");
            }
            using (var Reopened = new WorkbenchSessionStore(Path.Combine(home, "user-input.sqlite")))
                Check(Reopened.ReadPlan(seatId)?.Steps.SequenceEqual(PlanList[1].Steps) == true, "latest plan is persisted in the seat store");
            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "without-plan", prompt = "clear-plan" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, seatId, "without-plan");
            Check(!(await GetJsonAsync(Http, path + "/history")).TryGetProperty("plan", out _) &&
                Store.ListEventsAfter(seatId, 0).Last(Event => Event.EventType == WorkbenchEventTypes.PlanUpdated).Payload.GetProperty("steps").GetArrayLength() == 0,
                "an empty native plan clears both the live card and future snapshots");
        }

        async Task CheckSteeringAndEagerSessionAsync()
        {
            string dbPath = Path.Combine(home, "v31-codex.sqlite");
            using var Store = new WorkbenchSessionStore(dbPath);
            using var EagerProvider = new CodexWorkbenchProvider(PrepareAppServer);
            using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
                new WorkbenchTerminalService(), [EagerProvider], () => Settings);
            var Now = DateTimeOffset.UtcNow;
            Store.SaveWorkspace(new("eager-ws", "Fixture", home, false, null, Now, Now));
            await Gateway.StartAsync(Deadline.Token);
            using var Http = ReviewHttp(Gateway);
            var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "eager-ws", provider = "codex", instanceId = "primary", title = "空会话" }, HttpStatusCode.Created);
            var CreatedSeat = Created.GetProperty("seat").Deserialize<WorkbenchSeatSession>(WorkbenchWireJson.Options)!;
            Check(CreatedSeat.ExternalSessionId is { Length: > 0 } && CreatedSeat.Owner == eWorkbenchSeatOwner.Workbench &&
                !CreatedSeat.Running && Store.ListItems(CreatedSeat.Id).Count == 0, "V3.1 Codex creates and names an empty native session before the first message");
            var EagerLog = ReadLog();
            int creatorPid = ProcessId(EagerLog.Last(Row => Method(Row) == "thread/start"));
            CheckReleased(EagerLog, creatorPid);
            Check(EagerLog.Any(Row => Method(Row) == "thread/read" && ProcessId(Row) != creatorPid &&
                Details(Row).GetProperty("threadId").GetString() == CreatedSeat.ExternalSessionId), "V3.1 eager session title is verified on a fresh app-server");

            string path = $"api/v1/seats/{CreatedSeat.Id}";
            var Idle = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer",
                new { clientRequestId = "idle", prompt = "引导" }, HttpStatusCode.Conflict);
            Check(Idle.GetProperty("code").GetString() == "seat_not_running" && Store.FindReceipt(CreatedSeat.Id, "idle") is null,
                "V3.1 idle steering is refused before receipt");
            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages",
                new { clientRequestId = "initial", prompt = "hold" }, HttpStatusCode.Accepted);
            string? activeId;
            while ((activeId = Store.FindReceipt(CreatedSeat.Id, "initial")?.TurnId) is null || !activeId.StartsWith("turn-", StringComparison.Ordinal))
                await Task.Delay(20, Deadline.Token);
            var FollowUp = new { clientRequestId = "guidance", prompt = "请用第二种方案" };
            var Result = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer", FollowUp, HttpStatusCode.OK);
            Check(Result.GetProperty("receipt").GetProperty("turnId").GetString() == activeId &&
                Result.GetProperty("receipt").GetProperty("state").GetString() == "completed", "V3.1 steer returns the original active turn receipt");
            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer", FollowUp, HttpStatusCode.OK);
            var SteerLog = ReadLog();
            var Steer = SteerLog.Single(Row => Method(Row) == "turn/steer");
            Check(ProcessId(Steer) == ProcessId(SteerLog.Last(Row => Method(Row) == "turn/start")) &&
                Details(Steer).GetProperty("expectedTurnId").GetString() == activeId &&
                Details(Steer).GetProperty("input")[0].GetProperty("text").GetString() == FollowUp.prompt,
                "V3.1 one native steer RPC reaches the original dedicated process and exact input");
            var History = await GetJsonAsync(Http, path + "/history");
            Check(History.GetProperty("items").EnumerateArray().Count(Item => Item.GetProperty("turnId").GetString() == activeId &&
                Item.GetProperty("text").GetString() == FollowUp.prompt) == 1, "V3.1 confirmed steer is saved to transcript once");
            await WaitReviewCompletedAsync(Store, CreatedSeat.Id, "initial");

            var Starting = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages",
                new { clientRequestId = "starting", prompt = "pause-before-start" }, HttpStatusCode.Accepted);
            string startupMarker = Path.Combine(home, "steer-startup");
            while (!File.Exists(startupMarker)) await Task.Delay(20, Deadline.Token);
            var StartingError = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer",
                new { clientRequestId = "startup-steer", prompt = "暂未就绪" }, HttpStatusCode.Conflict);
            Check(Starting.GetProperty("seat").GetProperty("activeTurnId").ValueKind == JsonValueKind.Null &&
                StartingError.GetProperty("code").GetString() == "steer_turn_not_ready" &&
                Store.FindReceipt(CreatedSeat.Id, "startup-steer") is null, "V3.1 review distinguishes native startup from idle");
            File.WriteAllText(Path.Combine(home, "steer-release"), "");

            string? nextTurnId;
            while ((nextTurnId = Store.FindReceipt(CreatedSeat.Id, "starting")?.TurnId) is null ||
                !nextTurnId.StartsWith("turn-", StringComparison.Ordinal)) await Task.Delay(20, Deadline.Token);
            var Active = await GetJsonAsync(Http, path + "/history");
            var Bootstrap = await GetJsonAsync(Http, "api/v1/bootstrap");
            Check(Active.GetProperty("seat").GetProperty("activeTurnId").GetString() == nextTurnId &&
                Bootstrap.GetProperty("seats")[0].GetProperty("activeTurnId").GetString() == nextTurnId &&
                Store.ListEventsAfter(CreatedSeat.Id, 0, 201).Any(Event => Event.EventType == WorkbenchEventTypes.SeatUpdated &&
                    Event.Payload.GetProperty("activeTurnId").GetString() == nextTurnId),
                "V3.1 review exposes the native turn ID through history, bootstrap and seat.updated");

            var Stale = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer",
                new { clientRequestId = "stale-steer", expectedTurnId = activeId, prompt = "旧轮次消息" }, HttpStatusCode.Conflict);
            Check(Stale.GetProperty("code").GetString() == "steer_turn_mismatch" &&
                Store.FindReceipt(CreatedSeat.Id, "stale-steer") is null && ReadLog().Count(Row => Method(Row) == "turn/steer") == 1,
                "V3.1 review rejects a stale expectedTurnId before sending to the next original turn");

            var Unknown = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer",
                new { clientRequestId = "lost-steer", expectedTurnId = nextTurnId, prompt = "no-steer-reply" }, HttpStatusCode.BadGateway);
            Check(Unknown.GetProperty("code").GetString() == "steer_delivery_unknown" &&
                Store.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, CreatedSeat.InstanceId, CreatedSeat.ExternalSessionId!)
                    is { ClientRequestId: "lost-steer" } && Store.FindSeat(CreatedSeat.Id)!.Running,
                "V3.1 review missing native steering reply persists a delivery lock while the original turn stays active");
            var Blocked = await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/steer",
                new { clientRequestId = "blocked-steer", expectedTurnId = nextTurnId, prompt = "禁止续投" }, HttpStatusCode.Conflict);
            Check(Blocked.GetProperty("code").GetString() == "delivery_unknown_pending" &&
                Store.FindReceipt(CreatedSeat.Id, "blocked-steer") is null && ReadLog().Count(Row => Method(Row) == "turn/steer") == 2,
                "V3.1 review global delivery lock blocks following steering without a native send");
            using var Cancelled = await Http.PostAsJsonAsync(path + "/cancel", new { clientRequestId = "starting" }, Deadline.Token);
            Check(Cancelled.StatusCode == HttpStatusCode.NoContent, "V3.1 review can stop the original turn independently of a steering lock");
        }

        async Task CheckMissingTerminalAsync()
        {
            string dbPath = Path.Combine(home, "workbench.sqlite");
            const string RequestId = "interrupt-without-terminal";
            var Budget = TimeSpan.FromSeconds(2);
            using (var Store = new WorkbenchSessionStore(dbPath))
            using (var BoundedProvider = new CodexWorkbenchProvider(PrepareAppServer, Budget))
            using (var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
                new WorkbenchTerminalService(), [BoundedProvider], () => Settings))
            {
                var Now = DateTimeOffset.UtcNow;
                Store.SaveWorkspace(new(Seat.WorkspaceId, "Fixture", home, false, null, Now, Now));
                Store.SaveGroup(new(Seat.GroupId, Seat.WorkspaceId, eWorkbenchGroupKind.Single, "Fixture", null, false, Now, Now));
                Store.SaveSeat(Seat with { Title = "测试BB" });
                await Gateway.StartAsync(Deadline.Token);
                using var Http = ReviewHttp(Gateway);
                string seatPath = $"api/v1/seats/{Seat.Id}";
                await SendReviewJsonAsync(Http, HttpMethod.Post, $"{seatPath}/messages",
                    new { clientRequestId = RequestId, prompt = RequestId, permissionMode = "ask" }, HttpStatusCode.Accepted);

                string? turnId = null;
                while (true)
                {
                    var Receipt = Store.FindReceipt(Seat.Id, RequestId);
                    if (Receipt is { State: eWorkbenchCommandState.Active, TurnId: { } ActiveId } &&
                        ActiveId.StartsWith("turn-", StringComparison.Ordinal))
                    {
                        turnId = ActiveId;
                        break;
                    }
                    if (Receipt?.State is eWorkbenchCommandState.Failed or eWorkbenchCommandState.Cancelled or eWorkbenchCommandState.DeliveryUnknown)
                        throw new InvalidOperationException("V3 no-terminal fixture failed to start " + Receipt.ErrorMessage);
                    await Task.Delay(20, Deadline.Token);
                }
                int processId = int.Parse(turnId.AsSpan("turn-".Length), CultureInfo.InvariantCulture);
                using var AppServer = Process.GetProcessById(processId);
                _ = AppServer.Handle;
                Check(!AppServer.HasExited, "V3 Codex fixture is active before interrupt");

                using var ReapDeadline = CancellationTokenSource.CreateLinkedTokenSource(Deadline.Token);
                ReapDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                long cancelStartedAt = Stopwatch.GetTimestamp();
                using var Response = await Http.PostAsJsonAsync($"{seatPath}/cancel", new { clientRequestId = RequestId }, ReapDeadline.Token);
                Check(Response.StatusCode == HttpStatusCode.NoContent, "V3 Codex gateway accepts cancel for active fixture");
                var Finishing = await SendReviewJsonAsync(Http, HttpMethod.Post, seatPath + "/steer",
                    new { clientRequestId = "finishing-steer", expectedTurnId = turnId, prompt = "正在收尾" }, HttpStatusCode.Conflict);
                Check(Finishing.GetProperty("code").GetString() == "steer_turn_not_ready" &&
                    Store.FindReceipt(Seat.Id, "finishing-steer") is null, "V3.1 review steering during native cancellation is not treated as idle");
                await AppServer.WaitForExitAsync(ReapDeadline.Token);
                var ReapedAfter = Stopwatch.GetElapsedTime(cancelStartedAt);
                while (Store.FindReceipt(Seat.Id, RequestId)?.State is eWorkbenchCommandState.Active or eWorkbenchCommandState.Accepted)
                    await Task.Delay(20, ReapDeadline.Token);
                Check(Store.FindReceipt(Seat.Id, RequestId)?.State == eWorkbenchCommandState.DeliveryUnknown,
                    "V3 Codex interrupt acknowledgement without terminal remains delivery-unknown");
                var MethodList = ReadLog().Where(Row => ProcessId(Row) == processId).Select(Method).ToList();
                Check(ReapedAfter < Budget && AppServer.HasExited && MethodList.IndexOf("turn/interrupt") < MethodList.IndexOf("thread/unsubscribe") &&
                    MethodList.Contains("turn/interrupt") && !MethodList.Contains("stdio.closed"),
                    $"V3 Codex interrupts, unsubscribes and reaps within the single {Budget.TotalMilliseconds:F0} ms budget, actual {ReapedAfter.TotalMilliseconds:F0} ms");
                Console.WriteLine($"[wb] Codex shared cancellation budget {Budget.TotalMilliseconds:F0} ms, reaped after {ReapedAfter.TotalMilliseconds:F0} ms");
                Check(Store.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, Seat.InstanceId, Session.ExternalSessionId)
                    is { ClientRequestId: RequestId }, "V3 Codex process exit retains the persistent delivery lock");
            }
            using var Reopened = new WorkbenchSessionStore(dbPath);
            Check(Reopened.FindDeliveryUnknownLock(eWorkbenchProviderKind.Codex, Seat.InstanceId, Session.ExternalSessionId)
                is { ClientRequestId: RequestId }, "V3 Codex delivery lock survives gateway restart");
        }

        Task<WorkbenchCommandReceipt> SendAsync(string Prompt, eWorkbenchPermissionMode Permission,
            Func<WorkbenchProviderEvent, Task>? Observe = null) =>
            Provider.SendMessageAsync(Settings, Seat, new(Seat.Id, Prompt, Prompt, "", "", home) { PermissionMode = Permission },
                Observe ?? (_ => Task.CompletedTask), Deadline.Token);

        List<JsonElement> ReadLog() => File.ReadLines(log).Select(Line =>
        {
            using var Document = JsonDocument.Parse(Line);
            return Document.RootElement.Clone();
        }).ToList();

        void CheckReleased(List<JsonElement> LogList, int processId)
        {
            var MethodList = LogList.Where(Row => ProcessId(Row) == processId).Select(Method).ToList();
            Check(MethodList.IndexOf("thread/unsubscribe") >= 0 && MethodList[^1] == "stdio.closed",
                "V3 Codex unsubscribes and exits the dedicated process before returning");
        }

        void CheckPermissions(JsonElement Row, string Policy, string Reviewer, string Sandbox, bool? Network)
        {
            var Data = Details(Row);
            var Permissions = Data.GetProperty("sandboxPolicy");
            Check(Data.GetProperty("approvalPolicy").GetString() == Policy &&
                Data.GetProperty("approvalsReviewer").GetString() == Reviewer && Permissions.GetProperty("type").GetString() == Sandbox &&
                (Network is bool network ? Permissions.GetProperty("networkAccess").GetBoolean() == network : !Permissions.TryGetProperty("networkAccess", out _)),
                "V3 Codex sends schema-verified native permissions");
        }

        static JsonElement Details(JsonElement Row) => Row.GetProperty("details");
        static string Method(JsonElement Row) => Row.GetProperty("method").GetString()!;
        static int ProcessId(JsonElement Row) => Row.GetProperty("process").GetInt32();
    }
}
