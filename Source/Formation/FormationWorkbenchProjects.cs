namespace CodexInstanceManager;

public sealed partial class FormationService
{
    internal async Task ValidateWorkbenchProjectsAsync(IReadOnlyList<FormationMember> MemberList, CancellationToken Cancellation)
    {
        var Settings = LoadSettings();
        var ValidatedHashList = new HashSet<(string InstanceId, string Project)>();
        foreach (var Member in MemberList)
        {
            if (Member.DispatchMode == eFormationDispatchMode.Native || !Path.IsPathFullyQualified(Member.Project) ||
                (IsExternal(Member.InstanceId) && Member.InstanceId != DshRelayRunner.InstanceId) ||
                !ValidatedHashList.Add((Member.InstanceId, Member.Project))) continue;
            try
            {
                Cancellation.ThrowIfCancellationRequested();
                if (Member.InstanceId == DshRelayRunner.InstanceId)
                {
                    using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Cancellation).ConfigureAwait(false);
                    var Workspace = DshCli.ResolveWorkspace(Client.Workspaces(), Member.Project);
                    if (!ManagerPaths.Same(Workspace.Path, Member.Project)) throw new InvalidOperationException("DSH 工作区路径不匹配");
                }
                else
                {
                    var Profile = AgentManagementService.ResolveInstance(Settings, Member.InstanceId);
                    var ProjectList = await (Catalog ?? new AgentCatalog()).ProjectsAsync(Profile, Cancellation).ConfigureAwait(false);
                    string path = AgentCatalog.NormalizePath(Member.Project);
                    var MatchList = ProjectList.Where(Project => Project.Id == Member.Project || Project.Name == Member.Project ||
                        AgentCatalog.NormalizePath(Project.Path) == path).ToList();
                    if (MatchList.Count != 1 || AgentCatalog.NormalizePath(MatchList[0].Path) != path)
                        throw new InvalidOperationException(MatchList.Count > 1 ? "项目登记不唯一" : "项目未登记");
                }
            }
            catch (Exception Error) when (Error is IOException or InvalidOperationException or UnauthorizedAccessException or
                ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                string name = string.IsNullOrWhiteSpace(Member.DisplayName) ? FormationStore.RoleName(Member.Role) : Member.DisplayName;
                throw new InvalidOperationException($"编队席位 {name}（实例 {Member.InstanceId}）无法使用目录 {Member.Project}。请先在对应客户端打开或登记该项目目录。{Error.Message}", Error);
            }
        }
    }
}
