using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexInstanceManager.Workbench;

public static class WorkbenchProtocol
{
    public const string Version = "1";
    public const string TokenHeader = "X-Workbench-Token";
}

public static class WorkbenchEventTypes
{
    public const string Snapshot = "snapshot";
    public const string TextDelta = "text.delta";
    public const string ReasoningDelta = "reasoning.delta";
    public const string ItemUpsert = "item.upsert";
    public const string ToolUpdate = "tool.update";
    public const string PlanUpdated = "plan.updated";
    public const string ContextUpdated = "context.updated";
    public const string ApprovalRequested = "approval.requested";
    public const string ApprovalResolved = "approval.resolved";
    public const string TurnStarted = "turn.started";
    public const string TurnCompleted = "turn.completed";
    public const string TurnFailed = "turn.failed";
    public const string TurnCancelled = "turn.cancelled";
    public const string SeatUpdated = "seat.updated";
    public const string ReceiptUpdated = "receipt.updated";
    public const string Error = "error";
}

public static class WorkbenchWireJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        Options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return Options;
    }

    public static JsonElement ToElement<T>(T Value) => JsonSerializer.SerializeToElement(Value, Options);
}

public enum eWorkbenchProviderKind
{
    Codex,
    Antigravity,
    Dsh,
    Claude,
    Cursor,
    Opencode,
    Devin
}

public enum eWorkbenchPermissionMode { Ask, Auto, Full }

public enum eWorkbenchSessionAction { Archive, Restore, Delete }

public enum eWorkbenchFollowUpMode { Steer, Queue }

public enum eWorkbenchStreamMode
{
    Delta,
    Snapshot,
    Final
}

public enum eWorkbenchGroupKind
{
    Single,
    Formation
}

public enum eWorkbenchSeatOwner
{
    Workbench,
    External,
    Relay,
    Formation
}

public enum eWorkbenchAvailability
{
    Ready,
    Offline,
    NeedsLogin,
    Unavailable
}

public enum eWorkbenchCommandState
{
    Queued,
    Accepted,
    Active,
    Completed,
    Failed,
    Cancelled,
    DeliveryUnknown
}

public enum eWorkbenchItemKind
{
    UserMessage,
    AssistantMessage,
    Reasoning,
    ToolCall,
    Approval,
    SystemNotice,
    UserInput
}

public enum eWorkbenchItemStatus
{
    Streaming,
    Running,
    Pending,
    Completed,
    Failed,
    Cancelled
}

public enum eWorkbenchApprovalDecision
{
    Approve,
    Reject
}

public enum eWorkbenchActivitySource
{
    Workbench,
    Relay,
    Formation
}

public enum eWorkbenchActivityState
{
    Running,
    Attention,
    Queued
}

public sealed record WorkbenchWorkspace(
    string Id,
    string Name,
    string RootPath,
    bool IsGitRepository,
    string? DefaultBranch,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    List<string>? RootPaths = null,
    bool Pinned = false,
    bool ImportedPathsOnly = false,
    string? SourceInstanceId = null,
    string? SourceProjectId = null)
{
    [JsonIgnore]
    internal IReadOnlyList<string> Roots => RootPaths ?? [RootPath];
}

public sealed record WorkbenchThreadGroup(
    string Id,
    string WorkspaceId,
    eWorkbenchGroupKind Kind,
    string Title,
    string? FormationRunId,
    bool Archived,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchSeatSession(
    string Id,
    string GroupId,
    string WorkspaceId,
    eWorkbenchProviderKind Provider,
    string InstanceId,
    string? ExternalSessionId,
    string Title,
    string Model,
    string Thinking,
    eWorkbenchSeatOwner Owner,
    string? FormationMemberId,
    bool Running,
    long LastSeq,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    eWorkbenchPermissionMode? PermissionMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ActiveTurnId = null,
    string? WorkingDirectory = null)
{
    internal bool? FormationTitleCustomized { get; init; }
}

public sealed record WorkbenchProviderCapabilities(
    eWorkbenchStreamMode StreamMode,
    bool SupportsTools,
    bool SupportsApprovals,
    bool SupportsCancel,
    bool SupportsModelSelection,
    bool SupportsThinking,
    bool SupportsExternalHistory,
    string HistoryScope,
    bool SupportsLaunchDesktop,
    bool SupportsImages = false,
    bool SupportsPermissionMode = false,
    Dictionary<eWorkbenchPermissionMode, string>? PermissionModeDescriptions = null, bool SupportsSteer = false);

public sealed record WorkbenchModelSelection(string Model, string Thinking);

public sealed record WorkbenchQuotaWindow(string Label, string? Group, int RemainingPercent, DateTimeOffset? ResetAt = null,
    string? ResetText = null);

public sealed record WorkbenchTargetQuota(string PlanName, int? PrimaryPercent, List<WorkbenchQuotaWindow> Windows,
    string? Detail = null, DateTimeOffset? UpdatedAt = null);

public sealed record WorkbenchAgentTarget(
    string Key,
    eWorkbenchProviderKind Provider,
    string InstanceId,
    string DisplayName,
    string Badge,
    string ColorHex,
    eWorkbenchAvailability Availability,
    string StatusDetail,
    string DefaultModel,
    List<string> ModelList,
    List<string> ThinkingList,
    WorkbenchProviderCapabilities Capabilities,
    string? AvatarUrl = null,
    string? DefaultThinking = null,
    Dictionary<string, List<string>>? ModelThinkingDict = null,
    [property: JsonIgnore] Dictionary<string, WorkbenchModelSelection>? ModelAliasDict = null,
    WorkbenchTargetQuota? Quota = null);

public sealed record WorkbenchPreferences(string Theme = "dark", eWorkbenchPermissionMode DefaultPermissionMode = eWorkbenchPermissionMode.Auto,
    bool CollapseStepsByDefault = true, bool TypewriterStreaming = true, int SidebarWidth = 260, int InspectorWidth = 320,
    eWorkbenchFollowUpMode FollowUpMode = eWorkbenchFollowUpMode.Steer, string FontFamily = "", string MonoFontFamily = "", int FontSize = 14)
{
    private static readonly Dictionary<string, string> DefaultShortcutDict = new(StringComparer.Ordinal)
    {
        ["toggleSidebar"] = "Ctrl+B",
        ["toggleInspector"] = "Ctrl+L",
        ["toggleTerminal"] = "Ctrl+`",
        ["newSession"] = "Ctrl+N",
        ["focusSearch"] = "Ctrl+K",
        ["openSettings"] = "Ctrl+,",
        ["renameSeat"] = "F2"
    };

    public Dictionary<string, string> Shortcuts { get; init; } = new(DefaultShortcutDict, StringComparer.Ordinal);

    internal static bool IsShortcutAction(string Action) => DefaultShortcutDict.ContainsKey(Action);
}

public sealed record WorkbenchUpdatePreferencesRequest(string? Theme = null, eWorkbenchPermissionMode? DefaultPermissionMode = null,
    bool? CollapseStepsByDefault = null, bool? TypewriterStreaming = null, int? SidebarWidth = null, int? InspectorWidth = null,
    eWorkbenchFollowUpMode? FollowUpMode = null, string? FontFamily = null, string? MonoFontFamily = null, int? FontSize = null,
    Dictionary<string, string>? Shortcuts = null);

public sealed record WorkbenchSystemFontsResponse(List<string> Fonts);

public sealed record WorkbenchOpenCodeConnectionStatus(
    string Server,
    string ServerSource,
    string State,
    eWorkbenchAvailability Availability,
    string StatusDetail,
    string Version,
    bool HasCredential,
    string CredentialSource,
    bool CanAutoPair,
    string AutoPairDetail,
    bool PairingInProgress,
    string? CliPath,
    bool CliManagesServer,
    DateTimeOffset? PairedAt);

public sealed record WorkbenchDevinConnectionStatus(
    string? CliPath,
    string CliSource,
    string? DesktopPath,
    string State,
    eWorkbenchAvailability Availability,
    string StatusDetail,
    string Version,
    bool LoggedIn,
    string CredentialSource,
    string CliDetail,
    bool CanLogin,
    bool LoginInProgress,
    string? LoginUrl,
    string LoginCommand,
    bool ManualTokenSupported);

public sealed record WorkbenchBootstrapResponse(string ProtocolVersion, List<WorkbenchWorkspace> Workspaces,
    List<WorkbenchThreadGroup> Groups, List<WorkbenchSeatSession> Seats, WorkbenchAgentTarget[] Targets, string Theme, WorkbenchPreferences Preferences);

public sealed record WorkbenchExternalSession(
    string ExternalSessionId,
    string Title,
    string Cwd,
    bool Running,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchToolDetail(
    string CallId,
    string Name,
    string InputJson,
    string OutputText,
    bool IsError);

public sealed record WorkbenchApprovalDetail(
    string ApprovalId,
    string Kind,
    string Title,
    string Description,
    string CommandText,
    string PathText,
    bool Resolved,
    eWorkbenchApprovalDecision? Decision);

public sealed record WorkbenchImageAttachment(string AttachmentId, string FileName, string MimeType, long SizeBytes, string Url);

public sealed record WorkbenchUploadAttachmentRequest(string FileName, string MimeType, string DataBase64);

public sealed record WorkbenchSendMessageRequest(string ClientRequestId, string? Prompt = null, string? Model = null,
    string? Thinking = null, List<string>? AttachmentIds = null, eWorkbenchPermissionMode? PermissionMode = null);

public sealed record WorkbenchSteerRequest(string ClientRequestId, string? Prompt = null, List<string>? AttachmentIds = null,
    string? ExpectedTurnId = null);

public sealed record WorkbenchHistoryResponse(WorkbenchSeatSession Seat, List<WorkbenchTranscriptItem> Items,
    List<WorkbenchCommandReceipt> Receipts, long WatermarkSeq, bool DeliveryUnknownPending, WorkbenchPlan? Plan = null,
    WorkbenchContextUsage? ContextUsage = null);

public sealed record WorkbenchContextUsage(long? UsedTokens, long? WindowTokens, double? UsedPercentage,
    List<WorkbenchContextDetail>? Details = null);

public sealed record WorkbenchContextDetail(string Group, string Name, long Tokens);

public sealed record WorkbenchPlan(string TurnId, List<WorkbenchPlanStep> Steps);

public sealed record WorkbenchPlanStep(string Id, string Text, string Status);

public sealed record WorkbenchTranscriptItem(
    string ItemId,
    string SeatId,
    string TurnId,
    eWorkbenchItemKind Kind,
    eWorkbenchItemStatus Status,
    string Text,
    WorkbenchToolDetail? Tool,
    WorkbenchApprovalDetail? Approval,
    long Seq,
    DateTimeOffset UpdatedAt,
    List<WorkbenchImageAttachment>? Attachments = null,
    string? Phase = null,
    WorkbenchUserInput? UserInput = null);

public sealed record WorkbenchUserInput(List<WorkbenchUserInputQuestion> Questions, bool FollowUp = false);

public sealed record WorkbenchUserInputQuestion(string Id, string Header, string Question,
    List<WorkbenchUserInputOption> Options, bool IsOther, bool IsSecret);

public sealed record WorkbenchUserInputOption(string Label, string Description);

public sealed record WorkbenchCommandReceipt(
    string ClientRequestId,
    string SeatId,
    string? TurnId,
    eWorkbenchCommandState State,
    string ErrorMessage,
    long Seq,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchEventEnvelope(
    string Version,
    string SeatId,
    long Seq,
    string TurnId,
    string ItemId,
    string EventType,
    JsonElement Payload,
    DateTimeOffset Timestamp);

public sealed record WorkbenchGitFileStatus(
    string Path,
    string IndexStatus,
    string WorktreeStatus,
    bool IsUntracked,
    bool IsBinary,
    int Additions,
    int Deletions);

public sealed record WorkbenchGitSnapshot(
    string WorkspaceId,
    string RootPath,
    bool IsGitRepository,
    string Branch,
    string HeadSha,
    bool IsEmptyRepo,
    List<WorkbenchGitFileStatus> FileList);

public sealed record WorkbenchGitDiffResult(
    string Path,
    bool Staged,
    bool IsBinary,
    bool IsUntracked,
    string DiffText);

public sealed record WorkbenchTerminalInfo(
    string TerminalId,
    string WorkspaceId,
    string Cwd,
    int Columns,
    int Rows,
    bool Running,
    int? ExitCode);

public sealed record WorkbenchFolderPickResult(
    bool Supported,
    bool Cancelled,
    string? Path);

public sealed record WorkbenchSubagentActivityItem(
    string Id,
    eWorkbenchActivitySource Source,
    eWorkbenchActivityState State,
    string Title,
    string AgentName,
    eWorkbenchProviderKind? Provider,
    string InstanceId,
    string? SeatId,
    string? WorkspaceId,
    string Stage,
    string Detail,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt);

public enum eWorkbenchSubagentSource { Native, Relay, Formation }

public enum eWorkbenchSubagentCardState { Running, Completed, Failed, Attention, Idle }

public sealed record WorkbenchSeatSubagentCard(string Id, eWorkbenchSubagentSource Source, eWorkbenchSubagentCardState State,
    string Title, string AgentName, eWorkbenchProviderKind? Provider, string? AvatarUrl, string Stage, string Detail,
    string? OutputPreview, string? SeatId, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, string? ChildSessionId = null,
    string? ProgressNow = null);

public sealed record WorkbenchSeatSubagentsResponse(string SeatId, int RunningCount, int TotalCount,
    List<WorkbenchSeatSubagentCard> Cards, DateTimeOffset UpdatedAt);

public sealed record WorkbenchSubagentContextResponse(WorkbenchSeatSubagentCard Card, List<WorkbenchTranscriptItem> Items,
    string? Summary, string SourceLabel, DateTimeOffset UpdatedAt);

public sealed record WorkbenchActivitySnapshot(
    int RunningSeatCount,
    int RunningSubagentCount,
    int AttentionCount,
    int ActiveFormationCount,
    List<WorkbenchSubagentActivityItem> Items,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchFormationMemberSummary(string Id, eFormationRole Role, string DisplayName, string InstanceId,
    eWorkbenchProviderKind? Provider, string Model, string Effort, string? SessionId, eFormationDispatchMode DispatchMode);

public sealed record WorkbenchFormationSummary(string RunId, string Theme, eFormationState State, eFormationStatus Status,
    bool SetupOnly, bool Archived, int MaxParallel, int MemberCount, int RunningCount, string? GroupId,
    DateTimeOffset CreatedAt, List<WorkbenchFormationMemberSummary> Members)
{
    public eFormationDeliveryState ActivationState { get; init; }
}

public sealed record WorkbenchFormationTemplateSummary(string Id, string Name, int Version, int MaxParallel, int MemberCount);

public sealed record WorkbenchFormationPresetSummary(string Id, string Name, string Description, List<eFormationRole> Roles);

public sealed record WorkbenchFormationsResponse(List<WorkbenchFormationSummary> Runs, List<WorkbenchFormationTemplateSummary> Templates,
    List<WorkbenchFormationPresetSummary> Presets);

public sealed record WorkbenchFormationMemberRequest(eFormationRole Role, string? DisplayName = null, string? InstanceId = null,
    string? Model = null, string? Effort = null, string? SessionId = null, eFormationDispatchMode? DispatchMode = null,
    bool? FollowCoordinator = null, int? SubagentMax = null);

public sealed record WorkbenchCreateFormationRequest(string WorkspaceId, string? Theme = null, string? Requirement = null,
    string? Context = null, string? Preset = null, string? TemplateId = null, string? CoordinatorInstanceId = null,
    string? Model = null, string? Effort = null, int? MaxParallel = null, List<WorkbenchFormationMemberRequest>? Members = null);

public sealed record WorkbenchCreateFormationResponse(WorkbenchFormationSummary Formation, WorkbenchThreadGroup Group,
    List<WorkbenchSeatSession> Seats);

public sealed record WorkbenchAttachFormationRequest(string WorkspaceId);

public sealed record WorkbenchFormationActionRequest(string Action);
