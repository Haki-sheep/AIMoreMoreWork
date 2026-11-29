using System.Reflection;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestSessionLifecycleAsync(string Root, Action<bool, string> Check)
    {
        string id = Guid.NewGuid().ToString();
        string other = Guid.NewGuid().ToString();
        var Seat = new WorkbenchSeatSession("local", "group", "workspace", eWorkbenchProviderKind.Claude, "claude", id, "same title", "", "",
            eWorkbenchSeatOwner.Workbench, null, false, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        using var Claude = new ClaudeWorkbenchProvider();
        using var Cursor = new CursorWorkbenchProvider();
        foreach (var Provider in new IWorkbenchProvider[] { Claude, Cursor })
        {
            bool claude = Provider.Kind == eWorkbenchProviderKind.Claude;
            string variable = claude ? "CLAUDE_CONFIG_DIR" : "CURSOR_CONFIG_DIR";
            string? previous = Environment.GetEnvironmentVariable(variable);
            string root = Path.Combine(Root, variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, root);
                string payload = claude ? Path.Combine("projects", "workspace", id + ".jsonl") : Path.Combine("acp-sessions", id, "store.db");
                string companion = claude ? Path.Combine("projects", "workspace", id, "subagents", "log.jsonl") : Path.Combine("chats", "workspace", id, "store.db");
                string sibling = payload.Replace(id, other);
                foreach (string relative in new[] { payload, companion, sibling })
                {
                    string file = Path.Combine(root, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, "identical title");
                }
                string live = Path.Combine(root, payload);
                string side = Path.Combine(root, companion);
                Task Apply(eWorkbenchSessionAction Action) => Provider.ApplySessionLifecycleAsync(new(), Seat with
                    { InstanceId = claude ? "claude" : "cursor", Provider = Provider.Kind }, Action, CancellationToken.None);
                await Apply(eWorkbenchSessionAction.Archive);
                await Apply(eWorkbenchSessionAction.Archive);
                Check(!File.Exists(live) && !File.Exists(side) && File.Exists(Path.Combine(root, sibling)), Provider.Kind + " archives exact native ID and side data");
                await Apply(eWorkbenchSessionAction.Restore);
                Check(File.ReadAllText(live) == "identical title" && File.Exists(side), Provider.Kind + " restores original native paths and bytes");
                using (var Locked = File.Open(side, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { await Apply(eWorkbenchSessionAction.Delete); throw new Exception("locked native session accepted deletion"); }
                    catch (IOException) { Check(File.Exists(live) && File.Exists(side), "locked native data remains in place"); }
                }
                await Apply(eWorkbenchSessionAction.Archive);
                await Apply(eWorkbenchSessionAction.Delete);
                await Apply(eWorkbenchSessionAction.Delete);
                Check(!Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(PathValue => PathValue.Contains(id)) &&
                    File.Exists(Path.Combine(root, sibling)), Provider.Kind + " archived delete is scoped and retryable");
            }
            finally { Environment.SetEnvironmentVariable(variable, previous); }
        }
        string agRoot = Path.Combine(Root, "antigravity-lifecycle");
        Directory.CreateDirectory(Path.Combine(agRoot, "conversations"));
        Directory.CreateDirectory(Path.Combine(agRoot, "annotations"));
        string db = Path.Combine(agRoot, "conversations", id + ".db");
        string note = Path.Combine(agRoot, "annotations", id + ".pbtxt");
        File.WriteAllText(db, "test trajectory");
        File.WriteAllText(note, "title: \"archived:true\" archival_status_timestamp:{seconds:12} archived:false");
        var ApplyOffline = typeof(AntigravityWorkbenchProvider).Assembly.GetType("CodexInstanceManager.AntigravitySessionLifecycle", true)!
            .GetMethod("ApplyOffline", BindingFlags.NonPublic | BindingFlags.Static)!;
        void Act(eWorkbenchSessionAction Action) => ApplyOffline.Invoke(null, [agRoot, id, Action, CancellationToken.None]);
        Act(eWorkbenchSessionAction.Archive);
        Check(File.ReadAllText(note).EndsWith("archived:true") && File.Exists(db), "offline Antigravity archives through its native annotation");
        Act(eWorkbenchSessionAction.Restore);
        Check(File.ReadAllText(note) == "title: \"archived:true\" archival_status_timestamp:{seconds:12} archived:false", "Antigravity preserves unrelated annotations");
        Act(eWorkbenchSessionAction.Delete);
        Check(!File.Exists(db) && !File.Exists(note), "Antigravity removes only the selected trajectory and metadata");
        using var Dsh = new DshWorkbenchProvider();
        try { await Dsh.ApplySessionLifecycleAsync(new(), Seat with { InstanceId = "dsh" }, eWorkbenchSessionAction.Delete, CancellationToken.None); }
        catch (NotSupportedException Error) when (Error.Message.Contains("仅支持归档和恢复")) { Check(true, "DSH reports unsupported native deletion"); return; }
        throw new Exception("DSH accepted unsupported permanent deletion");
    }
}
