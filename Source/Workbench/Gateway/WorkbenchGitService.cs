using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CodexInstanceManager.Workbench;

public sealed class WorkbenchGitService : IWorkbenchGitService
{
    private const int PreviewBytes = 32 * 1024;
    private const int PreviewLines = 300;
    private const int DiffCharacters = 256 * 1024;
    private readonly Lazy<string?> GitPath = new(ResolveGit);

    #region Git queries

    public async Task<(bool IsGitRepository, string? DefaultBranch)> ProbeRepositoryAsync(string RootPath, CancellationToken Cancellation)
    {
        string? Root = await FindRootAsync(RootPath, Cancellation).ConfigureAwait(false);
        if (Root is null) return (false, null);

        var Head = await RunAsync(Root, Cancellation, [], "symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false);
        return (true, Head.ExitCode == 1 ? "HEAD" : RequireSuccess(Head).TrimEnd('\r', '\n'));
    }

    public async Task<WorkbenchGitSnapshot> GetStatusAsync(WorkbenchWorkspace Workspace, CancellationToken Cancellation)
    {
        string? Root = await FindRootAsync(Workspace.RootPath, Cancellation).ConfigureAwait(false);
        if (Root is null) return new(Workspace.Id, Workspace.RootPath, false, "", "", false, []);

        string[] OverrideList = await ReadFilterOverridesAsync(Root, Cancellation).ConfigureAwait(false);
        var StatusTask = RunAsync(Root, Cancellation, OverrideList, "status", "--porcelain=v1", "-z", "-b", "--untracked-files=normal", "--find-renames", "--ignore-submodules=dirty");
        var HeadTask = RunAsync(Root, Cancellation, [], "rev-parse", "--verify", "-q", "HEAD");
        var IndexTask = ReadStatsAsync(Root, true, Cancellation, OverrideList);
        var WorktreeTask = ReadStatsAsync(Root, false, Cancellation, OverrideList);
        await Task.WhenAll(StatusTask, HeadTask, IndexTask, WorktreeTask).ConfigureAwait(false);

        var Head = await HeadTask.ConfigureAwait(false);
        if (Head.ExitCode is not (0 or 1)) RequireSuccess(Head);
        string headSha = Head.ExitCode == 0 ? Head.Output.TrimEnd() : "";
        var Status = RequireSuccess(await StatusTask.ConfigureAwait(false));
        string[] RecordList = Status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (RecordList.Length == 0 || !RecordList[0].StartsWith("## ", StringComparison.Ordinal))
            throw new InvalidDataException("Git status 缺少分支记录");
        string branch = ReadBranch(RecordList[0][3..]);
        var IndexDict = await IndexTask.ConfigureAwait(false);
        var WorktreeDict = await WorktreeTask.ConfigureAwait(false);
        var FileList = new List<WorkbenchGitFileStatus>();
        for (int i = 1; i < RecordList.Length; i++)
        {
            string record = RecordList[i];
            if (record.Length < 4 || record[2] != ' ') throw new InvalidDataException("Git status 文件记录无效");
            string path = record[3..];
            bool untracked = record.StartsWith("??", StringComparison.Ordinal);
            var Index = IndexDict.GetValueOrDefault(path);
            var Worktree = WorktreeDict.GetValueOrDefault(path);
            bool binary = Index.Binary || Worktree.Binary;
            if (untracked && !path.EndsWith('/') && SafeUntrackedPath(Root, path) is { } FullPath)
                binary = (await ReadPreviewAsync(FullPath, Cancellation).ConfigureAwait(false)).Binary;

            FileList.Add(new(path, record[..1], record.Substring(1, 1), untracked, binary,
                Index.Additions + Worktree.Additions, Index.Deletions + Worktree.Deletions));
            if (record[0] is 'R' or 'C' || record[1] is 'R' or 'C') i++;
        }
        return new(Workspace.Id, Root, true, branch, headSha, headSha.Length == 0, FileList);
    }

    public async Task<WorkbenchGitDiffResult> GetDiffAsync(WorkbenchWorkspace Workspace, string RelativePath, bool Staged, CancellationToken Cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(RelativePath);
        bool directory = RelativePath.EndsWith('/') || RelativePath.EndsWith('\\');
        string path = NormalizeRelativePath(directory ? RelativePath[..^1] : RelativePath);
        string Root = await FindRootAsync(Workspace.RootPath, Cancellation).ConfigureAwait(false)
            ?? throw new InvalidOperationException("工作目录不在 Git 工作树中");
        if (!Staged)
        {
            string RelativeEntry = directory ? path + "/" : path;
            var Untracked = directory
                ? await RunAsync(Root, Cancellation, [], "ls-files", "--others", "--directory", "--exclude-standard", "-z", "--", RelativeEntry).ConfigureAwait(false)
                : await RunAsync(Root, Cancellation, [], "ls-files", "--others", "--exclude-standard", "-z", "--", RelativeEntry).ConfigureAwait(false);
            if (RequireSuccess(Untracked).Split('\0').Contains(RelativeEntry, StringComparer.Ordinal))
            {
                if (directory)
                    return new(RelativeEntry, false, false, true, SafeUntrackedPath(Root, path, DirectoryEntry: true) is null ? "" : "未跟踪目录 " + RelativeEntry);
                if (SafeUntrackedPath(Root, path) is not { } FullPath) return new(path, false, true, true, "");
                var Preview = await ReadPreviewAsync(FullPath, Cancellation).ConfigureAwait(false);
                return new(path, false, Preview.Binary, true, Preview.Binary ? "" : FormatPreview(path, Preview));
            }
        }

        string[] OverrideList = await ReadFilterOverridesAsync(Root, Cancellation).ConfigureAwait(false);
        var StatsTask = ReadStatsAsync(Root, Staged, Cancellation, OverrideList, path);
        var DiffTask = RunAsync(Root, Cancellation, OverrideList, DiffArgumentList(Staged, ["--patch", "--find-renames"], path));
        await Task.WhenAll(StatsTask, DiffTask).ConfigureAwait(false);
        string diff = RequireSuccess(await DiffTask.ConfigureAwait(false));
        bool binary = (await StatsTask.ConfigureAwait(false)).Values.Any(Stat => Stat.Binary);
        if (diff.Length > DiffCharacters) diff = diff[..DiffCharacters] + "\n[diff truncated]\n";
        return new(path, Staged, binary, false, diff);
    }

    private async Task<string?> FindRootAsync(string Cwd, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (GitPath.Value is null || !Directory.Exists(Cwd)) return null;
        GitResult Result;
        try { Result = await RunAsync(Cwd, Cancellation, [], "rev-parse", "--show-toplevel").ConfigureAwait(false); }
        catch (System.ComponentModel.Win32Exception Error) when (Error.NativeErrorCode is 2 or 3 ||
            Error.NativeErrorCode == 267 && !Directory.Exists(Cwd))
        {
            return null;
        }
        if (Result.ExitCode != 0 && (Result.Error.Contains("not a git repository", StringComparison.Ordinal) ||
            Result.Error.Contains("must be run in a work tree", StringComparison.Ordinal))) return null;
        string root = RequireSuccess(Result).TrimEnd('\r', '\n');
        if (ManagerPaths.Same(root, Cwd)) return root;

        // 避免非项目目录被上层仓库误识别
        var Tracked = await RunAsync(Cwd, Cancellation, [], "ls-files", "--cached", "--error-unmatch", "--", ".").ConfigureAwait(false);
        if (Tracked.ExitCode == 1 && Tracked.Output.Length == 0) return null;
        return RequireSuccess(Tracked).Length == 0 ? null : root;
    }

    private async Task<Dictionary<string, FileStat>> ReadStatsAsync(string Root, bool Staged, CancellationToken Cancellation,
        string[] OverrideList, string? RelativePath = null)
    {
        var Result = await RunAsync(Root, Cancellation, OverrideList, DiffArgumentList(Staged, ["--numstat", "-z", "--find-renames"], RelativePath)).ConfigureAwait(false);
        string[] RecordList = RequireSuccess(Result).Split('\0');
        var StatDict = new Dictionary<string, FileStat>(StringComparer.Ordinal);
        for (int i = 0; i < RecordList.Length && RecordList[i].Length != 0; i++)
        {
            string[] PartList = RecordList[i].Split('\t', 3);
            if (PartList.Length != 3) throw new InvalidDataException("Git numstat 文件记录无效");
            bool binary = PartList[0] == "-" && PartList[1] == "-";
            string path = PartList[2];
            if (path.Length == 0)
            {
                if (i + 2 >= RecordList.Length) throw new InvalidDataException("Git numstat 重命名记录无效");
                path = RecordList[i + 2];
                i += 2;
            }
            StatDict[path] = binary ? new(0, 0, true) : new(int.Parse(PartList[0], CultureInfo.InvariantCulture), int.Parse(PartList[1], CultureInfo.InvariantCulture), false);
        }
        return StatDict;
    }

    private static string[] DiffArgumentList(bool Staged, string[] FormatList, string? RelativePath)
    {
        var ArgumentList = new List<string> { "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty" };
        if (Staged) ArgumentList.Add("--cached");
        ArgumentList.AddRange(FormatList);
        ArgumentList.Add("--");
        if (RelativePath is not null) ArgumentList.Add(RelativePath);
        return ArgumentList.ToArray();
    }

    private static string ReadBranch(string Header)
    {
        const string Initial = "No commits yet on ";
        const string LegacyInitial = "Initial commit on ";
        if (Header.StartsWith(Initial, StringComparison.Ordinal)) return Header[Initial.Length..];
        if (Header.StartsWith(LegacyInitial, StringComparison.Ordinal)) return Header[LegacyInitial.Length..];
        if (Header == "HEAD (no branch)") return "HEAD";
        int upstream = Header.IndexOf("...", StringComparison.Ordinal);
        return upstream < 0 ? Header : Header[..upstream];
    }

    #endregion

    #region Untracked file preview

    private static string NormalizeRelativePath(string RelativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(RelativePath);
        if (Path.IsPathRooted(RelativePath) || RelativePath.Contains(':') || RelativePath.Contains('\0'))
            throw new ArgumentException("Git 路径必须相对仓库根目录", nameof(RelativePath));
        string Normalized = RelativePath.Replace('\\', '/');
        if (Normalized.Split('/').Any(Part => Part.TrimEnd(' ', '.').Length == 0 || Part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && (Part.EndsWith(' ') || Part.EndsWith('.')))))
            throw new ArgumentException("Git 路径包含无效目录", nameof(RelativePath));
        return Normalized;
    }

    private static string? SafeUntrackedPath(string Root, string RelativePath, bool DirectoryEntry = false)
    {
        string Current = Root;
        foreach (string Part in NormalizeRelativePath(RelativePath).Split('/'))
        {
            Current = Path.Combine(Current, Part);
            try
            {
                if ((File.GetAttributes(Current) & FileAttributes.ReparsePoint) != 0) return null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        return (DirectoryEntry ? Directory.Exists(Current) : File.Exists(Current)) ? Current : null;
    }

    private static async Task<FilePreview> ReadPreviewAsync(string FullPath, CancellationToken Cancellation)
    {
        try
        {
            using var Input = new FileStream(FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            byte[] BufferList = new byte[PreviewBytes + 1];
            int length = await Input.ReadAtLeastAsync(BufferList, BufferList.Length, throwOnEndOfStream: false, Cancellation).ConfigureAwait(false);
            int count = Math.Min(length, PreviewBytes);
            if (Array.IndexOf(BufferList, (byte)0, 0, count) >= 0) return new("", true, false);
            var Decoder = new UTF8Encoding(false, true).GetDecoder();
            char[] CharacterList = new char[count];
            int characters = Decoder.GetChars(BufferList, 0, count, CharacterList, 0, length <= PreviewBytes);
            return new(new string(CharacterList, 0, characters), false, length > PreviewBytes);
        }
        catch (DecoderFallbackException) { return new("", true, false); }
        catch (FileNotFoundException) { return new("", false, false); }
        catch (DirectoryNotFoundException) { return new("", false, false); }
    }

    private static string FormatPreview(string PathValue, FilePreview Preview)
    {
        string HeaderPath = PathValue.Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);
        var LineList = Preview.Content.Split('\n').ToList();
        if (LineList[^1].Length == 0) LineList.RemoveAt(LineList.Count - 1);
        int count = Math.Min(LineList.Count, PreviewLines);
        var Output = new StringBuilder().Append("--- /dev/null\n+++ b/").Append(HeaderPath).Append('\n');
        if (count > 0) Output.Append("@@ -0,0 +1,").Append(count).Append(" @@\n");
        for (int i = 0; i < count; i++) Output.Append('+').Append(LineList[i].TrimEnd('\r')).Append('\n');
        if (Preview.Truncated || LineList.Count > count) Output.Append("[preview truncated]\n");
        else if (count > 0 && !Preview.Content.EndsWith('\n')) Output.Append("\\ No newline at end of file\n");
        return Output.ToString();
    }

    #endregion

    #region Git process

    private async Task<string[]> ReadFilterOverridesAsync(string Cwd, CancellationToken Cancellation)
    {
        var Result = await RunAsync(Cwd, Cancellation, [], "config", "--includes", "--null", "--name-only", "--get-regexp", @"^filter\..*\.(clean|smudge|process|required)$").ConfigureAwait(false);
        if (Result.ExitCode == 1 && Result.Error.Length == 0) return [];
        return RequireSuccess(Result).Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)
            .Select(Key => Key + (Key.EndsWith(".required", StringComparison.Ordinal) ? "=false" : "=")).ToArray();
    }

    private async Task<GitResult> RunAsync(string Cwd, CancellationToken Cancellation, string[] OverrideList, params string[] ArgumentList)
    {
        var Start = new ProcessStartInfo(GitPath.Value ?? throw new InvalidOperationException("找不到 Git 可执行文件"))
        {
            WorkingDirectory = Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string Key in Start.Environment.Keys.Where(Key => Key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            Start.Environment.Remove(Key);
        Start.Environment["LC_ALL"] = "C";
        Start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        Start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        Start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        Start.Environment["GIT_ALLOW_PROTOCOL"] = "";
        foreach (string Argument in new[] { "--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "submodule.recurse=false" })
            Start.ArgumentList.Add(Argument);
        foreach (string Override in OverrideList)
        {
            Start.ArgumentList.Add("-c");
            Start.ArgumentList.Add(Override);
        }
        foreach (string Argument in ArgumentList) Start.ArgumentList.Add(Argument);

        Cancellation.ThrowIfCancellationRequested();
        using var Child = Process.Start(Start) ?? throw new InvalidOperationException("无法启动 Git");
        var OutputTask = ArgumentList.Contains("--patch", StringComparer.Ordinal)
            ? ReadDiffOutputAsync(Child.StandardOutput) : Child.StandardOutput.ReadToEndAsync();
        var ErrorTask = Child.StandardError.ReadToEndAsync();
        try { await Child.WaitForExitAsync(Cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!Child.HasExited) Child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (Child.HasExited) { }
            throw;
        }
        return new(Child.ExitCode, await OutputTask.ConfigureAwait(false), await ErrorTask.ConfigureAwait(false));
    }

    private static async Task<string> ReadDiffOutputAsync(StreamReader Reader)
    {
        var Output = new StringBuilder();
        char[] BufferList = new char[4096];
        int count;
        while ((count = await Reader.ReadAsync(BufferList.AsMemory()).ConfigureAwait(false)) > 0)
            Output.Append(BufferList, 0, Math.Min(count, DiffCharacters + 1 - Output.Length));
        return Output.ToString();
    }

    private static string RequireSuccess(GitResult Result) => Result.ExitCode == 0 ? Result.Output
        : throw new InvalidOperationException($"Git 返回 {Result.ExitCode}：{Result.Error.TrimEnd()}");

    private static string? ResolveGit()
    {
        string Name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (string DirectoryPath in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string Candidate = DirectoryPath.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(Candidate)) continue;
            string FullPath = Path.Combine(Candidate, Name);
            if (File.Exists(FullPath)) return FullPath;
        }
        return OperatingSystem.IsWindows() ? FindWindowsGitInstallation() : null;
    }

    internal static string? FindWindowsGitInstallation()
    {
        foreach (var (Folder, Relative) in new[]
        {
            (Environment.SpecialFolder.ProgramFiles, @"Git\cmd\git.exe"),
            (Environment.SpecialFolder.ProgramFilesX86, @"Git\cmd\git.exe"),
            (Environment.SpecialFolder.LocalApplicationData, @"Programs\Git\cmd\git.exe")
        })
        {
            string root = Environment.GetFolderPath(Folder);
            if (!Path.IsPathFullyQualified(root)) continue;
            string candidate = Path.Combine(root, Relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private readonly record struct FileStat(int Additions, int Deletions, bool Binary);
    private sealed record FilePreview(string Content, bool Binary, bool Truncated);
    private sealed record GitResult(int ExitCode, string Output, string Error);

    #endregion
}
