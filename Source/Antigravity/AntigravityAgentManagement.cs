using System.Text.Json;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

public sealed partial class AgentManagementService
{
    private static async Task<object> ListAntigravitySessionsAsync(JsonElement Arguments, CancellationToken Cancellation)
    {
        if (OptionalText(Arguments, "project") is not null) throw new InvalidOperationException("Antigravity 本地会话请按 ID 或完整标题查找");
        string? Selector = OptionalText(Arguments, "session");
        int Offset = Number(Arguments, "offset", 0);
        if (Offset < 0) throw new InvalidOperationException("offset 不能小于零");
        var SessionList = SelectAntigravitySessions(await AntigravityAcpClient.ListAvailableAsync(Cancellation), Selector, PreferWorkbench: true);
        return new
        {
            instance_id = AntigravityRelayRunner.InstanceId,
            offset = Offset,
            total = SessionList.Count,
            sessions = SessionList.Skip(Offset).Take(50).Select(Session => new
            {
                id = Session.Id, title = Session.Title, cwd = Session.Cwd, running = Session.Running, updated_at = Session.UpdatedAt
            }).ToList()
        };
    }

    private static bool MatchesAntigravity(AntigravitySession Session, string? Selector) =>
        Selector is null || Session.Id.Equals(Selector, StringComparison.OrdinalIgnoreCase) || Session.Title == Selector;

    private static List<AntigravitySession> SelectAntigravitySessions(List<AntigravitySession> NativeList, string? Selector, bool PreferWorkbench)
    {
        if (Selector is null) return NativeList;
        var Exact = NativeList.Find(Session => Session.Id.Equals(Selector, StringComparison.OrdinalIgnoreCase));
        if (Exact is not null) return [Exact];
        if (PreferWorkbench)
        {
            var RegisteredList = WorkbenchLeaseRegistry.FindNamedSessions(eWorkbenchProviderKind.Antigravity, AntigravityRelayRunner.InstanceId, Selector, null);
            if (RegisteredList.Any(Registered => Registered.Id.Length == 0))
                throw new InvalidOperationException("工作台同名会话尚未绑定原生 ID 请在目标会话发送首条消息后重试：" + Selector);
            var PreferredList = NativeList.Where(Session => Session.Cwd.Length != 0 && RegisteredList.Any(Registered =>
                Session.Id == Registered.Id && ManagerPaths.Same(Session.Cwd, Registered.Cwd))).ToList();
            if (RegisteredList.Count != 0)
            {
                if (PreferredList.Count != RegisteredList.Count)
                    throw new InvalidOperationException("工作台同名会话的原生 ID 或目录尚未核实 请按确切会话 ID 重试：" + Selector);
                return PreferredList;
            }
        }
        return NativeList.Where(Session => MatchesAntigravity(Session, Selector)).ToList();
    }

    private async Task<object> StartAntigravityAsync(AgentCaller Main, JsonElement Arguments, RelayTask? Existing,
        RelayWorkspace? Workspace, string Key, string FormationRunId, RelayAgentLimits Limits, RelayAgentLimits WorkerLimits,
        List<string> WarningList, string ReviewMode, CancellationToken Cancellation)
    {
        var (Caller, ThreadId, MainTitle, MainDshServerUrl) = Main;
        string? CreateTitle = OptionalText(Arguments, "create_title");
        string? Selector = OptionalText(Arguments, "session");
        if ((CreateTitle is null) == (Selector is null)) throw new InvalidOperationException("session 与 create_title 必须且只能提供一个");
        if (CreateTitle?.Length > 120) throw new InvalidOperationException("create_title 最多 120 字符");
        string Cwd = OptionalText(Arguments, "cwd") ?? "";
        if (Selector is not null && Cwd.Length != 0) throw new InvalidOperationException("复用 Antigravity 会话时沿用原工作目录");
        if (Cwd.Length != 0)
        {
            if (!Path.IsPathFullyQualified(Cwd) || !Directory.Exists(Cwd)) throw new InvalidOperationException("cwd 必须是存在的绝对目录");
            Cwd = ManagerPaths.Normalize(Cwd);
        }
        string WorkerId = "";
        string WorkerTitle = CreateTitle ?? "";
        if (Selector is not null)
        {
            if (Existing?.Channel.WorkerInstance.Id == AntigravityRelayRunner.InstanceId &&
                (Existing.Channel.WorkerThreadId.Equals(Selector, StringComparison.OrdinalIgnoreCase) || Existing.Channel.WorkerTitle == Selector))
            {
                WorkerId = Existing.Channel.WorkerThreadId;
                WorkerTitle = Existing.Channel.WorkerTitle;
                Cwd = Existing.Channel.WorkingDirectory;
            }
            else
            {
                var Session = Unique(SelectAntigravitySessions(await AntigravityAcpClient.ListAvailableAsync(Cancellation), Selector, FormationRunId.Length == 0),
                    "Antigravity 会话", Value => Value.Id, Value => Value.Title);
                if (Session.Running) throw new InvalidOperationException("Antigravity 桌面会话正在执行");
                WorkerId = Session.Id;
                WorkerTitle = Session.Title;
                Cwd = Session.Cwd;
            }
        }
        var Route = new RelayChannel
        {
            FormationRunId = FormationRunId,
            MainInstance = Caller, MainThreadId = ThreadId, MainTitle = MainTitle, MainDshServerUrl = MainDshServerUrl,
            WorkerInstance = new() { Id = AntigravityRelayRunner.InstanceId, Name = AntigravityRelayRunner.Name, HomePath = AntigravityDesktopClient.HomePath },
            WorkerThreadId = WorkerId, WorkerTitle = WorkerTitle, CreateTitle = CreateTitle ?? "",
            WorkingDirectory = Cwd, TimeoutMinutes = Number(Arguments, "timeout_minutes", 60)
        };
        var Item = await Coordinator.DispatchAsync(Caller.Id, ThreadId, Key, Text(Arguments, "title"), Text(Arguments, "instructions"), Text(Arguments, "acceptance"), Route,
            Limits.SessionMax, Limits.SubagentMax, CrossAgentMax: Limits.CrossAgentMax,
            WorkerLimits: WorkerLimits, TreeBudget: ReadTreeBudget(Arguments), Workspace: Workspace, ReviewMode: ReviewMode);
        return new
        {
            task_id = Item.Id, state = RelayLimits.StateText(Item.State), instance_id = AntigravityRelayRunner.InstanceId,
            thread_id = Item.Channel.WorkerThreadId, cwd = Item.Channel.WorkingDirectory, worker_limits = Item.WorkerLimits, warnings = WarningList,
            review_mode = Item.ReviewMode, review = DescribeReview(Item),
            instruction = Item.State == eRelayState.Running ? RelayLimits.WaitInstruction(Item) : "按已保存的任务状态继续处理"
        };
    }
}
