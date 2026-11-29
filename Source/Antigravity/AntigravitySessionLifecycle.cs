using System.Text;
using System.Text.RegularExpressions;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

internal static class AntigravitySessionLifecycle
{
    private static readonly Regex AnnotationTokens = new(""" "(?:\\.|[^"\\])*" | [{}<>] | \barchived\s*:\s*(?<flag>true|false)\b """,
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

    internal static async Task ApplyAsync(WorkbenchSeatSession Seat, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        string id = WorkbenchSessionFiles.Id(Seat);
        using var Desktop = AntigravityDesktopClient.TryConnect();
        if (Desktop is null)
        {
            ApplyOffline(AntigravityDesktopClient.HomePath, id, Action, Cancellation);
            return;
        }
        var Snapshot = await Desktop.CallAsync("JetboxSubscribeToSummaries", new { backend = "BACKEND_TYPE_LOCAL" }, Cancellation, Stream: true);
        var Summary = Snapshot.Field("updates").Field(id);
        if (Summary.ValueKind == System.Text.Json.JsonValueKind.Undefined)
        {
            if (Action == eWorkbenchSessionAction.Delete && !File.Exists(DatabasePath(AntigravityDesktopClient.HomePath, id))) return;
            throw new IOException("反重力桌面未找到此会话 " + id);
        }
        if (Summary.Flag("cloud") || Summary.Text("trajectoryType") != "CORTEX_TRAJECTORY_TYPE_CASCADE")
            throw new NotSupportedException("仅支持本地反重力会话");
        if (!AntigravityDesktopClient.IsIdle(Summary)) throw new InvalidOperationException("反重力会话仍在运行");
        if (Action == eWorkbenchSessionAction.Delete)
            await Desktop.CallAsync("DeleteCascadeTrajectory", new { cascadeId = id }, Cancellation);
        else
            await Desktop.CallAsync("UpdateConversationAnnotations", new { cascadeIds = new[] { id },
                annotations = new { archived = Action == eWorkbenchSessionAction.Archive }, mergeAnnotations = true }, Cancellation);
    }

    internal static bool Archived(string Root, string Id)
    {
        if (!Guid.TryParseExact(Id, "D", out _)) throw new InvalidDataException("无效的反重力会话 ID");
        string path = Path.Combine(Root, "annotations", Id + ".pbtxt");
        WorkbenchSessionFiles.CheckPath(path);
        return File.Exists(path) && ArchiveValue(File.ReadAllText(path))?.Value == "true";
    }

    internal static void ApplyOffline(string Root, string Id, eWorkbenchSessionAction Action, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (!Guid.TryParseExact(Id, "D", out _)) throw new InvalidDataException("无效的反重力会话 ID");
        string database = DatabasePath(Root, Id);
        string annotation = Path.Combine(Root, "annotations", Id + ".pbtxt");
        WorkbenchSessionFiles.CheckPath(database);
        WorkbenchSessionFiles.CheckPath(annotation);
        if (File.Exists(database))
        {
            using var Check = File.Open(database, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        if (Action == eWorkbenchSessionAction.Delete)
        {
            WorkbenchSessionFiles.Apply(Root, new[] { Path.Combine("conversations", Id + ".db"), Path.Combine("conversations", Id + ".db-wal"),
                Path.Combine("conversations", Id + ".db-shm"), Path.Combine("conversations", Id + ".db-journal"), Path.Combine("annotations", Id + ".pbtxt"),
                Path.Combine("chapter_titles", Id + ".pb"), Path.Combine("implicit", Id + ".pb"), Path.Combine("brain", Id), Path.Combine("presence", Id + ".lock") }, Action);
            return;
        }
        if (!File.Exists(database)) throw new FileNotFoundException("反重力会话文件不存在", database);
        bool archive = Action == eWorkbenchSessionAction.Archive;
        string content = File.Exists(annotation) ? File.ReadAllText(annotation) : "";
        var Flag = ArchiveValue(content);
        if ((Flag?.Value == "true") == archive) return;
        string value = archive ? "true" : "false";
        string updated = Flag is null ? content + "\narchived: " + value + "\n" :
            content.Remove(Flag.Index, Flag.Length).Insert(Flag.Index, value);
        SettingsStore.AtomicWrite(annotation, Encoding.UTF8.GetBytes(updated));
    }

    private static string DatabasePath(string Root, string Id) => Path.Combine(Root, "conversations", Id + ".db");

    private static Group? ArchiveValue(string Content)
    {
        int depth = 0;
        foreach (Match Token in AnnotationTokens.Matches(Content))
        {
            if (Token.Value is "{" or "<") depth++;
            else if (Token.Value is "}" or ">") depth--;
            else if (depth == 0 && Token.Groups["flag"].Success) return Token.Groups["flag"];
        }
        return null;
    }
}
