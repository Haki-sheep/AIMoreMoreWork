using System.Text.Json;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

public sealed partial class AgentManagementService
{
    private async Task ReconcileLocalAgentAsync(ManagerSettings Settings, string Caller, string Thread, RelayTask Item,
        string SessionId, CancellationToken Cancellation)
    {
        if (Item.Channel.WorkerInstance.Id != OpenCodeWorkbenchProvider.Instance)
            throw new InvalidOperationException("Devin ACP 缺少可核对的原轮次终态，请在原会话检查结果");
        using var provider = new OpenCodeWorkbenchProvider();
        if (SessionId != Item.Channel.WorkerThreadId || Item.Channel.LocalAgentServer != await provider.ServerIdentityAsync(Cancellation))
            throw new InvalidOperationException("请使用原 OpenCode 服务与原生会话 ID 核对");
        var sessions = await provider.ListExternalSessionsAsync(Settings, OpenCodeWorkbenchProvider.Instance,
            Item.Channel.WorkingDirectory, Cancellation);
        var session = sessions.SingleOrDefault(row => row.ExternalSessionId == SessionId)
            ?? throw new InvalidOperationException("找不到原 OpenCode 会话 " + SessionId);
        await Coordinator.ReconcileAsync(Caller, Thread, Item.Id, SessionId, session.Title);
    }

    internal static async Task<object> QueryLocalAgentAsync(string Command, string Instance, ManagerSettings Settings,
        JsonElement Arguments, CancellationToken Cancellation)
    {
        using var provider = LocalAgentRelay.CreateProvider(Instance);
        var rows = await provider.ListExternalSessionsAsync(Settings, Instance, OptionalText(Arguments, "cwd"), Cancellation);
        if (Command == "projects")
            return rows.Select(row => row.Cwd).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(cwd => new { id = cwd, path = cwd, name = Path.GetFileName(cwd) }).ToArray();

        string? directory = OptionalText(Arguments, "project");
        string? id = OptionalText(Arguments, "session");
        int offset = Number(Arguments, "offset", 0);
        if (offset < 0) throw new InvalidOperationException("offset 不能小于零");
        var matches = rows.Where(row => (id is null || row.ExternalSessionId == id) &&
            (directory is null || ManagerPaths.Same(row.Cwd, directory))).ToList();
        return new { instance_id = Instance, offset, total = matches.Count, sessions = matches.Skip(offset).Take(RelayLimits.PageSize)
            .Select(row => new { id = row.ExternalSessionId, title = row.Title, cwd = row.Cwd, running = row.Running, updated_at = row.UpdatedAt }) };
    }

    private async Task<object> StartLocalAgentAsync(ManagerSettings Settings, string Instance, AgentCaller Main, JsonElement Arguments,
        RelayTask? Existing, RelayWorkspace Workspace, string Key, string FormationRunId, RelayAgentLimits Limits,
        RelayAgentLimits WorkerLimits, List<string> Warnings, string ReviewMode, CancellationToken Cancellation)
    {
        var runner = Coordinator.LocalAgents ?? throw new InvalidOperationException("当前管理器未启用 " + Instance);
        string? title = OptionalText(Arguments, "create_title");
        string? id = OptionalText(Arguments, "session");
        if ((title is null) == (id is null)) throw new InvalidOperationException("session 与 create_title 必须且只能提供一个");
        if (title?.Length > 120) throw new InvalidOperationException("create_title 最多 120 字符");
        string? requestedCwd = OptionalText(Arguments, "cwd");
        string cwd;
        string workerTitle;
        if (title is not null)
        {
            cwd = OpenCodeWorkbenchProvider.RequireDirectory(requestedCwd ?? "");
            workerTitle = title;
        }
        else if (Existing is not null && Existing.Channel.WorkerInstance.Id == Instance && Existing.Channel.WorkerThreadId == id)
        {
            cwd = Existing.Channel.WorkingDirectory;
            workerTitle = Existing.Channel.WorkerTitle;
        }
        else
        {
            var sessions = await runner.Provider(Instance).ListExternalSessionsAsync(Settings, Instance, requestedCwd, Cancellation);
            var session = sessions.SingleOrDefault(row => row.ExternalSessionId == id)
                ?? throw new InvalidOperationException("找不到原生会话 ID " + id);
            cwd = OpenCodeWorkbenchProvider.RequireDirectory(session.Cwd);
            workerTitle = session.Title;
        }
        if (requestedCwd is not null && !ManagerPaths.Same(OpenCodeWorkbenchProvider.RequireDirectory(requestedCwd), cwd))
            throw new InvalidOperationException("复用会话须沿用原工作目录");

        string localAgentServer = Instance == OpenCodeWorkbenchProvider.Instance
            ? await runner.OpenCodeServerIdentityAsync(Cancellation)
            : "";
        var channel = new RelayChannel
        {
            MainInstance = Main.Profile, MainThreadId = Main.ThreadId, MainTitle = Main.Title, MainDshServerUrl = Main.DshServerUrl,
            WorkerInstance = LocalAgentRelay.Profile(Instance), WorkerThreadId = id ?? "", WorkerTitle = workerTitle,
            WorkingDirectory = cwd, CreateTitle = title ?? "", FormationRunId = FormationRunId,
            LocalAgentServer = localAgentServer,
            TimeoutMinutes = Number(Arguments, "timeout_minutes", 60)
        };
        var item = await Coordinator.DispatchAsync(Main.Profile.Id, Main.ThreadId, Key, Text(Arguments, "title"),
            Text(Arguments, "instructions"), Text(Arguments, "acceptance"), channel, Limits.SessionMax, Limits.SubagentMax,
            CrossAgentMax: Limits.CrossAgentMax, WorkerLimits: WorkerLimits, TreeBudget: ReadTreeBudget(Arguments),
            Workspace: Workspace, ReviewMode: ReviewMode, LocalAgentSettings: Settings);
        return new
        {
            task_id = item.Id, state = RelayLimits.StateText(item.State), instance_id = Instance,
            thread_id = item.Channel.WorkerThreadId, cwd = item.Channel.WorkingDirectory, worker_limits = item.WorkerLimits,
            warnings = Warnings, review_mode = item.ReviewMode, review = DescribeReview(item),
            instruction = item.State == eRelayState.Running ? RelayLimits.WaitInstruction(item) : "按已保存的任务状态继续处理"
        };
    }
}
