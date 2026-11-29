namespace CodexInstanceManager.Workbench;

internal static class WorkbenchSessionFiles
{
    private const string ArchiveDirectory = ".miedeck-archive";

    internal static (string Root, List<string> Paths) CliEntries(string InstanceId, string Id)
    {
        if (!Guid.TryParseExact(Id, "D", out _)) throw new InvalidDataException("无效的 CLI 会话 ID");
        if (InstanceId == ClaudeRelayRunner.InstanceId)
            return (ClaudeCodeCli.Home, ProjectEntries(ClaudeCodeCli.Home, "projects", Id, ".jsonl", ""));
        if (InstanceId != CursorRelayRunner.InstanceId) throw new InvalidDataException("未知 CLI 实例 " + InstanceId);
        string root = CursorWorkbenchNativePermissions.ConfigRoot();
        var EntryList = ProjectEntries(root, "chats", Id, "");
        EntryList.Add(Path.Combine("acp-sessions", Id));
        return (root, EntryList);
    }

    internal static (bool Exists, bool Archived) CliState(string InstanceId, string Id)
    {
        var (root, EntryList) = CliEntries(InstanceId, Id);
        bool live = EntryList.Any(Entry => Path.Exists(Path.Combine(root, Entry)));
        bool archived = EntryList.Any(Entry => Path.Exists(Path.Combine(root, ArchiveDirectory, Entry)));
        return (live || archived, archived && !live);
    }

    internal static void ApplyCli(string InstanceId, string Id, eWorkbenchSessionAction Action)
    {
        var (root, EntryList) = CliEntries(InstanceId, Id);
        if (InstanceId == ClaudeRelayRunner.InstanceId) RequireClaudeClosed(root, Id);
        Apply(root, EntryList, Action);
        new RelayCliSessionStore(Path.Combine(RelayLimits.Root, InstanceId, "sessions")).ApplyLifecycle(Id, Action);
    }

    private static void RequireClaudeClosed(string Root, string Id)
    {
        string registry = Path.Combine(Root, "sessions");
        if (!Directory.Exists(registry)) return;
        foreach (string entry in Directory.EnumerateFiles(registry, "*.json"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(entry), out int pid)) continue;
            try
            {
                using var Process = System.Diagnostics.Process.GetProcessById(pid);
                if (Process.HasExited) continue;
                using var Info = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(entry));
                if (Info.RootElement.Text("sessionId") == Id)
                    throw new InvalidOperationException("请先退出正在使用此会话的 Claude Code 进程后重试");
            }
            catch (ArgumentException) { }
            catch (FileNotFoundException) { }
        }
    }

    internal static string Id(WorkbenchSeatSession Seat) => Guid.TryParseExact(Seat.ExternalSessionId, "D", out var Parsed)
        ? Parsed.ToString("D") : throw new InvalidDataException("无效的原生会话 ID");

    internal static List<string> ProjectEntries(string Root, string Collection, string Id, params string[] SuffixList)
    {
        var NameHashList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string parent in new[] { Path.Combine(Root, Collection), Path.Combine(Root, ArchiveDirectory, Collection) })
        {
            CheckPath(parent);
            if (!Directory.Exists(parent)) continue;
            foreach (string folder in Directory.EnumerateDirectories(parent))
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (string suffix in SuffixList)
                    if (Path.Exists(Path.Combine(folder, Id + suffix))) NameHashList.Add(Path.GetFileName(folder));
            }
        }
        if (NameHashList.Count > 1) throw new IOException("多个原生项目包含相同会话 ID " + Id);
        return NameHashList.SelectMany(Name => SuffixList.Select(Suffix => Path.Combine(Collection, Name, Id + Suffix))).ToList();
    }

    internal static void Apply(string Root, IEnumerable<string> RelativePathList, eWorkbenchSessionAction Action)
    {
        string root = Path.GetFullPath(Root);
        var PairList = new List<(string Native, string Archived)>();
        foreach (string relative in RelativePathList)
        {
            string native = Path.GetFullPath(Path.Combine(root, relative));
            string archived = Path.GetFullPath(Path.Combine(root, ArchiveDirectory, relative));
            if (!native.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                Path.GetRelativePath(root, native) != relative) throw new InvalidDataException("会话路径超出了原生目录");
            CheckPath(native);
            CheckPath(archived);
            if (Path.Exists(native) && Path.Exists(archived)) throw new IOException("归档和原生目录同时包含同一会话 " + relative);
            string existing = Path.Exists(native) ? native : archived;
            if (!Path.Exists(existing)) continue;
            if (Directory.Exists(existing)) CheckTree(existing);
            else CheckFile(existing);
            PairList.Add((native, archived));
        }
        foreach (var Pair in PairList)
        {
            string from = Action == eWorkbenchSessionAction.Restore ? Pair.Archived : Pair.Native;
            string to = Action == eWorkbenchSessionAction.Restore ? Pair.Native : Pair.Archived;
            if (!Path.Exists(from)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        }
        if (Action != eWorkbenchSessionAction.Delete) return;
        foreach (var Pair in PairList)
        {
            if (Directory.Exists(Pair.Archived))
            {
                Directory.Delete(Pair.Archived, true);
            }
            else File.Delete(Pair.Archived);
        }
    }

    internal static void CheckPath(string PathValue)
    {
        for (string? path = Path.GetFullPath(PathValue); path is not null; path = Path.GetDirectoryName(path))
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("会话文件路径包含重解析点 " + path);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void CheckTree(string DirectoryPath)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(DirectoryPath))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("会话资料包含重解析点 " + entry);
            if ((attributes & FileAttributes.Directory) != 0) CheckTree(entry);
            else CheckFile(entry);
        }
    }

    private static void CheckFile(string PathValue)
    {
        using var Stream = File.Open(PathValue, FileMode.Open, FileAccess.Read, FileShare.None);
    }
}
