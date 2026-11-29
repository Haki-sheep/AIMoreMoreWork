namespace CodexInstanceManager.Workbench;

public sealed record WorkbenchEcosystemResponse(
    List<WorkbenchEcosystemAgent> Agents,
    WorkbenchEcosystemSkills Skills,
    List<WorkbenchEcosystemMcpServer> Mcp,
    WorkbenchEcosystemRules Rules);

public sealed record WorkbenchEcosystemAgent(
    string Id, string Name, eWorkbenchProviderKind Provider, string? AvatarUrl,
    eWorkbenchAvailability Availability, string? HomePath, string DefaultModel,
    WorkbenchTargetQuota? Quota, string StatusDetail, bool CanOpenDataDirectory,
    string ConfigStatus, List<WorkbenchEcosystemConfigFile> ConfigFiles);

public sealed record WorkbenchEcosystemConfigFile(string Path, string Status);

public sealed record WorkbenchEcosystemSkills(
    string SkillSource, string RuleSource, string? PrimarySkillSource,
    List<WorkbenchEcosystemSkill> Items, List<WorkbenchEcosystemSkill> PrimaryItems,
    List<WorkbenchEcosystemSyncTarget> Targets, List<string> Issues);

public sealed record WorkbenchEcosystemSkill(string Name, string Description, string Path, bool Excluded);

public sealed record WorkbenchEcosystemSyncTarget(string Target, string Kind, string Path, bool Available);

public sealed record WorkbenchEcosystemMcpServer(
    string Agent, string Name, string? Command, string? Url, bool Enabled, string ArgsSummary,
    Dictionary<string, string>? Env);

public sealed record WorkbenchSkillSyncRequest(string? Source = null, string? Scope = null, bool IncludeRules = false);

public sealed record WorkbenchSkillSyncResult(
    string SkillSource, string RuleSource, string Scope, bool Succeeded, bool IncludedRules, List<WorkbenchSkillSyncTargetResult> Targets);

public sealed record WorkbenchSkillSyncTargetResult(
    string Target, string Kind, string Path, string Status, string? BackupPath, string? Detail);

public sealed record WorkbenchEcosystemOpenDataResult(string Id, string Path);

public sealed record WorkbenchEcosystemRules(string RuleSource, bool Exists, DateTimeOffset? UpdatedAt, long SizeBytes,
    string Content, List<WorkbenchEcosystemRuleTarget> Targets, List<string> Issues);

public sealed record WorkbenchEcosystemRuleTarget(string Agent, string Path, bool Available, string Format, string Note,
    bool Exists, bool InSync, bool IsSource);

public sealed record WorkbenchRuleSourceUpdateRequest(string Content);

public sealed record WorkbenchRuleSyncRequest(List<string>? Agents = null, bool DryRun = false);

public sealed record WorkbenchRuleSyncTargetResult(string Agent, string Path, string Status, string? Detail = null);

public sealed record WorkbenchRuleSyncResult(string SourcePath, bool DryRun, bool Succeeded, string? BackupPath,
    List<WorkbenchRuleSyncTargetResult> Targets);

public sealed record WorkbenchRuleOpenRequest(string Kind);

public sealed record WorkbenchRuleOpenResult(string Kind, string Path);
