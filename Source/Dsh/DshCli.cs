using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexInstanceManager;

public static class DshCli
{
    #region Queries
    public static DshWorkspace ResolveWorkspace(List<DshWorkspace> WorkspaceList, string? Selector)
    {
        var MatchList = WorkspaceList.Where(Value => Selector is null || Selector == "default" ? Value.Default : Value.Id == Selector || Value.Name == Selector || Path.IsPathFullyQualified(Selector) && ManagerPaths.Same(Value.Path, Selector)).ToList();
        if (MatchList.Count != 1) throw new InvalidOperationException(MatchList.Count == 0 ? "DSH 工作区未找到 请先执行 projects --instance dsh" : "DSH 工作区重名 请提供准确 ID");
        return MatchList[0];
    }

    public static async Task<object> QueryAsync(string Command, DshSettings Settings, JsonElement Arguments, CancellationToken Cancellation)
    {
        if (Command is not ("projects" or "sessions")) throw new InvalidOperationException("未知 DSH 查询 " + Command);
        string? project = Command == "sessions" ? Optional(Arguments, "project") : null;
        string? selector = Command == "sessions" ? Optional(Arguments, "session") : null;
        int offset = 0;
        if (Command == "sessions" && Arguments.TryGetProperty("offset", out var Value) &&
            (Value.ValueKind != JsonValueKind.Number || !Value.TryGetInt32(out offset) || offset < 0))
            throw new ArgumentOutOfRangeException(nameof(offset), "DSH 记录偏移必须为非负整数");
        using var Client = await DshDesktopClient.ConnectManagedAsync(Settings, Cancellation);
        var WorkspaceList = Client.Workspaces();
        if (Command == "projects") return WorkspaceList.Select(Value => new { id = Value.Id, name = Value.Name, path = Value.Path, is_default = Value.Default }).ToArray();
        var Workspace = project is null ? null : ResolveWorkspace(WorkspaceList, project);
        return (await Client.SessionsAsync(Cancellation)).Where(Session => !Session.Archived && (Workspace is null || Workspace.SessionIdList.Contains(Session.Id)) && (selector is null || selector == Session.Id || selector == Session.Title)).Skip(offset).Take(RelayLimits.PageSize).ToArray();
    }

    public static async Task<AgentHealthReport> DoctorAsync(DshSettings Settings, CancellationToken Cancellation, string? CliPath = null, ManagerSettings? ManagerSettings = null)
    {
        var checks = new List<AgentHealthCheck>();
        if (CliPath is not null && ManagerSettings is not null)
        {
            var integration = DshIntegrationInstaller.Inspect(ManagerSettings, CliPath);
            checks.Add(new("AIMoreMoreWork Skill", integration.SkillReady, integration.SkillReady ? integration.SkillPath : "未安装或未指向当前 CLI"));
            checks.Add(new("AIMoreMoreWork MCP 与调用方上下文", integration.PatchReady && integration.PluginPresent,
                integration.PatchReady && integration.PluginPresent ? integration.PatchPath : integration.Detail + " " + integration.PatchPath));
        }
        try
        {
            using var Client = await DshDesktopClient.ConnectAsync(Settings, Cancellation);
            await Client.SessionsAsync(Cancellation);
            var WorkspaceList = Client.Workspaces();
            checks.Add(new("DSH 桌面服务与认证", true, Client.Connection.Origin.AbsoluteUri));
            checks.Add(new("DSH 数据目录", true, Client.Connection.HomePath));
            checks.Add(new("DSH 工作区", WorkspaceList.Any(Value => Value.Default), "已登记 " + WorkspaceList.Count + " 个工作区"));
            return new(DshRelayRunner.InstanceId, checks);
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            checks.Insert(0, new("DSH 桌面连接", false, Error.Message));
            return new(DshRelayRunner.InstanceId, checks);
        }
    }
    #endregion

    #region Commands
    public static async Task<object> ExecuteAsync(AgentCliInvocation Call, ManagerSettings Settings, CancellationToken Cancellation)
    {
        if (Call.Command == "dsh-config")
        {
            string? Home = Call.OptionDict.GetValueOrDefault("home");
            string? Url = Call.OptionDict.GetValueOrDefault("server-url");
            if (Home is not null) Settings.Dsh.HomePath = Home == "auto" ? "" : ManagerPaths.Normalize(Home);
            if (Url is not null) Settings.Dsh.ServerUrl = Url == "auto" ? "" : DshDiscovery.ValidateOrigin(Url).AbsoluteUri;
            if (Home is not null || Url is not null) SettingsStore.Save(Settings);
            return new { home = Settings.Dsh.HomePath, server_url = Settings.Dsh.ServerUrl, discovery = "空值自动发现 DSH_HOME 与 DSH_SERVER_URL 可覆盖自动值 配置优先" };
        }
        string Required(string Name) => Call.OptionDict.GetValueOrDefault(Name) ?? throw new InvalidOperationException("缺少 --" + Name);
        switch (Call.Command)
        {
            case "dsh-create":
            {
                string RequestId = Required("request-id");
                string Title = Required("title");
                if (Title.Length > 120) throw new InvalidOperationException("会话标题最多 120 字符");
                using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Cancellation);
                var Workspace = ResolveWorkspace(Client.Workspaces(), Call.OptionDict.GetValueOrDefault("project"));
                string Id = "session-" + new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("mmcodex-dsh-create/" + RequestId)).AsSpan(0, 16)).ToString("D");
                var Existing = (await Client.SessionsAsync(Cancellation)).SingleOrDefault(Value => Value.Id == Id);
                if (Existing is not null)
                {
                    if (Existing.Archived || Existing.Title != Title || !Workspace.SessionIdList.Contains(Id)) throw new InvalidOperationException("此 request-id 已用于不同内容或已归档的会话 请核对原结果");
                    return new { session_id = Id, title = Title, workspace_id = Workspace.Id, reused = true };
                }
                await Client.CreateAsync(Workspace.Id, Title, Id, Cancellation);
                return new { session_id = Id, title = Title, workspace_id = Workspace.Id, reused = false };
            }
            case "dsh-rename":
            {
                string id = Required("session-id");
                string title = Required("title");
                using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Cancellation);
                return await Client.RenameAsync(id, title, Cancellation);
            }
            case "dsh-send":
            {
                string id = Text(Call.Arguments, "session_id");
                string requestId = Text(Call.Arguments, "request_id");
                string message = Text(Call.Arguments, "message");
                using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Cancellation);
                var Session = await Client.SessionAsync(id, Cancellation);
                if (Session.Running) throw new InvalidOperationException("DSH 会话正在执行 请等待原轮次结束 不自动插队");
                await Client.PromptAsync(id, requestId, message, Cancellation);
                return new { accepted = true, session_id = id, request_id = requestId, instruction = "已受理不代表完成 使用 dsh-reply 按同一 request-id 读取回复 发送结果不明时先读取原请求 不换 ID 重发" };
            }
            case "dsh-reply":
            {
                string id = Required("session-id");
                string requestId = Required("request-id");
                using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Cancellation);
                var Reply = await Client.ReplyAsync(id, requestId, Cancellation);
                return new { completed = Reply is not null, reply = Reply };
            }
            default: throw new InvalidOperationException("未知 DSH 命令 " + Call.Command);
        }
    }

    private static string? Optional(JsonElement Value, string Name)
    {
        if (!Value.TryGetProperty(Name, out var Property) || Property.ValueKind == JsonValueKind.Null) return null;
        if (Property.ValueKind != JsonValueKind.String) throw new ArgumentException("DSH 参数必须为字符串 " + Name);
        return Property.GetString();
    }

    private static string Text(JsonElement Value, string Name)
    {
        string? text = Optional(Value, Name);
        return !string.IsNullOrWhiteSpace(text) ? text : throw new InvalidOperationException("缺少或空参数 " + Name);
    }
    #endregion
}
