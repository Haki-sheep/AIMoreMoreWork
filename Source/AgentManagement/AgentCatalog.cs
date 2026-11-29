using System.Text.Json;

namespace CodexInstanceManager;

public sealed record AgentProject(string Id, string Name, string Path, bool IsGitRepository);
public sealed record AgentSession(string Id, string Title, string ProjectId, string Cwd);

public interface IAgentCatalog
{
    Task<List<AgentProject>> ProjectsAsync(InstanceProfile Instance, CancellationToken Cancellation);
    List<AgentSession> Sessions(InstanceProfile Instance, AgentProject? Project, string? Selector, int Offset);
    AgentSession Session(InstanceProfile Instance, string Id);
    Task RequireIdleAsync(InstanceProfile Instance, string ThreadId, CancellationToken Cancellation);
    Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, CancellationToken Cancellation);
    Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, string Model, string Thinking, CancellationToken Cancellation)
        => Model.Length == 0 && Thinking.Length == 0
            ? CreateAsync(Instance, Project, Title, Prompt, Cancellation)
            : throw new NotSupportedException("当前会话目录不支持指定 Codex 模型或推理档位");
    Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Cwd, string Title, string Prompt, string Model, string Thinking, CancellationToken Cancellation)
        => Project is not null || Cwd.Length == 0
            ? CreateAsync(Instance, Project, Title, Prompt, Model, Thinking, Cancellation)
            : throw new NotSupportedException("当前会话目录不支持指定独立 Codex 会话的 cwd");
}

public sealed class AgentCatalog : IAgentCatalog
{
    /// <summary> 桌面启动与调用边界 </summary>
    private readonly IAgentDesktopBridge Desktop;

    public AgentCatalog(IAgentDesktopBridge? Desktop = null) => this.Desktop = Desktop ?? new AgentDesktopBridge();

    public async Task<List<AgentProject>> ProjectsAsync(InstanceProfile Instance, CancellationToken Cancellation)
    {
        await Desktop.EnsureAvailableAsync(Instance, Cancellation);
        string Caller = LatestThread(Instance);
        var Data = await Desktop.CallAsync(Instance, Caller, "list_projects", new { }, Cancellation);
        return ReadProjects(Data);
    }

    internal static async Task<IReadOnlyList<AgentProject>> ProjectsOnRunningDesktopAsync(InstanceProfile Instance, CancellationToken Cancellation)
    {
        string Caller = LatestThread(Instance);
        var Data = await DesktopRelayBridge.CallLifecycleAsync(Instance, Caller, "list_projects", new { }, Cancellation);
        return ReadProjects(Data);
    }

    private static List<AgentProject> ReadProjects(JsonElement Data)
    {
        return Data.GetProperty("projects").EnumerateArray()
            .Where(Item => Item.GetProperty("projectKind").GetString() == "local" && Item.GetProperty("hostId").GetString() == "local")
            .Select(Item => new AgentProject(Item.GetProperty("projectId").GetString()!, Item.GetProperty("label").GetString()!, Item.GetProperty("path").GetString()!, Item.GetProperty("isGitRepository").GetBoolean())).ToList();
    }

    public List<AgentSession> Sessions(InstanceProfile Instance, AgentProject? Project, string? Selector, int Offset)
    {
        if (Offset < 0) throw new ArgumentOutOfRangeException(nameof(Offset));
        using var Database = ConversationDatabase.Open(Path.Combine(Instance.HomePath, "state_5.sqlite"), true);
        Database.CreateFunction("manager_path", (string Value) => NormalizePath(Value));
        using var Command = Database.CreateCommand();
        string ProjectFilter = Project is null ? "" : " AND (project_id IN ($project,$mappedProject) OR (project_id IS NULL AND CASE WHEN cwd<>'' THEN manager_path(cwd) END=$path))";
        Command.CommandText = "SELECT id,COALESCE(NULLIF(name,''),title),COALESCE(project_id,''),cwd FROM threads WHERE archived=0" + ProjectFilter + " AND ($selector IS NULL OR id=$selector OR COALESCE(NULLIF(name,''),title)=$selector) ORDER BY CASE WHEN id=$selector THEN 0 ELSE 1 END,updated_at DESC,id LIMIT $limit OFFSET $offset";
        if (Project is not null)
        {
            Command.Parameters.AddWithValue("$project", Project.Id);
            Command.Parameters.AddWithValue("$mappedProject", ResolveStoredProjectId(Instance, Project.Id));
            Command.Parameters.AddWithValue("$path", NormalizePath(Project.Path));
        }
        Command.Parameters.AddWithValue("$selector", (object?)Selector ?? DBNull.Value);
        Command.Parameters.AddWithValue("$limit", RelayLimits.PageSize);
        Command.Parameters.AddWithValue("$offset", Offset);
        using var Reader = Command.ExecuteReader();
        var ResultList = new List<AgentSession>();
        while (Reader.Read()) ResultList.Add(new(Reader.GetString(0), Reader.GetString(1), Reader.GetString(2), Reader.GetString(3)));
        return ResultList;
    }

    private static string ResolveStoredProjectId(InstanceProfile Instance, string ProjectId)
    {
        string StatePath = Path.Combine(Instance.HomePath, ".codex-global-state.json");
        if (!File.Exists(StatePath)) return ProjectId;
        using var State = JsonDocument.Parse(File.ReadAllText(StatePath));
        if (!State.RootElement.TryGetProperty("app-server-project-id-by-legacy-project-id-by-host", out var Hosts)) return ProjectId;
        foreach (var Host in Hosts.EnumerateObject())
            if (Host.Name.StartsWith("local:", StringComparison.Ordinal) && ManagerPaths.Same(Host.Name[6..], Instance.HomePath) && Host.Value.TryGetProperty(ProjectId, out var StoredId))
                return StoredId.GetString() ?? throw new InvalidDataException("项目 ID 映射为空 " + ProjectId);
        return ProjectId;
    }

    public AgentSession Session(InstanceProfile Instance, string Id)
    {
        using var Database = ConversationDatabase.Open(Path.Combine(Instance.HomePath, "state_5.sqlite"), true);
        using var Command = Database.CreateCommand();
        Command.CommandText = "SELECT id,COALESCE(NULLIF(name,''),title),COALESCE(project_id,''),cwd FROM threads WHERE id=$id AND archived=0";
        Command.Parameters.AddWithValue("$id", Id);
        using var Reader = Command.ExecuteReader();
        if (!Reader.Read()) throw new InvalidOperationException("实例内没有此未归档会话 " + Instance.Name + " / " + Id);
        return new(Reader.GetString(0), Reader.GetString(1), Reader.GetString(2), Reader.GetString(3));
    }

    public async Task RequireIdleAsync(InstanceProfile Instance, string ThreadId, CancellationToken Cancellation)
    {
        await Desktop.EnsureAvailableAsync(Instance, Cancellation);
        string Status = await ReadStatusAsync(Instance, ThreadId, Cancellation);
        if (Status == "notLoaded")
        {
            await Desktop.CallAsync(Instance, ThreadId, "navigate_to_codex_page", new { threadId = ThreadId }, Cancellation);
            for (int attemptCount = 0; attemptCount < 40 && Status == "notLoaded"; attemptCount++)
            {
                await Task.Delay(250, Cancellation);
                Status = await ReadStatusAsync(Instance, ThreadId, Cancellation);
            }
        }
        if (Status != "idle") throw new InvalidOperationException("目标会话尚未空闲 当前状态 " + Status + " 请结束当前任务后再启动联调");
    }

    private async Task<string> ReadStatusAsync(InstanceProfile Instance, string ThreadId, CancellationToken Cancellation)
    {
        var Data = await Desktop.CallAsync(Instance, ThreadId, "read_thread", new { threadId = ThreadId, hostId = "local", turnLimit = 1, includeOutputs = false, maxOutputCharsPerItem = 0 }, Cancellation);
        return Data.GetProperty("thread").GetProperty("status").GetProperty("type").GetString()!;
    }

    public Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, CancellationToken Cancellation)
        => CreateAsync(Instance, Project, Title, Prompt, "", "", Cancellation);

    public async Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Title, string Prompt, string Model, string Thinking, CancellationToken Cancellation)
    {
        await Desktop.EnsureAvailableAsync(Instance, Cancellation);
        object Target = Project is null ? new { type = "projectless" } : new { type = "project", projectId = Project.Id, environment = new { type = "local" } };
        var Arguments = new Dictionary<string, object> { ["title"] = Title, ["prompt"] = Prompt, ["target"] = Target };
        if (Model.Length != 0) Arguments["model"] = Model;
        if (Thinking.Length != 0) Arguments["thinking"] = Thinking;
        var Data = await Desktop.CallAsync(Instance, LatestThread(Instance), "create_thread", Arguments, Cancellation);
        if (!Data.TryGetProperty("threadId", out var Id)) throw new IOException("桌面未返回就绪会话 ID 请人工核对创建结果 不得重复创建 " + Data.GetRawText());
        return new(Id.GetString()!, Title, "active");
    }

    public async Task<RelayThread> CreateAsync(InstanceProfile Instance, AgentProject? Project, string Cwd, string Title, string Prompt,
        string Model, string Thinking, CancellationToken Cancellation)
    {
        if (Project is not null || Cwd.Length == 0)
            return await CreateAsync(Instance, Project, Title, Prompt, Model, Thinking, Cancellation);
        await Desktop.EnsureAvailableAsync(Instance, Cancellation);
        using var Provider = new Workbench.CodexWorkbenchProvider();
        var Session = await Provider.MaterializeSessionAsync(new ManagerSettings { InstanceList = [Instance] }, Instance.Id,
            Title, Cwd, Model, Thinking, Cancellation) ?? throw new IOException("Codex 未返回新会话 ID");
        if (Session.Cwd.Length == 0 || NormalizePath(Session.Cwd) != NormalizePath(Cwd))
            throw new IOException("Codex 已创建会话 " + Session.ExternalSessionId + " 但工作目录与 cwd 不一致 请核对原会话 禁止重复创建");
        var Arguments = new Dictionary<string, object> { ["threadId"] = Session.ExternalSessionId, ["hostId"] = "local", ["prompt"] = Prompt };
        if (Model.Length != 0) Arguments["model"] = Model;
        if (Thinking.Length != 0) Arguments["thinking"] = Thinking;
        try { await Desktop.CallAsync(Instance, Session.ExternalSessionId, "send_message_to_thread", Arguments, Cancellation); }
        catch (Exception Error) when (Error is IOException or InvalidOperationException or TimeoutException or OperationCanceledException or JsonException)
        {
            throw new IOException("Codex 已创建会话 " + Session.ExternalSessionId + " 首次消息待核对 禁止重复创建 原因 " + Error.Message, Error);
        }
        return new(Session.ExternalSessionId, Session.Title, "active");
    }

    public static string NormalizePath(string Value)
    {
        if (Value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) Value = @"\\" + Value[8..];
        else if (Value.StartsWith(@"\\?\", StringComparison.Ordinal)) Value = Value[4..];
        return ManagerPaths.Normalize(Value).ToUpperInvariant();
    }

    private static string LatestThread(InstanceProfile Instance)
    {
        using var Database = ConversationDatabase.Open(Path.Combine(Instance.HomePath, "state_5.sqlite"), true);
        return ConversationDatabase.Scalar(Database, "SELECT id FROM threads ORDER BY updated_at DESC LIMIT 1") as string ?? throw new InvalidOperationException("目标实例没有桌面桥接所需的会话上下文 请先完成首次登录并创建一个会话 " + Instance.Name);
    }
}
