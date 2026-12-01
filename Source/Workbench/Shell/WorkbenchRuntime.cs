using System.Reflection;

namespace CodexInstanceManager.Workbench;

public sealed class WorkbenchRuntime : IDisposable
{
    private const string EmbeddedPrefix = "MmAgentWork.WorkbenchWeb.";
    private readonly object Gate = new();
    private readonly Func<ManagerSettings> LoadSettings;
    private readonly RelayStore? Relay;
    private readonly FormationStore? Formations;
    private readonly FormationService? Formation;
    private readonly string ResolvedDatabasePath;
    private readonly string? ExplicitWebRoot;
    private readonly int RequestedPort;
    private readonly IEnumerable<string>? AllowedOrigins;
    private WorkbenchGatewayServer? Gateway;
    private Task<WorkbenchGatewayServer>? StartTask;
    private CancellationTokenSource? Lifetime;
    private Func<CancellationToken, Task<string?>>? FolderPicker;
    private bool disposed;

    public WorkbenchRuntime(
        Func<ManagerSettings>? LoadSettings = null,
        RelayStore? Relay = null,
        string? DatabasePath = null,
        string? ExplicitWebRoot = null,
        int Port = 0,
        IEnumerable<string>? AllowedOrigins = null,
        FormationStore? Formations = null,
        FormationService? Formation = null,
        Func<CancellationToken, Task<string?>>? FolderPicker = null)
    {
        this.LoadSettings = LoadSettings ?? SettingsStore.Load;
        this.Relay = Relay;
        this.Formations = Formations;
        this.Formation = Formation;
        this.FolderPicker = FolderPicker;
        ResolvedDatabasePath = Path.GetFullPath(DatabasePath ?? Path.Combine(ManagerPaths.Root, "workbench", "workbench.sqlite"));
        this.ExplicitWebRoot = ExplicitWebRoot;
        RequestedPort = Port;
        this.AllowedOrigins = AllowedOrigins;
        WorkbenchLeaseRegistry.RegisterDatabasePath(ResolvedDatabasePath);
    }

    public Uri? BaseUri
    {
        get { lock (Gate) return Gateway?.BaseUri; }
    }

    public string? SessionToken
    {
        get { lock (Gate) return Gateway?.SessionToken; }
    }

    public bool IsRunning
    {
        get { lock (Gate) return Gateway is not null && !disposed; }
    }

    public string IssueOneTimeExchangeCode()
    {
        WorkbenchGatewayServer? Server;
        lock (Gate) Server = Gateway;
        if (Server is null) throw new InvalidOperationException("工作台网关尚未启动");
        return Server.IssueOneTimeExchangeCode();
    }

    public void SetFolderPicker(Func<CancellationToken, Task<string?>>? Picker)
    {
        lock (Gate)
        {
            if (disposed && Picker is null) return;
            ObjectDisposedException.ThrowIf(disposed, this);
            FolderPicker = Picker;
        }
    }

    private Func<CancellationToken, Task<string?>>? CurrentFolderPicker()
    {
        lock (Gate) return FolderPicker;
    }

    public Task<WorkbenchGatewayServer> EnsureStartedAsync(CancellationToken Cancellation = default)
    {
        Task<WorkbenchGatewayServer> Pending;
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (StartTask is not null && !StartTask.IsFaulted && !StartTask.IsCanceled)
                return StartTask.WaitAsync(Cancellation);
            Lifetime?.Dispose();
            Lifetime = new CancellationTokenSource();
            var Token = Lifetime.Token;
            Pending = Task.Run(() => StartCoreAsync(Token), CancellationToken.None);
            StartTask = Pending;
        }
        return Pending.WaitAsync(Cancellation);
    }

    private async Task<WorkbenchGatewayServer> StartCoreAsync(CancellationToken Cancellation)
    {
        WorkbenchGatewayServer? Server = null;
        try
        {
            var Store = new WorkbenchSessionStore(ResolvedDatabasePath);
            var Leases = new WorkbenchLeaseRegistry(Relay);
            var Git = new WorkbenchGitService();
            var Terminals = new WorkbenchTerminalService();
            var ProviderList = new List<IWorkbenchProvider>
            {
                new CodexWorkbenchProvider(),
                new ClaudeWorkbenchProvider(),
                new CursorWorkbenchProvider(),
                new DshWorkbenchProvider(),
                new AntigravityWorkbenchProvider(),
                new OpenCodeWorkbenchProvider(),
                new DevinWorkbenchProvider()
            };

            string? devWebRoot = ResolveExplicitDevWebRoot(ExplicitWebRoot);
            var EmbeddedDict = LoadEmbeddedAssetIndex();
            Func<string, (byte[] Content, string ContentType)?>? Resolver = EmbeddedDict.Count == 0
                ? null
                : PathValue => ResolveEmbeddedAsset(EmbeddedDict, PathValue);

            // 默认仅信任程序集内嵌前端资源 仅在显式配置开发目录时允许外部覆盖
            Server = new WorkbenchGatewayServer(
                Store,
                Leases,
                Git,
                Terminals,
                ProviderList,
                LoadSettings,
                RequestedPort,
                AllowedOrigins,
                StaticAssetResolver: devWebRoot is null ? Resolver : null,
                StaticWebRoot: devWebRoot,
                Relay: Relay,
                Formations: Formations,
                Formation: Formation,
                GetFolderPicker: CurrentFolderPicker);
            await Server.StartAsync(Cancellation).ConfigureAwait(false);
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                Gateway = Server;
            }
            return Server;
        }
        catch
        {
            Server?.Dispose();
            lock (Gate)
            {
                if (Gateway is null && StartTask is not null && (StartTask.IsFaulted || StartTask.IsCanceled))
                    StartTask = null;
            }
            throw;
        }
    }

    public static string? ResolveExplicitDevWebRoot(string? ExplicitWebRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(ExplicitWebRoot) && File.Exists(Path.Combine(ExplicitWebRoot, "index.html")))
            return Path.GetFullPath(ExplicitWebRoot);

        string? envRoot = Environment.GetEnvironmentVariable("AIMOREMOREWORK_WORKBENCH_DEV_WEB_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) && File.Exists(Path.Combine(envRoot, "index.html")))
            return Path.GetFullPath(envRoot);

        return null;
    }

    private static Dictionary<string, string> LoadEmbeddedAssetIndex()
    {
        var Assembly = typeof(WorkbenchRuntime).Assembly;
        var IndexDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string resourceName in Assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(EmbeddedPrefix, StringComparison.Ordinal)) continue;
            string relative = "/" + resourceName[EmbeddedPrefix.Length..].Replace('\\', '/');
            IndexDict[relative] = resourceName;
        }
        return IndexDict;
    }

    private static (byte[] Content, string ContentType)? ResolveEmbeddedAsset(Dictionary<string, string> IndexDict, string RequestPath)
    {
        string normalized = string.IsNullOrWhiteSpace(RequestPath) || RequestPath == "/" ? "/index.html" : RequestPath;
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        if (!IndexDict.TryGetValue(normalized, out string? resourceName))
        {
            if (!Path.HasExtension(normalized) && IndexDict.TryGetValue("/index.html", out string? fallback))
            {
                normalized = "/index.html";
                resourceName = fallback;
            }
            else return null;
        }
        using var Stream = typeof(WorkbenchRuntime).Assembly.GetManifestResourceStream(resourceName);
        if (Stream is null) return null;
        using var Memory = new MemoryStream();
        Stream.CopyTo(Memory);
        return (Memory.ToArray(), ContentTypeFor(normalized));
    }

    private static string ContentTypeFor(string PathValue) => Path.GetExtension(PathValue).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        WorkbenchGatewayServer? Server;
        CancellationTokenSource? TokenSource;
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            Server = Gateway;
            Gateway = null;
            StartTask = null;
            FolderPicker = null;
            TokenSource = Lifetime;
            Lifetime = null;
        }
        try { TokenSource?.Cancel(); }
        catch { }
        Server?.Dispose();
        TokenSource?.Dispose();
        WorkbenchLeaseRegistry.UnregisterDatabasePath(ResolvedDatabasePath);
    }
}
