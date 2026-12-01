using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace CodexInstanceManager.Workbench;

public interface IDevinCli
{
    string Path { get; }
    string? DesktopPath { get; }
    string Source { get; }
    Task<string> ReadVersionAsync(CancellationToken Cancellation);
    Task<bool?> ReadLoggedInAsync(CancellationToken Cancellation);
    ProcessStartInfo CreateStartInfo(string Cwd, params string[] ArgumentList);
}

public sealed record DevinAcpProbeResult(bool CanReuse, string Version);

public sealed class DevinConnectionOptions
{
    public static DevinConnectionOptions Default { get; } = new();
    public Func<string, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;
    public Func<Func<string, string?>, IDevinCli?> LocateCli { get; init; } = DevinCliLocator.Locate;
    public Func<CancellationToken, Task<DevinAcpProbeResult>>? ProbeAcp { get; init; }
}

internal sealed class DevinException(int Status, string Code, string Message) : InvalidOperationException(Message)
{
    public int Status { get; } = Status;
    public string Code { get; } = Code;
}

internal static class DevinCliLocator
{
    private const string CompanionRelative = @"resources\app\extensions\windsurf\devin\bin\devin.exe";

    internal static IDevinCli? Locate(Func<string, string?> ReadEnvironment)
    {
        string? explicitPath = TrimToNull(ReadEnvironment("MIEDECK_DEVIN_EXE"));
        if (explicitPath is not null)
        {
            string expanded = Environment.ExpandEnvironmentVariables(explicitPath);
            if (!Path.IsPathFullyQualified(expanded) || !File.Exists(expanded))
                throw new DevinException(400, "cli_config_invalid", "MIEDECK_DEVIN_EXE 指向的 Devin CLI 不存在，请修正该变量");
            return new ProcessDevinCli(Path.GetFullPath(expanded), null, "env");
        }

        foreach (string candidate in PathCandidates(ReadEnvironment("PATH")))
        {
            if (File.Exists(candidate)) return new ProcessDevinCli(candidate, null, "path");
        }

        string? brokenDesktop = null;
        try
        {
            if (DesktopAppLauncher.TryFindExecutable("Devin", "Devin.exe", "Devin", HasCompanionCli, out string? validDesktop))
                return ForDesktop(validDesktop!);
            if (DesktopAppLauncher.TryFindExecutable("Devin", "Devin.exe", "Devin", _ => true, out string? desktop))
                brokenDesktop = desktop;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }

        if (TryFindRegisteredDesktop(out IDevinCli? registered, out string? registeredBroken)) return registered;
        brokenDesktop ??= registeredBroken;
        if (TryFindAppPath(out IDevinCli? appPath, out string? appPathBroken)) return appPath;
        brokenDesktop ??= appPathBroken;
        if (TryFindRunningDesktop(out IDevinCli? running, out string? runningBroken)) return running;
        brokenDesktop ??= runningBroken;

        if (brokenDesktop is not null)
        {
            string directory = Path.GetDirectoryName(brokenDesktop) ?? brokenDesktop;
            throw new DevinException(409, "cli_layout_mismatch",
                "桌面目录 " + directory + " 下缺少 " + CompanionRelative + "；请修复安装或设置 MIEDECK_DEVIN_EXE");
        }
        return null;
    }

    internal static string CompanionCliPath(string DesktopPath) =>
        Path.Combine(Path.GetDirectoryName(DesktopPath)!, CompanionRelative);

    private static bool HasCompanionCli(string DesktopPath) => File.Exists(CompanionCliPath(DesktopPath));

    private static IDevinCli ForDesktop(string DesktopPath) =>
        new ProcessDevinCli(CompanionCliPath(DesktopPath), DesktopPath, "desktop");

    private static IEnumerable<string> PathCandidates(string? PathValue)
    {
        if (string.IsNullOrWhiteSpace(PathValue)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in PathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(entry) || entry.StartsWith(@"\\", StringComparison.Ordinal) || !seen.Add(entry)) continue;
            string candidate;
            try { candidate = Path.Combine(entry, "devin.exe"); }
            catch (ArgumentException) { continue; }
            yield return candidate;
        }
    }

    private static bool TryFindRegisteredDesktop(out IDevinCli? Cli, out string? BrokenDesktop)
    {
        Cli = null;
        BrokenDesktop = null;
        string[] uninstallRoots =
        [
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        ];
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (string rootPath in uninstallRoots)
        {
            RegistryKey? root;
            try { root = hive.OpenSubKey(rootPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            using (root)
            {
                if (root is null) continue;
                foreach (string name in root.GetSubKeyNames())
                {
                    using var entry = root.OpenSubKey(name);
                    if (entry is null) continue;
                    string display = entry.GetValue("DisplayName") as string ?? "";
                    if (!display.StartsWith("Devin", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (string? candidate in new[]
                    {
                        entry.GetValue("DisplayIcon") as string,
                        CombineNullable(entry.GetValue("InstallLocation") as string, "Devin.exe")
                    })
                    {
                        string? desktop = NormalizeDevinDesktop(candidate);
                        if (desktop is null) continue;
                        if (HasCompanionCli(desktop)) { Cli = new ProcessDevinCli(CompanionCliPath(desktop), desktop, "uninstall"); return true; }
                        BrokenDesktop ??= desktop;
                    }
                }
            }
        }
        return false;
    }

    private static bool TryFindAppPath(out IDevinCli? Cli, out string? BrokenDesktop)
    {
        Cli = null;
        BrokenDesktop = null;
        const string keyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Devin.exe";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey(keyPath);
                string? candidate = NormalizeDevinDesktop(key?.GetValue(null) as string);
                if (candidate is null) continue;
                if (HasCompanionCli(candidate)) { Cli = new ProcessDevinCli(CompanionCliPath(candidate), candidate, "apppath"); return true; }
                BrokenDesktop ??= candidate;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return false;
    }

    private static bool TryFindRunningDesktop(out IDevinCli? Cli, out string? BrokenDesktop)
    {
        Cli = null;
        BrokenDesktop = null;
        foreach (var process in Process.GetProcessesByName("Devin"))
        {
            using (process)
            {
                string? candidate = null;
                try { candidate = process.MainModule?.FileName; }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                candidate = NormalizeDevinDesktop(candidate);
                if (candidate is null) continue;
                if (HasCompanionCli(candidate)) { Cli = new ProcessDevinCli(CompanionCliPath(candidate), candidate, "process"); return true; }
                BrokenDesktop ??= candidate;
            }
        }
        return false;
    }

    private static bool IsDevinDesktop(string? Candidate) => NormalizeDevinDesktop(Candidate) is not null;

    private static string? NormalizeDevinDesktop(string? Candidate)
    {
        if (string.IsNullOrWhiteSpace(Candidate)) return null;
        string expanded = Environment.ExpandEnvironmentVariables(Candidate.Trim().Trim('"'));
        var icon = Regex.Match(expanded, "^(.*?\\.exe)(?:,\\d+)?$", RegexOptions.IgnoreCase);
        if (icon.Success) expanded = icon.Groups[1].Value;
        return Path.IsPathFullyQualified(expanded) &&
            Path.GetFileName(expanded).Equals("Devin.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(expanded) ? expanded : null;
    }

    private static string? CombineNullable(string? Root, string Name) =>
        string.IsNullOrWhiteSpace(Root) ? null : Path.Combine(Environment.ExpandEnvironmentVariables(Root), Name);

    private static string? TrimToNull(string? Value) => string.IsNullOrWhiteSpace(Value) ? null : Value.Trim();
}

internal sealed class DevinConnection(DevinConnectionOptions Options)
{
    private readonly SemaphoreSlim ProbeGate = new(1, 1);
    private readonly object LoginGate = new();
    private string? VersionCache;
    private string? VersionCachePath;
    private DateTimeOffset VersionCacheAt;
    private bool? LoginCache;
    private string? LoginCachePath;
    private DateTimeOffset LoginCacheAt;
    private DevinLoginSession? LoginSession;

    public IDevinCli LocateCli() => Options.LocateCli(Options.ReadEnvironment)
        ?? throw new DevinException(409, "cli_missing", "未找到 Devin CLI；请安装 Devin Desktop 或设置 MIEDECK_DEVIN_EXE");

    public string? ReadEnvironment(string Name) => Options.ReadEnvironment(Name);

    public async Task<string> ReadVersionAsync(IDevinCli Cli, bool Refresh, CancellationToken Cancellation)
    {
        await ProbeGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            if (!Refresh && VersionCache is not null && VersionCachePath == Cli.Path && DateTimeOffset.UtcNow - VersionCacheAt < TimeSpan.FromMinutes(10))
                return VersionCache;
            string version = await Cli.ReadVersionAsync(Cancellation).ConfigureAwait(false);
            VersionCache = version;
            VersionCachePath = Cli.Path;
            VersionCacheAt = DateTimeOffset.UtcNow;
            return version;
        }
        finally { ProbeGate.Release(); }
    }

    public async Task<bool?> ReadLoggedInAsync(IDevinCli Cli, bool Refresh, CancellationToken Cancellation)
    {
        await ProbeGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            if (!Refresh && LoginCachePath == Cli.Path && DateTimeOffset.UtcNow - LoginCacheAt < TimeSpan.FromSeconds(20))
                return LoginCache;
            bool? loggedIn = await Cli.ReadLoggedInAsync(Cancellation).ConfigureAwait(false);
            LoginCache = loggedIn;
            LoginCachePath = Cli.Path;
            LoginCacheAt = DateTimeOffset.UtcNow;
            return loggedIn;
        }
        finally { ProbeGate.Release(); }
    }

    public void Invalidate()
    {
        VersionCache = null;
        VersionCachePath = null;
        LoginCache = null;
        LoginCachePath = null;
    }

    public DevinLoginSnapshot StartLogin()
    {
        var cli = LocateCli();
        lock (LoginGate)
        {
            if (LoginSession?.IsRunning == true)
                throw new DevinException(409, "login_in_progress", "正在等待浏览器完成 Devin 授权");
            try
            {
                LoginSession = DevinLoginSession.Start(cli, Invalidate);
            }
            catch (DevinException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                throw new DevinException(502, "login_failed", "无法启动 Devin 登录命令，请复制命令在本机终端执行");
            }
            return LoginSession.Snapshot();
        }
    }

    public bool CancelLogin()
    {
        lock (LoginGate)
        {
            if (LoginSession?.IsRunning != true) return false;
            LoginSession.Cancel();
            return true;
        }
    }

    public DevinLoginSnapshot? LoginSnapshot()
    {
        lock (LoginGate) return LoginSession?.Snapshot();
    }
}

public sealed class DevinLoginSnapshot
{
    public required string State { get; init; }
    public string? LoginUrl { get; init; }
    public string Detail { get; init; } = "";
    internal Task Completion { get; init; } = Task.CompletedTask;
}

internal sealed class DevinLoginSession
{
    private static readonly Regex UrlPattern = new("https?://\\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly Process Child;
    private readonly SafeHandleJob Job;
    private readonly CancellationTokenSource Cancellation = new();
    private readonly object Gate = new();
    private string? LoginUrl;
    private string State = "loginPending";
    private string Detail = "已打开浏览器，请完成授权";

    private sealed class SafeHandleJob(IDisposable Inner) : IDisposable
    {
        public void Dispose() => Inner.Dispose();
    }

    private DevinLoginSession(Process Child, SafeHandleJob Job)
    {
        this.Child = Child;
        this.Job = Job;
    }

    public bool IsRunning => State == "loginPending" && !Child.HasExited;
    public Task Completion { get; private set; } = Task.CompletedTask;

    public static DevinLoginSession Start(IDevinCli Cli, Action Invalidate)
    {
        var info = Cli.CreateStartInfo("", "auth", "login");
        JsonRpcStdioClient.ConfigureStdio(info);
        var child = new Process { StartInfo = info };
        if (!child.Start()) throw new IOException("无法启动 Devin CLI");
        var job = new SafeHandleJob(RelayProcessJob.Attach(child, "Devin CLI"));
        try { child.StandardInput.Close(); } catch (IOException) { }
        var session = new DevinLoginSession(child, job);
        session.Completion = Task.Run(() => session.WaitAsync(Cli, Invalidate));
        return session;
    }

    public void Cancel()
    {
        Cancellation.Cancel();
        try { Job.Dispose(); } catch { }
        try { if (!Child.HasExited) Child.Kill(true); } catch { }
    }

    public DevinLoginSnapshot Snapshot()
    {
        lock (Gate) return new() { State = State, LoginUrl = LoginUrl, Detail = Detail, Completion = Completion };
    }

    private async Task WaitAsync(IDevinCli Cli, Action Invalidate)
    {
        try
        {
            var stdoutTask = ScanOutputAsync();
            var stderrTask = Child.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await Child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                bool cancelled = Cancellation.IsCancellationRequested;
                try { Job.Dispose(); } catch { }
                try { if (!Child.HasExited) Child.Kill(true); } catch { }
                lock (Gate)
                {
                    State = cancelled ? "cancelled" : "timeout";
                    Detail = cancelled ? "已取消登录" : "登录等待超过 5 分钟，已取消";
                }
                try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
                Invalidate();
                return;
            }

            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            bool? loggedIn;
            try { loggedIn = await Cli.ReadLoggedInAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { loggedIn = null; }
            lock (Gate)
            {
                State = loggedIn == true ? "succeeded" : "failed";
                Detail = loggedIn == true ? "Devin 登录已完成" : "Devin 登录未完成，请重试或复制命令手动执行";
            }
            Invalidate();
        }
        catch
        {
            lock (Gate)
            {
                State = "failed";
                Detail = "Devin 登录进程失败，请复制命令手动执行";
            }
            Invalidate();
        }
        finally
        {
            try { Job.Dispose(); } catch { }
            try { Child.Dispose(); } catch { }
        }
    }

    private async Task ScanOutputAsync()
    {
        while (await Child.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            var match = UrlPattern.Match(line);
            if (!match.Success || !Uri.TryCreate(match.Value.TrimEnd('.', ',', ')', ']'), UriKind.Absolute, out var url)) continue;
            if (!url.Host.Equals("app.devin.ai", StringComparison.OrdinalIgnoreCase) &&
                !url.Host.EndsWith(".devin.ai", StringComparison.OrdinalIgnoreCase)) continue;
            lock (Gate) LoginUrl ??= url.AbsoluteUri;
        }
    }
}

internal sealed class ProcessDevinCli(string Executable, string? Desktop, string Source) : IDevinCli
{
    public string Path { get; } = Executable;
    public string? DesktopPath { get; } = Desktop;
    public string Source { get; } = Source;

    public ProcessStartInfo CreateStartInfo(string Cwd, params string[] ArgumentList)
    {
        var info = new ProcessStartInfo(Path)
        {
            WorkingDirectory = Cwd.Length != 0 ? Cwd : System.IO.Path.GetDirectoryName(Path)!
        };
        info.Environment.Remove("MIEDECK_OPENCODE_TOKEN");
        foreach (string argument in ArgumentList) info.ArgumentList.Add(argument);
        return info;
    }

    public async Task<string> ReadVersionAsync(CancellationToken Cancellation)
    {
        var result = await RunAsync(CreateStartInfo("", "version"), TimeSpan.FromSeconds(5), Cancellation).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new InvalidOperationException("Devin CLI version 退出码 " + result.ExitCode);
        string line = result.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        var match = Regex.Match(line, "^devin\\s+([^\\s()]+)", RegexOptions.IgnoreCase);
        if (match.Success) return match.Groups[1].Value;
        if (line.Length != 0) return line;
        throw new InvalidDataException("Devin CLI 未返回版本");
    }

    public async Task<bool?> ReadLoggedInAsync(CancellationToken Cancellation)
    {
        try
        {
            var result = await RunAsync(CreateStartInfo("", "auth", "status"), TimeSpan.FromSeconds(8), Cancellation).ConfigureAwait(false);
            string line = result.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
            if (line.StartsWith("Logged in", StringComparison.OrdinalIgnoreCase)) return true;
            if (line.StartsWith("Not logged in", StringComparison.OrdinalIgnoreCase) || line.Contains("not logged in", StringComparison.OrdinalIgnoreCase)) return false;
            return null;
        }
        catch (Exception) when (!Cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<(int ExitCode, string Stdout)> RunAsync(ProcessStartInfo Info, TimeSpan Timeout, CancellationToken Cancellation)
    {
        JsonRpcStdioClient.ConfigureStdio(Info);
        using var child = new Process { StartInfo = Info };
        if (!child.Start()) throw new IOException("无法启动 Devin CLI");
        using var job = RelayProcessJob.Attach(child, "Devin CLI");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(Timeout);
        var stdoutTask = child.StandardOutput.ReadToEndAsync();
        var stderrTask = child.StandardError.ReadToEndAsync();
        try { child.StandardInput.Close(); } catch (IOException) { }
        try
        {
            await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { job.Dispose(); } catch { }
            try { if (!child.HasExited) child.Kill(true); } catch { }
            Cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException("Devin CLI 执行超时");
        }
        string stdout = await stdoutTask.ConfigureAwait(false);
        try { await stderrTask.ConfigureAwait(false); } catch { }
        return (child.ExitCode, stdout);
    }
}
