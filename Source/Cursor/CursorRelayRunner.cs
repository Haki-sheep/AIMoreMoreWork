using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

public sealed class CursorRelayRunner : IDisposable
{
    public const string InstanceId = "cursor";
    private readonly RelayCliSessionStore Sessions;
    private readonly string WorkbenchOriginRoot;
    private readonly Func<string, string, CancellationToken, Task> VerifyWorkbenchPermission;
    private readonly ICursorCli Cli;
    private readonly string OutboxRoot;
    private readonly Action<Exception> LogError;
    private readonly Func<bool> AutoOpenLog;
    private readonly Action<string, string> OpenLogWindow;
    public CursorExecutionLogs Logs { get; }
    private readonly ConcurrentDictionary<string, (string Session, CancellationTokenSource Cancellation)> RunningDict = new();

    #region Lifecycle
    public CursorRelayRunner(string? Root = null, ICursorCli? Cli = null, string? OutboxRoot = null, Action<Exception>? LogError = null,
        Func<bool>? AutoOpenLog = null, Action<string, string>? OpenLogWindow = null,
        Func<string, string, CancellationToken, Task>? VerifyWorkbenchPermission = null)
    {
        string root = Root ?? Path.Combine(RelayLimits.Root, "cursor");
        Sessions = new(Path.Combine(root, "sessions"));
        WorkbenchOriginRoot = Path.Combine(root, "workbench-origin");
        this.VerifyWorkbenchPermission = VerifyWorkbenchPermission ?? VerifyNativeWorkbenchPermissionAsync;
        this.Cli = Cli ?? new CursorCli();
        this.OutboxRoot = OutboxRoot ?? RelayOutbox.Root;
        this.LogError = LogError ?? Program.LogError;
        Logs = new(Path.Combine(root, "logs"));
        this.AutoOpenLog = AutoOpenLog ?? (() => SettingsStore.Load().Cursor.ShowExecutionWindow);
        this.OpenLogWindow = OpenLogWindow ?? CursorExecutionLogs.OpenTerminal;
    }

    public void Dispose()
    {
        foreach (string Id in RunningDict.Keys) Stop(Id);
    }

    public static InstanceProfile Profile => new() { Id = InstanceId, Name = "Cursor CLI", HomePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cursor") };
    public List<RelayCliSession> List(string? Selector, int Offset) => Sessions.List(Selector, Offset);
    public RelayCliSession Session(string Id) => Sessions.Get(Id);

    internal void RememberWorkbenchOrigin(string SessionId)
    {
        string path = WorkbenchOriginPath(SessionId);
        if (IsWorkbenchOrigin(path)) return;
        SettingsStore.AtomicWrite(path, JsonSerializer.SerializeToUtf8Bytes(new { source = "workbench", sessionId = SessionId }));
    }

    internal async Task RequireRestrictedWorkbenchSessionAsync(RelayCliSession Session, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        string path = WorkbenchOriginPath(Session.Id);
        if (!IsWorkbenchOrigin(path) && !WorkbenchLeaseRegistry.HasWorkbenchOwnedCursorSession(Session.Id, Session.Cwd)) return;
        await VerifyWorkbenchPermission(Session.Id, Session.Cwd, Cancellation).ConfigureAwait(false);
    }

    private string WorkbenchOriginPath(string SessionId) =>
        Path.Combine(WorkbenchOriginRoot, Guid.ParseExact(SessionId, "D").ToString("D") + ".json");

    private static bool IsWorkbenchOrigin(string PathValue)
    {
        try
        {
            if ((File.GetAttributes(PathValue) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Cursor 工作台来源标记路径无效");
            return true;
        }
        catch (Exception Error) when (Error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static async Task VerifyNativeWorkbenchPermissionAsync(string SessionId, string Cwd, CancellationToken Cancellation)
    {
        if (!await CursorWorkbenchNativePermissions.VerifyRelaySessionPermissionAsync(SessionId, Cwd,
            CursorWorkbenchNativePermissions.ConfigRoot(), RequirePrintIdentity: false, Cancellation).ConfigureAwait(false))
            throw new InvalidOperationException("无法核验该 Cursor 工作台会话的原生持久访问权限，请先在 Cursor 中确认会话状态");
    }
    internal string RequireCallerSession(string Id)
    {
        var Registered = Sessions.Find(Id);
        if (Registered is not null) return Registered.Title;
        string Chats = Path.Combine(Profile.HomePath, "chats");
        if (Directory.Exists(Chats))
            foreach (string Workspace in Directory.EnumerateDirectories(Chats))
            {
                string SessionPath = Path.Combine(Workspace, Id);
                string Metadata = Path.Combine(SessionPath, "meta.json");
                if (!File.Exists(Metadata) || !File.Exists(Path.Combine(SessionPath, "store.db"))) continue;
                using var Document = JsonDocument.Parse(File.ReadAllBytes(Metadata));
                if (Document.RootElement.TryGetProperty("hasConversation", out var Conversation) && Conversation.ValueKind == JsonValueKind.True) return Id;
            }
        throw new InvalidOperationException("未找到 Cursor CLI 会话 " + Id);
    }
    public bool IsRunning(string SessionId) => RunningDict.Values.Any(Entry => Entry.Session == SessionId);

    public void OpenSessionLog(string SessionId)
    {
        var Item = Sessions.Get(SessionId);
        if (Item.LastTaskId.Length == 0) throw new InvalidOperationException("该会话尚无管理器执行日志");
        OpenTaskLog(Item.LastTaskId, Item.Title);
    }

    public void OpenTaskLog(string TaskId, string Title)
    {
        string PathValue = Logs.PathFor(TaskId);
        if (!File.Exists(PathValue)) throw new FileNotFoundException("该任务尚无 Cursor 执行日志", PathValue);
        OpenLogWindow(PathValue, Title);
    }

    public void Stop(string TaskId)
    {
        if (RunningDict.TryGetValue(TaskId, out var Entry))
            lock (Entry.Cancellation)
                if (RunningDict.TryGetValue(TaskId, out var Current) && ReferenceEquals(Current.Cancellation, Entry.Cancellation)) Entry.Cancellation.Cancel();
    }
    #endregion

    #region Preparation
    public async Task<AgentHealthReport> DoctorAsync(CancellationToken Cancellation)
    {
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Timeout.CancelAfter(TimeSpan.FromSeconds(RelayLimits.RequestTimeoutSeconds));
        var CheckList = new List<AgentHealthCheck>();
        try
        {
            var Settings = SettingsStore.Load().Cursor;
            string CliPath = CursorCli.ResolvePath(Settings.CliPath.Length == 0 ? null : Settings.CliPath);
            await ProbeAsync(CliPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Timeout.Token);
            CheckList.Add(new("Cursor CLI 与账号认证", true, CliPath));
        }
        catch (Exception Error) when (Error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            CheckList.Add(new("Cursor CLI 与账号认证", false, Error.Message));
        }
        catch (OperationCanceledException) when (!Cancellation.IsCancellationRequested) { CheckList.Add(new("Cursor CLI 与账号认证", false, "检查超时")); }
        return new(InstanceId, CheckList);
    }

    public async Task PrepareAsync(RelayTask Item, CancellationToken Cancellation, Action? PersistSession = null)
    {
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Timeout.CancelAfter(TimeSpan.FromSeconds(RelayLimits.RequestTimeoutSeconds));
        var Route = Item.Channel;
        if (Route.WorkerThreadId.Length != 0)
            await RequireRestrictedWorkbenchSessionAsync(Sessions.Get(Route.WorkerThreadId), Timeout.Token).ConfigureAwait(false);
        await ProbeAsync(Route.CursorCliPath, Route.WorkingDirectory, Timeout.Token);
        if (Route.WorkerThreadId.Length == 0)
        {
            var Created = await Cli.RunAsync(Route.CursorCliPath, Route.WorkingDirectory, new[] { "create-chat" }, null, Timeout.Token);
            if (Created.ExitCode != 0) throw new IOException("Cursor 创建会话失败 " + Created.Error);
            if (!Guid.TryParseExact(Created.Output, "D", out _)) throw new InvalidDataException("Cursor create-chat 未返回标准会话 ID " + Created.Output);
            Route.WorkerThreadId = Created.Output;
            // 对外公开新会话前先完成租约仲裁与持久化交接
            PersistSession?.Invoke();
            Sessions.Save(new(Route.WorkerThreadId, Route.WorkerTitle, Route.WorkingDirectory, Route.WorkerModel, Route.CursorCliPath));
        }
        else
        {
            var Existing = Sessions.Get(Route.WorkerThreadId);
            if (!ManagerPaths.Same(Existing.Cwd, Route.WorkingDirectory) || !ManagerPaths.Same(Existing.CliPath, Route.CursorCliPath) || Existing.Model != Route.WorkerModel) throw new InvalidOperationException("Cursor 会话的工作目录 CLI 和模型必须与登记值一致");
        }
        if (IsRunning(Route.WorkerThreadId)) throw new InvalidOperationException("Cursor 会话正在执行 请等待原任务完成");
    }

    private async Task ProbeAsync(string CliPath, string Cwd, CancellationToken Cancellation)
    {
        var Version = await Cli.RunAsync(CliPath, Cwd, new[] { "--version" }, null, Cancellation);
        if (Version.ExitCode != 0 || !System.Text.RegularExpressions.Regex.IsMatch(Version.Output, @"^\d{4}\.\d{2}\.\d{2}-")) throw new InvalidOperationException("指定程序不是支持的 Cursor CLI " + CliPath + " " + Version.Output + " " + Version.Error);
        var Auth = await Cli.RunAsync(CliPath, Cwd, new[] { "status" }, null, Cancellation);
        if (Auth.ExitCode != 0 || !Auth.Output.Contains("Logged in", StringComparison.OrdinalIgnoreCase) || Auth.Output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cursor CLI 未登录 请先执行 cursor-agent login " + Auth.Error);
    }

    public async Task OpenAsync(string SessionId, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        var Session = Sessions.Get(SessionId);
        await RequireRestrictedWorkbenchSessionAsync(Session, Cancellation).ConfigureAwait(false);
        if (IsRunning(SessionId)) throw new InvalidOperationException("Cursor 会话正在执行 暂不打开第二个交互进程");
        CursorCli.OpenTerminal(Session.CliPath, Session.Cwd, new[] { "--resume", Session.Id });
    }
    #endregion

    #region Execution
    public void Launch(RelayTask Item, Func<string, string, Task> Progress, Func<RelayWorkerReport, Task> Report, CancellationToken Cancellation)
    {
        var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        if (!RunningDict.TryAdd(Item.Id, (Item.Channel.WorkerThreadId, Lifetime))) { Lifetime.Dispose(); throw new InvalidOperationException("Cursor 任务已经启动 " + Item.Id); }
        CursorExecutionLog? Trace = null;
        try
        {
            Trace = Logs.Create(Item);
            Sessions.Save(Sessions.Get(Item.Channel.WorkerThreadId) with { LastTaskId = Item.Id });
            if (AutoOpenLog()) OpenLogWindow(Trace.PathValue, Item.Title);
            var ExecutionTrace = Trace;
            _ = Task.Run(() => RunAsync(Item, Progress, Report, Lifetime, ExecutionTrace));
        }
        catch
        {
            Trace?.Dispose();
            Release(Item.Id, Lifetime);
            throw;
        }
    }

    private async Task RunAsync(RelayTask Item, Func<string, string, Task> Progress, Func<RelayWorkerReport, Task> Report, CancellationTokenSource Lifetime, CursorExecutionLog Trace)
    {
        try { using (Trace) await ExecuteAsync(Item, Progress, Report, Lifetime, Trace); }
        finally { Release(Item.Id, Lifetime); }
    }

    private async Task ExecuteAsync(RelayTask Item, Func<string, string, Task> Progress, Func<RelayWorkerReport, Task> Report, CancellationTokenSource Lifetime, CursorExecutionLog Trace)
    {
        RelayWorkerReport Result;
        try
        {
            Lifetime.Token.ThrowIfCancellationRequested();
            await RequireRestrictedWorkbenchSessionAsync(Sessions.Get(Item.Channel.WorkerThreadId), Lifetime.Token).ConfigureAwait(false);
            string? Final = null;
            string? FinalAssistant = null;
            bool Started = false;
            var ArgumentList = new List<string> { "-p", "--trust", "--resume", Item.Channel.WorkerThreadId, "--workspace", Item.Channel.WorkingDirectory, "--output-format", "stream-json" };
            if (Item.Workspace.Access == "read_only") ArgumentList.Add("--mode=ask");
            else if (Item.Workspace.Access == "write") ArgumentList.Add("--force");
            else throw new InvalidOperationException("Cursor 任务必须声明 read_only 或 write");
            if (Item.Channel.WorkerModel.Length != 0) ArgumentList.AddRange(new[] { "--model", Item.Channel.WorkerModel });
            ArgumentList.Add(RelayWorkerReport.BuildPrompt(Item, "Cursor"));
            var Execution = await Cli.RunAsync(Item.Channel.CursorCliPath, Item.Channel.WorkingDirectory, ArgumentList, async Line =>
            {
                if (string.IsNullOrWhiteSpace(Line)) return;
                Trace.Append(Line);
                using var Message = JsonDocument.Parse(Line);
                var Data = Message.RootElement;
                string Type = Data.GetProperty("type").GetString()!;
                if (Type == "system" && Data.TryGetProperty("subtype", out var Subtype) && Subtype.GetString() == "init")
                {
                    if (Data.GetProperty("session_id").GetString() != Item.Channel.WorkerThreadId) throw new InvalidDataException("Cursor 初始化了不同会话");
                    if (!Started) { Started = true; await Progress("started", "Cursor CLI 已确认启动原执行会话"); }
                }
                if (Type == "assistant") FinalAssistant = string.Concat(Data.GetProperty("message").GetProperty("content").EnumerateArray().Where(Part => Part.GetProperty("type").GetString() == "text").Select(Part => Part.GetProperty("text").GetString()));
                if (Type == "result")
                {
                    if (Final is not null) throw new InvalidDataException("Cursor 返回了多个最终结果");
                    Final = Line;
                }
            }, Lifetime.Token, Error => { Trace.Note("stderr", Error); return Task.CompletedTask; });
            if (Execution.ExitCode != 0) throw new IOException("Cursor 执行失败 exit=" + Execution.ExitCode + " " + Execution.Error);
            if (Final is null) throw new InvalidDataException("Cursor 退出但未返回最终结果 " + Execution.Error);
            Result = ParseResult(Final, Item.Channel.WorkerThreadId, FinalAssistant);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            Trace.Note("停止", "任务执行已停止 日志保留 关闭此日志窗口不影响其他任务");
            return;
        }
        catch (Exception Error)
        {
            LogError(Error);
            Trace.Note("执行失败", Error.ToString());
            string Summary = "Cursor 执行或结果协议失败 未确认任务完成 " + Error.Message;
            Result = new("failed", Summary.Length > RelayLimits.MaxTextLength ? Summary[..RelayLimits.MaxTextLength] : Summary, new());
        }
        try
        {
            Lifetime.Token.ThrowIfCancellationRequested();
            var Request = new RelayRequest(InstanceId, Item.Channel.WorkerThreadId, "relay_report", Result.ToArguments(Item.Id));
            var Pending = RelayOutbox.SavePending(Request, OutboxRoot);
            Trace.Note("回传", "结果已保存 正在回传原主会话");
            await Report(Result);
            Pending.Acknowledge();
            Trace.Note("回传完成", "结果已送达原主会话 等待验收 outcome=" + Result.Outcome);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { Trace.Note("停止", "任务执行已停止 日志保留"); }
        catch (Exception Error) { LogError(Error); Trace.Note("回传未确认", Error.ToString()); }
    }

    private void Release(string TaskId, CancellationTokenSource Lifetime)
    {
        lock (Lifetime)
        {
            RunningDict.TryRemove(TaskId, out _);
            Lifetime.Dispose();
        }
    }

    public static RelayWorkerReport ParseResult(string Line, string SessionId, string? FinalAssistant = null)
    {
        using var Outer = JsonDocument.Parse(Line);
        var Data = Outer.RootElement;
        if (Data.GetProperty("type").GetString() != "result" || Data.GetProperty("subtype").GetString() != "success" || Data.GetProperty("is_error").GetBoolean() || Data.GetProperty("session_id").GetString() != SessionId) throw new InvalidDataException("Cursor 最终结果状态或会话 ID 不匹配");
        // 终端结果会聚合多段回复 结构化回报取最后一条完整消息
        string Aggregate = Data.GetProperty("result").GetString()!;
        if (FinalAssistant is not null && !Aggregate.TrimEnd().EndsWith(FinalAssistant.TrimEnd(), StringComparison.Ordinal)) throw new InvalidDataException("Cursor 最终消息与终端结果不一致");
        return RelayWorkerReport.Parse(FinalAssistant ?? Aggregate, "Cursor");
    }
    #endregion
}
