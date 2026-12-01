using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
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
