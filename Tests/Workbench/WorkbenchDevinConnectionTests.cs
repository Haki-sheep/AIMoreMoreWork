using System.Diagnostics;
using System.Net;
using System.Text.Json;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestDevinConnectionAsync(string Root, Action<bool, string> Check)
    {
        string fixture = Directory.CreateDirectory(Path.Combine(Root, "devin-connection")).FullName;
        var cli = new FakeDevinCli(fixture, SlowLogin: false);
        int acpProbes = 0;
        var options = DevinOptions(cli, _ => null, async _ =>
        {
            acpProbes++;
            await Task.CompletedTask;
            return new DevinAcpProbeResult(true, "3000.15.14");
        });

        using (var provider = new DevinWorkbenchProvider(options))
        {
            var initial = await provider.ReadConnectionStatusAsync(CancellationToken.None);
            Check(initial.State == "needsLogin" && initial.Availability == eWorkbenchAvailability.NeedsLogin &&
                initial.CanLogin && initial.Version == "3000.15.14" && acpProbes == 0,
                "Devin status detects CLI login requirement without starting ACP");
            Check(initial.LoginCommand.Contains("auth login", StringComparison.Ordinal) && !initial.ManualTokenSupported,
                "Devin status exposes only the official login command fallback");

            var started = await provider.LoginAsync(CancellationToken.None);
            Check(started.State is "loginPending" or "ready", "Devin login starts as an asynchronous browser flow");
            var ready = await WaitDevinStateAsync(provider, "ready");
            Check(ready.LoggedIn && ready.CredentialSource == "cli" && ready.Availability == eWorkbenchAvailability.Ready &&
                ready.Version == "3000.15.14" && cli.LoginStartCount == 1,
                "Devin login completion is verified through auth status before reporting ready");
            Check(acpProbes > 0, "Devin starts ACP only after a CLI credential is available");

            using var store = new WorkbenchSessionStore(Path.Combine(fixture, "workbench.sqlite"));
            using var gateway = new WorkbenchGatewayServer(store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
                new WorkbenchTerminalService(), [provider], () => new CodexInstanceManager.ManagerSettings());
            await gateway.StartAsync(CancellationToken.None);
            using var http = ReviewHttp(gateway);
            var status = await GetJsonAsync(http, "api/v1/settings/devin");
            Check(status.GetProperty("state").GetString() == "ready" && status.GetProperty("cliSource").GetString() == "fixture" &&
                status.GetProperty("credentialSource").GetString() == "cli" && !status.GetRawText().Contains("credentials.toml", StringComparison.OrdinalIgnoreCase),
                "Devin gateway exposes structured redacted connection status");
            var refreshed = await SendReviewJsonAsync(http, HttpMethod.Post, "api/v1/settings/devin/refresh", new { }, HttpStatusCode.OK);
            Check(refreshed.GetProperty("state").GetString() == "ready", "Devin gateway refresh revalidates the connection");
        }

        var slowCli = new FakeDevinCli(fixture, SlowLogin: true);
        using (var slowProvider = new DevinWorkbenchProvider(DevinOptions(slowCli, _ => null,
            _ => Task.FromResult(new DevinAcpProbeResult(true, "3000.15.14")))))
        {
            var pending = await slowProvider.LoginAsync(CancellationToken.None);
            Check(pending.State == "loginPending" && pending.LoginInProgress,
                "Devin login reports loginPending while the browser flow is running");
            try
            {
                await slowProvider.LoginAsync(CancellationToken.None);
                throw new Exception("concurrent Devin login unexpectedly accepted");
            }
            catch (InvalidOperationException error)
            {
                Check(error.Message.Contains("正在等待浏览器", StringComparison.Ordinal), "Devin login is single-flight");
            }
            var cancelled = await slowProvider.CancelLoginAsync(CancellationToken.None);
            cancelled = cancelled.State == "needsLogin" ? cancelled : await WaitDevinStateAsync(slowProvider, "needsLogin");
            Check(cancelled.State == "needsLogin" && !cancelled.LoggedIn && !cancelled.LoginInProgress,
                "Devin login cancellation kills the pending flow and returns to needsLogin");
        }

        var environmentCli = new FakeDevinCli(fixture, SlowLogin: false);
        using var environmentProvider = new DevinWorkbenchProvider(DevinOptions(environmentCli,
            name => name == "WINDSURF_API_KEY" ? "present" : null,
            _ => Task.FromResult(new DevinAcpProbeResult(true, "3000.15.14"))));
        var environment = await environmentProvider.ReadConnectionStatusAsync(CancellationToken.None);
        Check(environment.State == "envCredential" && environment.CredentialSource == "environment" && environmentCli.AuthCalls == 0,
            "Devin environment credential is detected by presence only and skips auth-status probing");

        using var missingProvider = new DevinWorkbenchProvider(new DevinConnectionOptions
        {
            ReadEnvironment = _ => null,
            LocateCli = _ => null,
            ProbeAcp = _ => Task.FromResult(new DevinAcpProbeResult(true, "3000.15.14"))
        });
        var missing = await missingProvider.ReadConnectionStatusAsync(CancellationToken.None);
        Check(missing.State == "cliMissing" && missing.Availability == eWorkbenchAvailability.Unavailable && !missing.CanLogin,
            "Devin missing CLI degrades to cliMissing without throwing through status polling");
    }

    private static DevinConnectionOptions DevinOptions(FakeDevinCli Cli, Func<string, string?> EnvironmentReader,
        Func<CancellationToken, Task<DevinAcpProbeResult>> Probe) => new()
    {
        ReadEnvironment = EnvironmentReader,
        LocateCli = _ => Cli,
        ProbeAcp = Probe
    };

    private static async Task<WorkbenchDevinConnectionStatus> WaitDevinStateAsync(DevinWorkbenchProvider Provider, string State)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (true)
        {
            var status = await Provider.ReadConnectionStatusAsync(deadline.Token, Refresh: true);
            if (status.State == State) return status;
            await Task.Delay(50, deadline.Token);
        }
    }

    private sealed class FakeDevinCli : IDevinCli
    {
        private readonly string MarkerPath;
        private readonly string QuickScript;
        private readonly string SlowScript;
        private readonly bool SlowLogin;
        public int AuthCalls { get; private set; }
        public int LoginStartCount { get; private set; }

        public FakeDevinCli(string Fixture, bool SlowLogin)
        {
            this.SlowLogin = SlowLogin;
            string suffix = SlowLogin ? "slow" : "quick";
            MarkerPath = System.IO.Path.Combine(Fixture, "devin-login-" + suffix + ".marker");
            QuickScript = System.IO.Path.Combine(Fixture, "devin-login-" + suffix + ".cmd");
            SlowScript = QuickScript;
            File.Delete(MarkerPath);
            string marker = "(echo ok) > \"" + MarkerPath + "\"";
            string body = SlowLogin
                ? "@echo off\r\ntimeout /t 3 /nobreak >nul\r\n" + marker + "\r\n"
                : "@echo off\r\n" + marker + "\r\n";
            File.WriteAllText(QuickScript, body);
        }

        public string Path => "fixture-devin.exe";
        public string? DesktopPath => null;
        public string Source => "fixture";

        public Task<string> ReadVersionAsync(CancellationToken Cancellation) => Task.FromResult("3000.15.14");

        public Task<bool?> ReadLoggedInAsync(CancellationToken Cancellation)
        {
            AuthCalls++;
            return Task.FromResult<bool?>(File.Exists(MarkerPath));
        }

        public ProcessStartInfo CreateStartInfo(string Cwd, params string[] ArgumentList)
        {
            if (ArgumentList.SequenceEqual(new[] { "auth", "login" })) LoginStartCount++;
            var info = new ProcessStartInfo(PathCombineSystemCmd());
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(QuickScript);
            return info;
        }

        private static string PathCombineSystemCmd() => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
    }
}
