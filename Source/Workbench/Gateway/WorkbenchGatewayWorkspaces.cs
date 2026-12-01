using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private async Task<object> ImportWorkspacePathsAsync(JsonElement Body, CancellationToken Cancellation)
    {
        string InstanceId = RequiredText(Body, "instanceId");
        var Profile = LoadSettings().InstanceList.Find(Item => Item.Id == InstanceId) ?? throw NotFound("Codex 实例不存在");
        var Projects = ConversationSidebar.ReadLocalProjects(Profile);
        var Registered = Store.ListWorkspaces();
        var CandidateList = new List<WorkbenchWorkspace>();
        var ImportedAt = DateTimeOffset.UtcNow;
        int skipped = 0;
        foreach (var Project in Projects)
        {
            Cancellation.ThrowIfCancellationRequested();
            var RootList = Project.RootList.Select(WorkspacePath).DistinctBy(AgentCatalog.NormalizePath, StringComparer.Ordinal).ToList();
            if (RootList.Count == 0 || Registered.Any(Item => MatchesImportedProject(Item, RootList[0], InstanceId, Project.Id)))
            {
                skipped++;
                continue;
            }
            string Name = Required(Project.Name.Trim(), "项目名称");
            var Candidate = new WorkbenchWorkspace(NewId(), Name, RootList[0], false, null, ImportedAt, ImportedAt, RootList,
                ImportedPathsOnly: true, SourceInstanceId: InstanceId, SourceProjectId: Project.Id);
            CandidateList.Add(await ProbeWorkspaceGitAsync(Candidate, Cancellation).ConfigureAwait(false));
            Registered.Add(Candidate);
        }
        var CreatedList = new List<WorkbenchWorkspace>();
        lock (SeatGate)
        {
            Atomic(() =>
            {
                var CurrentList = Store.ListWorkspaces();
                foreach (var Candidate in CandidateList)
                {
                    if (CurrentList.Any(Item => MatchesImportedProject(Item, Candidate.RootPath, InstanceId, Candidate.SourceProjectId!)))
                    {
                        skipped++;
                        continue;
                    }
                    CreatedList.Add(Store.SaveWorkspace(Candidate));
                    CurrentList.Add(Candidate);
                }
                return true;
            });
        }
        return new { workspaces = CreatedList, skipped };
    }

    private static bool MatchesImportedProject(WorkbenchWorkspace Workspace, string Primary, string InstanceId, string ProjectId) =>
        SameWorkspacePath(Workspace.RootPath, Primary) || Workspace.SourceInstanceId == InstanceId && Workspace.SourceProjectId == ProjectId;

    private async Task<WorkbenchWorkspace> UpdateWorkspaceAsync(string WorkspaceId, JsonElement Body, CancellationToken Cancellation)
    {
        var Previous = RequireWorkspace(WorkspaceId);
        string Name = Required(OptionalText(Body, "name")?.Trim() ?? Previous.Name, "name");
        bool pinned = Flag(Body, "pinned", Previous.Pinned);
        var Paths = Field(Body, "rootPaths");
        var RootList = Previous.RootPaths;
        string Root = Previous.RootPath;
        if (Paths.ValueKind != JsonValueKind.Undefined)
        {
            if (Paths.ValueKind != JsonValueKind.Array) throw BadRequest("rootPaths 必须是路径列表");
            RootList = Paths.EnumerateArray()
                .Select(Item => WorkspacePath(Item.ValueKind == JsonValueKind.String ? Item.GetString()! : ""))
                .DistinctBy(AgentCatalog.NormalizePath, StringComparer.Ordinal).ToList();
            if (RootList.Count == 0) throw BadRequest("项目至少需要一个源文件夹");
            if (RootList.Any(Item => !Directory.Exists(Item) && !Previous.Roots.Any(Old => SameWorkspacePath(Old, Item))))
                throw BadRequest("新增的源文件夹必须是现有目录");
            Root = RootList[0];
        }
        bool primaryChanged = !SameWorkspacePath(Root, Previous.RootPath);
        var Updated = Previous with { Name = Name, RootPath = Root, RootPaths = RootList, Pinned = pinned, UpdatedAt = DateTimeOffset.UtcNow };
        if (primaryChanged) Updated = await ProbeWorkspaceGitAsync(Updated, Cancellation).ConfigureAwait(false);
        lock (SeatGate)
        {
            return Atomic(() =>
            {
                if (RequireWorkspace(WorkspaceId).UpdatedAt != Previous.UpdatedAt)
                    throw Conflict("项目已更新，请刷新后重新编辑");
                if (primaryChanged)
                {
                    foreach (var Seat in Store.ListSeats().Where(Item => Item.WorkspaceId == WorkspaceId && Item.WorkingDirectory is null))
                        Store.SaveSeat(Seat with { WorkingDirectory = Previous.RootPath });
                }
                return Store.SaveWorkspace(Updated);
            });
        }
    }

    private async Task<WorkbenchWorkspace> ProbeWorkspaceGitAsync(WorkbenchWorkspace Workspace, CancellationToken Cancellation)
    {
        if (!Directory.Exists(Workspace.RootPath)) return Workspace with { IsGitRepository = false, DefaultBranch = null };
        if (Git is WorkbenchGitService GitService)
        {
            var Repository = await GitService.ProbeRepositoryAsync(Workspace.RootPath, Cancellation).ConfigureAwait(false);
            return Workspace with { IsGitRepository = Repository.IsGitRepository, DefaultBranch = Repository.DefaultBranch };
        }
        var Status = await Git.GetStatusAsync(Workspace, Cancellation).ConfigureAwait(false);
        return Workspace with { IsGitRepository = Status.IsGitRepository, DefaultBranch = Status.IsGitRepository ? Status.Branch : null };
    }

    private string SeatWorkingDirectory(WorkbenchSeatSession Seat) => Seat.WorkingDirectory ?? RequireWorkspace(Seat.WorkspaceId).RootPath;

    private static string WorkspacePath(string PathValue)
    {
        if (!Path.IsPathFullyQualified(PathValue)) throw BadRequest("源文件夹必须是绝对路径");
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(PathValue)); }
        catch (ArgumentException) { throw BadRequest("源文件夹路径无效"); }
    }

    private static bool SameWorkspacePath(string Left, string Right) => AgentCatalog.NormalizePath(Left) == AgentCatalog.NormalizePath(Right);
}
