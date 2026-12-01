using System.Net.Http;
using System.Text;
using System.Text.Json;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    internal static async Task TestLocalAgentLiveAsync(string Instance, string Cwd, string? ExternalId)
    {
        if (Instance is not (OpenCodeWorkbenchProvider.Instance or DevinWorkbenchProvider.Instance))
            throw new ArgumentException("Expected opencode or devin");
        string root = Directory.CreateTempSubdirectory("MmLocalAgentLive-").FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var settings = new ManagerSettings();
            settings.InstanceList.Add(new() { Id = "fixture", HomePath = root, IsPrimary = true });
            IWorkbenchProvider provider = Instance == OpenCodeWorkbenchProvider.Instance
                ? new OpenCodeWorkbenchProvider() : new DevinWorkbenchProvider();
            using var store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
            using var gateway = new WorkbenchGatewayServer(store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
                new WorkbenchTerminalService(), [provider], () => settings, Port: 0);
            await gateway.StartAsync(deadline.Token);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchProtocol.TokenHeader, gateway.SessionToken);
            var target = (await provider.ProbeTargetsAsync(settings, deadline.Token)).Single();
            if (target.Availability != eWorkbenchAvailability.Ready) throw new InvalidOperationException(target.StatusDetail);
            string workspaceId = (await PostJsonAsync(http, "api/v1/workspaces", new { name = "Local agent live", rootPath = Cwd }))
                .GetProperty("id").GetString()!;
            if (ExternalId is not null)
                await RunSeatAsync(ExternalId, "Attached live");
            await RunSeatAsync(null, "MieDeck acceptance 7F3A");
            await RunRelayAsync();

            async Task RunSeatAsync(string? Id, string Title)
            {
                var response = await PostJsonAsync(http, "api/v1/groups", new
                {
                    workspaceId, title = Title, provider = Instance, instanceId = Instance,
                    externalSessionId = Id, deferNativeSession = true
                });
                string seatId = response.GetProperty("seat").GetProperty("id").GetString()!;
                string marker = "CHECK-" + Guid.NewGuid().ToString("N")[..8];
                var request = new { clientRequestId = Guid.NewGuid().ToString("N"),
                    prompt = "只回复 " + marker + "。不要调用工具，不修改文件。" };
                string path = $"api/v1/seats/{seatId}/messages";
                await PostJsonAsync(http, path, request);
                await PostJsonAsync(http, path, request);
                while (store.FindReceipt(seatId, request.clientRequestId)?.State is
                    null or eWorkbenchCommandState.Queued or eWorkbenchCommandState.Accepted or eWorkbenchCommandState.Active)
                    await Task.Delay(200, deadline.Token);
                var receipt = store.FindReceipt(seatId, request.clientRequestId)!;
                var seat = store.FindSeat(seatId)!;
                if (receipt.State != eWorkbenchCommandState.Completed || seat.ExternalSessionId is null ||
                    Id is not null && seat.ExternalSessionId != Id)
                    throw new InvalidOperationException(receipt.State + " " + receipt.ErrorMessage);
                var history = await provider.LoadHistoryAsync(settings, seat, deadline.Token);
                if (history.Count(item => item.Kind == eWorkbenchItemKind.UserMessage && item.Text.Contains(request.prompt, StringComparison.Ordinal)) != 1 ||
                    !history.Any(item => item.Kind == eWorkbenchItemKind.AssistantMessage && item.Text.Contains(marker, StringComparison.Ordinal)))
                    throw new InvalidDataException("原生记录缺少唯一的请求或回复");
                Console.WriteLine($"PASS {Instance} Workbench {(Id is null ? "new" : "attached")} {seat.ExternalSessionId}; reply={marker}; duplicate count=1");
            }

            async Task RunRelayAsync()
            {
                var relayStore = new RelayStore(Path.Combine(root, "relay.sqlite"));
                using var coordinator = new RelayCoordinator(relayStore, new StubRelayBridge(), EnableLocalAgents: true);
                var agents = new AgentManagementService(relayStore, coordinator, new ReviewCatalog(Cwd), "", () => settings);
                string pipe = "MmLocalAgentLive-" + Guid.NewGuid().ToString("N");
                using var host = new RelayHost(coordinator, pipe, agents);
                var args = JsonSerializer.SerializeToElement(new
                {
                    request_id = "local-live", instance = Instance, create_title = "MieDeck Relay acceptance 7F3A",
                    cwd = Cwd, title = "只读验收", instructions = "不调用工具，不修改文件。回报 outcome 为 completed，summary 精确填写 RELAY-7F3A，artifacts 为空。",
                    acceptance = "摘要 RELAY-7F3A", workspace = new { access = "read_only" }, timeout_minutes = 2
                });
                var instances = await McpAsync("agent_instances", new { });
                if (!instances.EnumerateArray().Any(row => row.GetProperty("id").GetString() == Instance))
                    throw new InvalidDataException("MCP 未列出本机执行端");
                string requestFile = Path.Combine(root, "request.json");
                await File.WriteAllTextAsync(requestFile, args.GetRawText(), deadline.Token);
                using var cliOutput = new MemoryStream();
                using var cliError = new StringWriter();
                int exit = await AgentCli.RunAsync(["start", "--json-file", requestFile, "--caller-instance", "fixture",
                    "--caller-thread", "caller"], Stream.Null, cliOutput, cliError, Environment.ProcessPath!, deadline.Token,
                    pipe, () => settings);
                if (exit != 0) throw new InvalidOperationException(cliError.ToString());
                using var cliResult = JsonDocument.Parse(cliOutput.ToArray());
                string taskId = cliResult.RootElement.GetProperty("task_id").GetString()!;
                if ((await McpAsync("agent_start", args)).GetProperty("task_id").GetString() != taskId)
                    throw new InvalidDataException("相同请求返回了不同任务");
                var item = relayStore.Get(taskId);
                while (item.State is eRelayState.Running or eRelayState.Sending or eRelayState.Returning)
                {
                    await Task.Delay(200, deadline.Token);
                    item = relayStore.Get(taskId);
                }
                if (item.Outcome != "completed" || item.Result != "RELAY-7F3A")
                    throw new InvalidOperationException("真实回报未通过 " + item.State + " " + item.Result);
                await McpAsync("agent_task", new { task_id = taskId });
                Console.WriteLine($"PASS {Instance} CLI/MCP start and structured report task={taskId}; session={item.Channel.WorkerThreadId}; duplicate task ID stable");

                async Task<JsonElement> McpAsync(string Name, object Arguments)
                {
                    string request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call",
                        @params = new { name = Name, arguments = Arguments } }) + "\n";
                    using var input = new MemoryStream(Encoding.UTF8.GetBytes(request));
                    using var output = new MemoryStream();
                    await RelayMcp.RunAsync("fixture", input, output, deadline.Token, pipe, BoundThreadId: "caller");
                    using var rpc = JsonDocument.Parse(output.ToArray());
                    var result = rpc.RootElement.GetProperty("result");
                    string body = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                    if (result.GetProperty("isError").GetBoolean()) throw new InvalidOperationException(body);
                    using var data = JsonDocument.Parse(body);
                    return data.RootElement.Clone();
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
