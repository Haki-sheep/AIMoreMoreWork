using System.Text.Json;
using System.Text.Json.Nodes;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

public sealed partial class AgentManagementService
{
    private static readonly object NativeCliRegistrationGate = new();
    private readonly Func<ManagerSettings, eWorkbenchProviderKind, RelayCliSession, string, CancellationToken, Task<RelayCliSession?>> ReadNativeCliSession;
    private readonly Func<eWorkbenchProviderKind, RelayCliSessionStore> OpenRelayCliSessions;

    private List<AgentSession> ListCodexSessions(InstanceProfile Target, AgentProject? Project, string? Selector, int Offset)
    {
        var NativeList = Catalog.Sessions(Target, Project, Selector, Offset);
        if (Selector is null || Offset != 0) return NativeList;
        var Exact = NativeList.Find(Item => Item.Id == Selector);
        if (Exact is not null) return [Exact];
        var RegisteredList = FindRegisteredCodexSessions(Target, Project, Selector);
        return RegisteredList.Count == 0 ? NativeList : RegisteredList;
    }

    private AgentSession SelectCodexSession(InstanceProfile Target, AgentProject? Project, string Selector, RelayTask? Existing, bool PreferWorkbench)
    {
        var NativeList = Catalog.Sessions(Target, Project, Selector, 0);
        var Exact = NativeList.Find(Item => Item.Id == Selector);
        if (Exact is not null) return Exact;
        if (Existing?.Channel is { } Channel && Channel.WorkerInstance.Id == Target.Id && Channel.WorkerThreadId.Length != 0 &&
            (Channel.WorkerThreadId == Selector || Channel.WorkerTitle == Selector))
            return new(Channel.WorkerThreadId, Channel.WorkerTitle, Channel.ProjectId, Channel.WorkingDirectory);
        if (PreferWorkbench)
        {
            var RegisteredList = FindRegisteredCodexSessions(Target, Project, Selector);
            if (RegisteredList.Count != 0) return Unique(RegisteredList, "工作台会话", Item => Item.Id, Item => Item.Title);
        }
        return Unique(NativeList, "会话", Item => Item.Id, Item => Item.Title);
    }

    private List<AgentSession> FindRegisteredCodexSessions(InstanceProfile Target, AgentProject? Project, string Selector)
    {
        var ResultList = new List<AgentSession>();
        foreach (var Registered in WorkbenchLeaseRegistry.FindNamedSessions(eWorkbenchProviderKind.Codex, Target.Id, Selector, Project?.Path))
        {
            var Native = Catalog.Sessions(Target, Project, Registered.Id, 0).Find(Item => Item.Id == Registered.Id);
            if (Native is null || Native.Cwd.Length == 0 || !ManagerPaths.Same(Native.Cwd, Registered.Cwd)) continue;
            ResultList.Add(Native with { Title = Registered.Title });
        }
        return ResultList;
    }

    private async Task<JsonElement> PreferRegisteredExternalSessionAsync(ManagerSettings Settings, string InstanceId, JsonElement Arguments,
        RelayTask? Existing, CancellationToken Cancellation)
    {
        string? selector = OptionalText(Arguments, "session");
        if (selector is null) return Arguments;
        if (Existing?.Channel is { } Channel && Channel.WorkerInstance.Id == InstanceId && Channel.WorkerThreadId.Length != 0 &&
            (Channel.WorkerThreadId == selector || Channel.WorkerTitle == selector))
            return ReplaceSessionSelector(Arguments, Channel.WorkerThreadId);

        var eProvider = InstanceId switch
        {
            CursorRelayRunner.InstanceId => eWorkbenchProviderKind.Cursor,
            ClaudeRelayRunner.InstanceId => eWorkbenchProviderKind.Claude,
            _ => eWorkbenchProviderKind.Dsh
        };
        string? cwd = eProvider == eWorkbenchProviderKind.Dsh ? null : OptionalText(Arguments, "cwd");
        var RegisteredList = WorkbenchLeaseRegistry.FindNamedSessions(eProvider, InstanceId, selector, cwd);
        if (RegisteredList.Count == 0) return Arguments;
        var ValidList = new List<WorkbenchRegisteredSession>();
        if (eProvider == eWorkbenchProviderKind.Dsh)
        {
            if (Coordinator.Dsh is null) return Arguments;
            using var Client = await DshDesktopClient.ConnectManagedAsync(Settings.Dsh, Cancellation);
            string? project = OptionalText(Arguments, "project");
            var Project = project is null ? null : DshCli.ResolveWorkspace(Client.Workspaces(), project);
            var NativeList = (await Client.SessionsAsync(Cancellation)).Where(Item =>
                !Item.Archived && (Project is null || Project.SessionIdList.Contains(Item.Id))).ToList();
            if (NativeList.Any(Item => Item.Id == selector)) return Arguments;
            ValidList.AddRange(RegisteredList.Where(Registered => NativeList.Any(Item => Item.Id == Registered.Id &&
                Item.Cwd.Length != 0 && ManagerPaths.Same(Item.Cwd, Registered.Cwd))));
        }
        else
        {
            return await PreferNativeCliSessionAsync(Settings, eProvider, selector, RegisteredList, Arguments, Cancellation).ConfigureAwait(false);
        }
        return ValidList.Count == 0 ? Arguments : ReplaceSessionSelector(Arguments,
            Unique(ValidList, "工作台会话", Item => Item.Id, Item => Item.Title).Id);
    }

    private async Task<JsonElement> PreferNativeCliSessionAsync(ManagerSettings Settings, eWorkbenchProviderKind Provider, string Selector,
        List<WorkbenchRegisteredSession> RegisteredList, JsonElement Arguments, CancellationToken Cancellation)
    {
        var Store = OpenRelayCliSessions(Provider);
        if (Guid.TryParseExact(Selector, "D", out _))
        {
            if (Store.Find(Selector) is not null) return Arguments;
            var Exact = RegisteredList.Find(Registered => Registered.Id.Equals(Selector, StringComparison.OrdinalIgnoreCase));
            if (Exact is not null) RegisteredList = [Exact];
        }

        var ValidList = new List<RelayCliSession>();
        foreach (var Registered in RegisteredList)
        {
            if (!Guid.TryParseExact(Registered.Id, "D", out _)) continue;
            RelayCliSession? Native;
            try
            {
                Native = await ReadNativeCliSession(Settings, Provider,
                    new(Registered.Id, Registered.Title, Registered.Cwd, Registered.Model, ""), Registered.Thinking, Cancellation).ConfigureAwait(false);
            }
            catch (Exception Error) when (Provider == eWorkbenchProviderKind.Cursor && !Cancellation.IsCancellationRequested &&
                Error is IOException or TimeoutException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or
                    System.ComponentModel.Win32Exception or JsonException)
            {
                throw UnverifiedCursorWorkbenchSession(Selector, Error);
            }
            if (Native is not null && Native.Id == Registered.Id && Native.Cwd.Length != 0 && ManagerPaths.Same(Native.Cwd, Registered.Cwd))
                ValidList.Add(Native);
        }
        if (ValidList.Count == 0)
        {
            if (Provider == eWorkbenchProviderKind.Cursor) throw UnverifiedCursorWorkbenchSession(Selector);
            return Arguments;
        }
        var Selected = Unique(ValidList, "工作台会话", Item => Item.Id, Item => Item.Title);
        lock (NativeCliRegistrationGate)
        {
            Cancellation.ThrowIfCancellationRequested();
            var Existing = Store.Find(Selected.Id);
            if (Existing is not null && !ManagerPaths.Same(Existing.Cwd, Selected.Cwd))
                throw new InvalidOperationException("工作台原生会话的目录与联调登记不一致");
            if (Existing is null)
            {
                if (Provider == eWorkbenchProviderKind.Cursor) RequireCursor().RememberWorkbenchOrigin(Selected.Id);
                Store.Save(Selected);
            }
        }
        return ReplaceSessionSelector(Arguments, Selected.Id);
    }

    private static InvalidOperationException UnverifiedCursorWorkbenchSession(string Selector, Exception? Cause = null) =>
        new($"已匹配 Cursor 工作台会话「{Selector}」，但无法在 Cursor 原生记录中核验会话 ID 与目录，请提供精确 session ID 确认目标", Cause);

    private static async Task<RelayCliSession?> ReadNativeCliSessionAsync(ManagerSettings Settings, eWorkbenchProviderKind Provider,
        RelayCliSession Registered, string Thinking, CancellationToken Cancellation)
    {
        if (Provider == eWorkbenchProviderKind.Claude)
            return await ClaudeWorkbenchProvider.ReadNativeRelaySessionAsync(Registered, Cancellation).ConfigureAwait(false);
        using var Cursor = new CursorWorkbenchProvider();
        return await Cursor.ReadNativeRelaySessionAsync(Settings, Registered, Thinking, Cancellation).ConfigureAwait(false);
    }

    private static RelayCliSessionStore OpenCliSessionStore(eWorkbenchProviderKind Provider)
    {
        string instanceId = Provider == eWorkbenchProviderKind.Cursor ? CursorRelayRunner.InstanceId : ClaudeRelayRunner.InstanceId;
        return new(Path.Combine(RelayLimits.Root, instanceId, "sessions"), Provider == eWorkbenchProviderKind.Cursor ? "Cursor" : "Claude Code");
    }

    private static JsonElement ReplaceSessionSelector(JsonElement Arguments, string Id)
    {
        var Request = JsonNode.Parse(Arguments.GetRawText())!.AsObject();
        Request["session"] = Id;
        return JsonSerializer.SerializeToElement(Request);
    }
}
