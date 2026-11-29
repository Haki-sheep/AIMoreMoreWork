using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

internal sealed class DshHttpException(System.Net.HttpStatusCode status, string message) : IOException(message)
{
    public System.Net.HttpStatusCode Status { get; } = status;
}

internal sealed class DshRpcException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}

internal static class DshWebRuntime
{
    private sealed record Host(Process Process, SafeFileHandle Job, DshConnection Connection);
    private static readonly Dictionary<string, Host> HostDict = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim StartGate = new(1);

    internal static DshConnection? Find(string homePath)
    {
        lock (HostDict)
        {
            if (!HostDict.TryGetValue(homePath, out var Host)) return null;
            if (!Host.Process.HasExited) return Host.Connection;
            HostDict.Remove(homePath);
            Host.Job.Dispose();
            Host.Process.Dispose();
            return null;
        }
    }

    internal static async Task<DshConnection> EnsureAsync(DshSettings Settings, CancellationToken Cancellation)
    {
        await StartGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            try { return await Task.Run(() => DshDiscovery.Resolve(Settings), Cancellation).ConfigureAwait(false); }
            catch (DshOfflineException Offline) { return await StartAsync(Offline.HomePath, Cancellation).ConfigureAwait(false); }
        }
        finally { StartGate.Release(); }
    }

    private static async Task<DshConnection> StartAsync(string homePath, CancellationToken Cancellation)
    {
        const string name = "DeepSeek Harness";
        string executable = DesktopAppLauncher.FindExecutable(name, name + ".exe", name,
            path => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "resources", "runtime", "cli", "bin", "dsh.cmd")));
        string resources = Path.Combine(Path.GetDirectoryName(executable)!, "resources");
        string runtime = Path.Combine(resources, "app.asar", "dsh");
        string entry = Path.Combine(runtime, "node_modules", "@deepseek-ai", "dsh-desktop-host", "lib", "index.js");
        string profile = Path.Combine(homePath, "profiles", "desktop");
        if (!File.Exists(Path.Combine(profile, "cordis.yml"))) throw new DirectoryNotFoundException("DSH 桌面配置尚未初始化 " + profile);
        var Info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(executable)! };
        Info.Environment["DSH_HOME"] = homePath;
        Info.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        foreach (string argument in new[] { "--expose-internals", entry, runtime, profile, Path.Combine(resources, "runtime", "primary-runtime") })
            Info.ArgumentList.Add(argument);
        var Process = System.Diagnostics.Process.Start(Info) ?? throw new IOException("无法启动 DSH 后台");
        SafeFileHandle? Job = null;
        try
        {
            Job = RelayProcessJob.Attach(Process, name);
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();
            using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Deadline.CancelAfter(TimeSpan.FromSeconds(30));
            while (!Process.HasExited)
            {
                var PortList = DshDiscovery.ListeningPorts([Process.Id]).Distinct().ToList();
                if (PortList.Count > 1) throw new InvalidDataException("DSH 后台出现多个监听端口");
                if (PortList.Count == 1)
                {
                    var Connection = new DshConnection(homePath, new Uri("http://127.0.0.1:" + PortList[0]));
                    using var Client = new DshDesktopClient(Connection);
                    try { await Client.CallAsync("session/list", new { _request = new { } }, Deadline.Token); }
                    catch (IOException Error) when (Error is DshHttpException { Status: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.ServiceUnavailable }
                        or DshRpcException { Code: "gateway/service-unavailable" })
                    {
                        await Task.Delay(250, Deadline.Token);
                        continue;
                    }
                    lock (HostDict) HostDict.Add(homePath, new(Process, Job, Connection));
                    return Connection;
                }
                await Task.Delay(150, Deadline.Token).ConfigureAwait(false);
            }
            throw new IOException("DSH 后台提前退出 退出码 " + Process.ExitCode);
        }
        catch
        {
            Job?.Dispose();
            Process.Dispose();
            throw;
        }
    }
}
