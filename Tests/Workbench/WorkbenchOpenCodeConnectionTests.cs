using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestOpenCodeConnectionAsync(string Root, Action<bool, string> Check)
    {
        string fixture = Directory.CreateDirectory(Path.Combine(Root, "opencode-connection")).FullName;
        using var service = new FakeOpenCodeService();
        string credentialPath = Path.Combine(fixture, "connection.dat");
        var cli = new FakeOpenCodeCli(service.Server, service.PairingCode);
        var options = new OpenCodeConnectionOptions
        {
            CredentialPath = credentialPath,
            ReadEnvironment = _ => null,
            LocateCli = _ => Task.FromResult<IOpenCodeCli?>(cli)
        };

        using (var provider = new OpenCodeWorkbenchProvider(options))
        {
            var initial = await provider.ReadConnectionStatusAsync(CancellationToken.None);
            Check(initial.State == "notPaired" && initial.ServerSource == "cli" && initial.CanAutoPair &&
                initial.CliManagesServer && !initial.HasCredential,
                "OpenCode status discovers the CLI service without inventing a credential");

            var connected = await provider.ConnectAsync(null, null, CancellationToken.None);
            Check(connected.State == "ready" && connected.ServerSource == "saved" && connected.CredentialSource == "saved" &&
                connected.Version == "2.4.1" && connected.PairedAt is not null && File.Exists(credentialPath),
                "OpenCode automatic pairing verifies and persists a bound credential");
            Check(service.SawExpectedAuthorization,
                "OpenCode verification sends the newly paired token only as the bound service credential");
        }

        byte[] protectedBytes = File.ReadAllBytes(credentialPath);
        Check(!protectedBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(service.Token)).Equals(0) &&
            protectedBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(service.Token)) < 0,
            "OpenCode credential file never stores the token in plain text");

        var savedOnlyOptions = new OpenCodeConnectionOptions
        {
            CredentialPath = credentialPath,
            ReadEnvironment = _ => null,
            LocateCli = _ => Task.FromResult<IOpenCodeCli?>(null)
        };
        using var savedProvider = new OpenCodeWorkbenchProvider(savedOnlyOptions);
        var restored = await savedProvider.ReadConnectionStatusAsync(CancellationToken.None);
        Check(restored.State == "ready" && restored.ServerSource == "saved" && restored.CredentialSource == "saved" &&
            !restored.CanAutoPair,
            "OpenCode saved binding reconnects without environment variables or a CLI");

        string manualCredentialPath = Path.Combine(fixture, "manual-connection.dat");
        using var manualProvider = new OpenCodeWorkbenchProvider(new OpenCodeConnectionOptions
        {
            CredentialPath = manualCredentialPath,
            ReadEnvironment = _ => null,
            LocateCli = _ => Task.FromResult<IOpenCodeCli?>(null)
        });
        string pairingLink = new Uri(service.Server, "auth/connect/" + service.PairingCode).AbsoluteUri;
        var manual = await manualProvider.ConnectAsync(service.Server.AbsoluteUri, pairingLink, CancellationToken.None);
        Check(manual.State == "ready" && manual.Server == service.Server.AbsoluteUri,
            "OpenCode manual service address accepts a same-origin one-time pairing link");

        try
        {
            await manualProvider.ConnectAsync(service.Server.AbsoluteUri,
                new Uri(new Uri("http://127.0.0.1:1/"), "auth/connect/" + service.PairingCode).AbsoluteUri,
                CancellationToken.None);
            throw new Exception("mismatched pairing link unexpectedly accepted");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message.Contains("不一致", StringComparison.Ordinal), "OpenCode rejects a pairing link for another service");
        }

        using var store = new WorkbenchSessionStore(Path.Combine(fixture, "workbench.sqlite"));
        using var gateway = new WorkbenchGatewayServer(store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), [savedProvider], () => new CodexInstanceManager.ManagerSettings());
        await gateway.StartAsync(CancellationToken.None);
        using var http = ReviewHttp(gateway);
        var status = await GetJsonAsync(http, "api/v1/settings/opencode");
        Check(status.GetProperty("state").GetString() == "ready" && status.GetProperty("serverSource").GetString() == "saved" &&
            !status.GetRawText().Contains(service.Token, StringComparison.Ordinal) &&
            !status.GetRawText().Contains(service.PairingCode, StringComparison.Ordinal),
            "OpenCode gateway exposes redacted structured connection status");
        var invalid = await SendReviewJsonAsync(http, HttpMethod.Post, "api/v1/settings/opencode/connect",
            new { server = "https://example.com/" }, HttpStatusCode.BadRequest);
        Check(invalid.GetProperty("code").GetString() == "invalid_server",
            "OpenCode gateway rejects non-loopback service addresses with a structured error");

        string corruptPath = Path.Combine(fixture, "corrupt-connection.dat");
        File.WriteAllBytes(corruptPath, [1, 2, 3, 4]);
        using var corruptProvider = new OpenCodeWorkbenchProvider(new OpenCodeConnectionOptions
        {
            CredentialPath = corruptPath,
            ReadEnvironment = _ => null,
            LocateCli = _ => Task.FromResult<IOpenCodeCli?>(null)
        });
        var corrupt = await corruptProvider.ReadConnectionStatusAsync(CancellationToken.None);
        Check(corrupt.State == "notPaired" && corrupt.StatusDetail.Contains("已保存凭据不可用", StringComparison.Ordinal),
            "OpenCode corrupt saved credential degrades to not-paired without deleting the file");

        using var rowDocument = JsonDocument.Parse("""
            {"id":"assistant-1","type":"assistant","time":{"created":1},"content":[
              {"type":"tool","id":"tool-1","name":"edit","state":{"status":"running","title":"编辑文件","input":{"filePath":"D:/work/App.cs"}}},
              {"type":"text","text":"正在处理"}
            ]}
            """);
        var assistantItems = typeof(OpenCodeWorkbenchProvider).GetMethod("AssistantItems", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [rowDocument.RootElement, "seat-1", "turn-1"]) as IEnumerable<WorkbenchTranscriptItem>;
        var toolItem = assistantItems!.Single(item => item.Kind == eWorkbenchItemKind.ToolCall);
        Check(toolItem.Status == eWorkbenchItemStatus.Running && toolItem.Tool!.Name == "edit" &&
            toolItem.Tool.InputJson.Contains("D:/work/App.cs", StringComparison.Ordinal) &&
            assistantItems!.Any(item => item.Kind == eWorkbenchItemKind.AssistantMessage && item.Text == "正在处理"),
            "OpenCode message parts project live tool activity alongside assistant text");
    }

    private sealed class FakeOpenCodeCli(Uri Service, string Code) : IOpenCodeCli
    {
        public string Path { get; } = "fixture-opencode-cli.exe";
        public Task<Uri> ReadServiceAddressAsync(CancellationToken Cancellation) => Task.FromResult(Service);
        public Task<string> CreatePairingCodeAsync(CancellationToken Cancellation) => Task.FromResult(Code);
    }

    private sealed class FakeOpenCodeService : IDisposable
    {
        private readonly HttpListener Listener;
        private readonly CancellationTokenSource Stop = new();
        private readonly Task Loop;
        public readonly string PairingCode = "fixture-pairing-code";
        public readonly string Token = "fixture-opencode-token";
        public volatile bool SawExpectedAuthorization;
        public Uri Server { get; }

        public FakeOpenCodeService()
        {
            int port;
            var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            Server = new Uri($"http://127.0.0.1:{port}/");
            Listener = new HttpListener();
            Listener.Prefixes.Add(Server.AbsoluteUri);
            Listener.Start();
            Loop = Task.Run(serve);
        }

        private async Task serve()
        {
            while (!Stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await Listener.GetContextAsync().WaitAsync(Stop.Token); }
                catch { break; }
                _ = Task.Run(() => handle(context));
            }
        }

        private void handle(HttpListenerContext context)
        {
            try
            {
                string path = context.Request.Url?.AbsolutePath ?? "";
                if (path == "/auth/connect/" + PairingCode)
                {
                    write(context, HttpStatusCode.OK, new { token = Token });
                    return;
                }
                if (path.StartsWith("/auth/connect/", StringComparison.Ordinal))
                {
                    write(context, HttpStatusCode.BadRequest, new { error = "invalid" });
                    return;
                }
                if (path == "/api/info")
                {
                    string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + Token));
                    if (context.Request.Headers["Authorization"] == expected)
                    {
                        SawExpectedAuthorization = true;
                        write(context, HttpStatusCode.OK, new { version = "2.4.1" });
                    }
                    else
                    {
                        write(context, HttpStatusCode.Unauthorized, new { error = "unauthorized" });
                    }
                    return;
                }
                write(context, HttpStatusCode.NotFound, new { error = "not-found" });
            }
            catch { try { context.Response.Abort(); } catch { } }
        }

        private static void write(HttpListenerContext context, HttpStatusCode status, object value)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            context.Response.StatusCode = (int)status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.OutputStream.Close();
        }

        public void Dispose()
        {
            Stop.Cancel();
            try { Listener.Stop(); } catch { }
            try { Loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            Stop.Dispose();
        }
    }
}
