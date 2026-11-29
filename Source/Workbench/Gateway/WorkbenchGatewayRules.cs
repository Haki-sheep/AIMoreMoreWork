using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private const int MaxRuleBytes = 1024 * 1024;
    private const int MaxRuleRequestBytes = 6 * MaxRuleBytes + 1024;

    #region Rule inventory

    private static WorkbenchEcosystemRules ReadEcosystemRules(string SourcePath, List<RuleTarget> RuleList, bool MetadataOnly = false)
    {
        string source = SourcePath;
        bool exists = false;
        bool canCompare = false;
        long sizeBytes = 0;
        string content = "";
        bool sourceMatchesMarkdown = false;
        DateTimeOffset? UpdatedAt = null;
        var IssueList = new List<string>();
        try
        {
            source = LocalConfigPath(SourcePath) ?? throw new IOException("全局规则源必须使用本地文件路径");
            EnsureLocalRulePath(source);
            using var Stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            exists = true;
            sizeBytes = Stream.Length;
            UpdatedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(Stream.SafeFileHandle));
            if (sizeBytes > MaxRuleBytes) throw new InvalidDataException("全局规则源超过 1 MiB");
            if (!MetadataOnly)
            {
                using var Reader = new StreamReader(Stream);
                content = Reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(content)) IssueList.Add("全局规则源文件为空");
                else
                {
                    canCompare = true;
                    Stream.Position = 0;
                    sourceMatchesMarkdown = SHA256.HashData(Stream).AsSpan().SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
                }
            }
        }
        catch (Exception Error) when (Error is FileNotFoundException or DirectoryNotFoundException)
        {
            IssueList.Add("全局规则源文件不存在 " + source);
        }
        catch (Exception Error) when (IsRulePathError(Error))
        {
            IssueList.Add("无法读取全局规则源 " + Error.Message);
        }

        var TargetList = new List<WorkbenchEcosystemRuleTarget>();
        foreach (var Target in RuleList)
        {
            bool targetExists = false;
            bool isSource = false;
            bool inSync = false;
            if (Target.Format != "manual")
            {
                try
                {
                    isSource = ManagerPaths.Same(source, Target.PathValue);
                    string targetPath = EnsureLocalRulePath(Target.PathValue);
                    targetExists = File.Exists(targetPath);
                    if (Target.Available && targetExists && canCompare)
                        inSync = isSource ? Target.Format == "md" && sourceMatchesMarkdown
                            : GlobalRules.Preview(source, [Target]).ChangeList.Count == 0;
                }
                catch (Exception Error) when (IsRulePathError(Error))
                {
                    IssueList.Add(Target.Agent + " " + Error.Message);
                }
            }
            TargetList.Add(new(Target.Agent, Target.PathValue, Target.Available, Target.Format, Target.Note,
                targetExists, inSync, isSource));
        }
        return new(source, exists, UpdatedAt, sizeBytes, content, TargetList, IssueList);
    }

    #endregion

    #region Rule actions

    private async Task<WorkbenchEcosystemRules> SaveEcosystemRuleSourceAsync(JsonElement Body, CancellationToken Cancellation)
    {
        var Value = Field(Body, "content");
        if (Value.ValueKind != JsonValueKind.String) throw BadRequest("全局规则正文必须是字符串");
        string content = Value.GetString()!;
        if (string.IsNullOrWhiteSpace(content)) throw BadRequest("全局规则正文不能为空");
        if (Encoding.UTF8.GetByteCount(content) > MaxRuleBytes) throw BadRequest("全局规则正文不能超过 1 MiB");

        await EcosystemSyncGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            var Settings = LoadSettings();
            string source = EnsureLocalRulePath(Settings.Library.RuleSource);
            var RuleList = GlobalRules.Scan(Settings, EcosystemHost?.UserRoot, ResolveEcosystemDshHome(Settings));
            SettingsStore.AtomicWrite(source, Encoding.UTF8.GetBytes(content));
            return ReadEcosystemRules(source, RuleList);
        }
        catch (Exception Error) when (IsRulePathError(Error))
        {
            throw new ApiError(409, "rule_source_write_failed", "无法保存全局规则源 " + Error.Message);
        }
        finally { EcosystemSyncGate.Release(); }
    }

    private async Task<WorkbenchRuleSyncResult> SyncEcosystemRulesAsync(JsonElement Body, CancellationToken Cancellation)
    {
        bool dryRun = Flag(Body, "dryRun", false);
        var Agents = Field(Body, "agents");
        HashSet<string>? AgentHashList = null;
        if (Agents.ValueKind != JsonValueKind.Undefined)
        {
            if (Agents.ValueKind != JsonValueKind.Array || Agents.GetArrayLength() == 0)
                throw BadRequest("agents 必须是非空的规则目标名称列表");
            AgentHashList = new(StringComparer.OrdinalIgnoreCase);
            foreach (var Agent in Agents.EnumerateArray())
            {
                if (Agent.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(Agent.GetString()))
                    throw BadRequest("agents 必须是非空的规则目标名称列表");
                AgentHashList.Add(Agent.GetString()!);
            }
        }

        await EcosystemSyncGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            var Settings = LoadSettings();
            var RuleList = GlobalRules.Scan(Settings, EcosystemHost?.UserRoot, ResolveEcosystemDshHome(Settings));
            if (AgentHashList is not null)
                foreach (string Agent in AgentHashList)
                    if (!RuleList.Any(Target => AgentHashList.Comparer.Equals(Target.Agent, Agent)))
                        throw BadRequest("未知规则同步目标 " + Agent);

            string source = EnsureLocalRulePath(Settings.Library.RuleSource);
            if (new FileInfo(source).Length > MaxRuleBytes) throw new InvalidDataException("全局规则源超过 1 MiB");
            var ResultList = new List<WorkbenchRuleSyncTargetResult>();
            var TargetList = new List<RuleTarget>();
            foreach (var Target in RuleList)
            {
                if (AgentHashList is not null && !AgentHashList.Contains(Target.Agent)) continue;
                if (Target.Format != "manual" && ManagerPaths.Same(source, Target.PathValue))
                {
                    if (AgentHashList is not null) ResultList.Add(new(Target.Agent, Target.PathValue, "source", "此文件是全局规则源"));
                }
                else if (!Target.Available || Target.Format == "manual")
                {
                    if (AgentHashList is not null) ResultList.Add(new(Target.Agent, Target.PathValue, "skipped", Target.Note));
                }
                else
                {
                    EnsureLocalRulePath(Target.PathValue);
                    TargetList.Add(Target);
                }
            }

            var Plan = GlobalRules.Preview(source, TargetList);
            var ChangeDict = Plan.ChangeList.ToDictionary(Change => Change.Target);
            foreach (var Target in TargetList)
            {
                string status = ChangeDict.TryGetValue(Target, out var Change) ? Change.OriginalHash is null ? "created" : "updated" : "unchanged";
                ResultList.Add(new(Target.Agent, Target.PathValue, status));
            }
            string? backupPath = null;
            if (!dryRun && Plan.ChangeList.Count > 0)
                backupPath = GlobalRules.Apply(Plan, EnsureLocalRulePath(EcosystemHost?.BackupRoot ?? ManagerPaths.BackupRoot));
            return new(source, dryRun, true, backupPath, ResultList);
        }
        catch (Exception Error) when (IsRulePathError(Error) || Error is InvalidOperationException or AggregateException)
        {
            throw new ApiError(409, "rule_sync_preflight_failed", "全局规则同步失败 " + Error.Message);
        }
        finally { EcosystemSyncGate.Release(); }
    }

    private WorkbenchRuleOpenResult OpenEcosystemRule(JsonElement Body)
    {
        string kind = RequiredText(Body, "kind");
        if (kind is not ("file" or "folder")) throw BadRequest("kind 必须为 file 或 folder");
        try
        {
            string source = EnsureLocalRulePath(LoadSettings().Library.RuleSource);
            string path = kind == "file" ? source : Path.GetDirectoryName(source) ?? throw new IOException("全局规则源没有上级目录");
            if (kind == "file" ? !File.Exists(path) : !Directory.Exists(path))
                throw NotFound(kind == "file" ? "全局规则源文件不存在" : "全局规则源目录不存在");
            if (EcosystemHost?.OpenRulePath is { } OpenRulePath) OpenRulePath(path);
            else
            {
                using var Opened = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
            }
            return new(kind, path);
        }
        catch (Exception Error) when (IsRulePathError(Error) || Error is Win32Exception)
        {
            throw new ApiError(409, "rule_open_failed", "无法打开全局规则 " + Error.Message);
        }
    }

    #endregion

    private static string EnsureLocalRulePath(string PathValue)
    {
        string path = LocalConfigPath(PathValue) ?? throw new IOException("规则路径必须位于本机 " + PathValue);
        var PathList = new Stack<string>();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            PathList.Push(current);
        foreach (string Current in PathList)
        {
            try
            {
                if ((File.GetAttributes(Current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("规则路径经过链接 请先明确实际文件 " + Current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        GlobalRules.EnsureWritablePath(path);
        return path;
    }

    private static bool IsRulePathError(Exception Error) =>
        Error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException;
}
