using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexInstanceManager.Workbench;

public sealed record WorkbenchSendRequest(
    string SeatId,
    string ClientRequestId,
    string Prompt,
    string Model,
    string Thinking,
    string Cwd)
{
    public IReadOnlyList<WorkbenchStoredAttachment> Attachments { get; init; } = [];
    public eWorkbenchPermissionMode? PermissionMode { get; init; }
    internal string? AgentInstructions { get; init; }
    internal string ProviderPrompt => AgentInstructions is null ? Prompt : Prompt.Length == 0 ? AgentInstructions : Prompt + "\n\n" + AgentInstructions;
}

public sealed record WorkbenchStoredAttachment(string AttachmentId, string SeatId, string FileName, string MimeType,
    [property: JsonIgnore] string LocalPath, long SizeBytes, string Url)
{
    public WorkbenchImageAttachment ToWire() => new(AttachmentId, FileName, MimeType, SizeBytes, Url);

    internal async Task<string> ReadBase64Async(CancellationToken Cancellation)
    {
        await using var FileStream = OpenRead();
        byte[] DataList = new byte[checked((int)SizeBytes)];
        await FileStream.ReadExactlyAsync(DataList, Cancellation).ConfigureAwait(false);
        return Convert.ToBase64String(DataList);
    }

    internal FileStream OpenRead()
    {
        VerifyPath(LocalPath);
        var Stream = File.Open(LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (Stream.Length == SizeBytes) return Stream;
        Stream.Dispose();
        throw new IOException("工作台图片附件大小已变化");
    }

    internal static void VerifyPath(string FilePath)
    {
        string seatFolder = Path.GetDirectoryName(FilePath)!;
        RejectReparsePoint(Path.GetDirectoryName(seatFolder)!);
        RejectReparsePoint(seatFolder);
        RejectReparsePoint(FilePath);
    }

    private static void RejectReparsePoint(string PathValue)
    {
        try
        {
            if ((File.GetAttributes(PathValue) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("工作台附件路径包含重解析点");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}

public sealed record WorkbenchProviderEvent(
    string TurnId,
    string ItemId,
    string EventType,
    object Payload);

public sealed record WorkbenchAttachmentValidationError(string Code, string Message);

internal sealed class WorkbenchSteerTurnEndedException : InvalidOperationException;

public interface IWorkbenchFormationModelResolver
{
    Task<string?> ResolveFormationModelAsync(ManagerSettings Settings, string InstanceId, string Model, string Effort,
        CancellationToken Cancellation);
}

public interface IWorkbenchProvider : IDisposable
{
    eWorkbenchProviderKind Kind { get; }

    Task ApplySessionLifecycleAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, eWorkbenchSessionAction Action,
        CancellationToken Cancellation) => throw new NotSupportedException("当前 Agent 未提供原生会话操作");

    bool SupportsEagerSessionCreation => false;

    Task<List<WorkbenchAgentTarget>> ProbeTargetsAsync(ManagerSettings Settings, CancellationToken Cancellation);

    Task<WorkbenchAttachmentValidationError?> ValidateAttachmentsAsync(
        ManagerSettings Settings, WorkbenchSeatSession Seat, WorkbenchSendRequest Request, CancellationToken Cancellation)
        => Task.FromResult<WorkbenchAttachmentValidationError?>(null);

    Task<List<WorkbenchExternalSession>> ListExternalSessionsAsync(
        ManagerSettings Settings,
        string InstanceId,
        string? CwdFilter,
        CancellationToken Cancellation);

    Task<WorkbenchExternalSession> CreateSessionAsync(
        ManagerSettings Settings,
        string InstanceId,
        string Title,
        string Cwd,
        string Model,
        string Thinking,
        CancellationToken Cancellation);

    Task<List<WorkbenchTranscriptItem>> LoadHistoryAsync(
        ManagerSettings Settings,
        WorkbenchSeatSession Seat,
        CancellationToken Cancellation);

    Task RenameSessionAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string Title, CancellationToken Cancellation)
        => Task.CompletedTask;

    Task<WorkbenchContextUsage?> ReadContextDetailsAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string Cwd, CancellationToken Cancellation)
        => Task.FromResult<WorkbenchContextUsage?>(null);

    Task ReleaseUnusedSessionAsync(ManagerSettings Settings, string InstanceId, string ExternalSessionId)
        => Task.CompletedTask;

    Task<WorkbenchExternalSession?> MaterializeSessionAsync(ManagerSettings Settings, string InstanceId, string Title,
        string Cwd, string Model, string Thinking, CancellationToken Cancellation) =>
        Task.FromResult<WorkbenchExternalSession?>(null);

    Task SteerAsync(ManagerSettings Settings, WorkbenchSeatSession Seat, string ExpectedTurnId, WorkbenchSendRequest Request,
        CancellationToken Cancellation) => throw new NotSupportedException("该客户端不支持运行中引导");

    Task<WorkbenchCommandReceipt> SendMessageAsync(
        ManagerSettings Settings,
        WorkbenchSeatSession Seat,
        WorkbenchSendRequest Request,
        Func<WorkbenchProviderEvent, Task> OnEvent,
        CancellationToken Cancellation);

    Task CancelTurnAsync(
        ManagerSettings Settings,
        WorkbenchSeatSession Seat,
        string? ClientRequestId,
        CancellationToken Cancellation);

    Task RespondApprovalAsync(
        ManagerSettings Settings,
        WorkbenchSeatSession Seat,
        string ApprovalId,
        eWorkbenchApprovalDecision Decision,
        CancellationToken Cancellation);

    Task<bool> TryAnswerUserInputAsync(WorkbenchSeatSession Seat, string ItemId, IReadOnlyDictionary<string, string> AnswerDict,
        CancellationToken Cancellation) => Task.FromResult(false);

    Task EnsureDesktopLaunchedAsync(
        ManagerSettings Settings,
        string InstanceId,
        CancellationToken Cancellation);
}

public interface IWorkbenchLeaseRegistry
{
    bool TryAcquire(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId, string HolderKey, out string ConflictHolder);

    void Release(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId, string HolderKey);

    string? CurrentHolder(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId);
}

public interface IWorkbenchGitService
{
    Task<WorkbenchGitSnapshot> GetStatusAsync(WorkbenchWorkspace Workspace, CancellationToken Cancellation);

    Task<WorkbenchGitDiffResult> GetDiffAsync(WorkbenchWorkspace Workspace, string RelativePath, bool Staged, CancellationToken Cancellation);
}

public interface IWorkbenchTerminalService : IDisposable
{
    event Action<string, string>? OutputReceived;
    event Action<string, int>? Exited;

    WorkbenchTerminalInfo Create(string WorkspaceId, string Cwd, int Columns, int Rows);

    IReadOnlyList<WorkbenchTerminalInfo> List(string? WorkspaceId = null);

    void WriteInput(string TerminalId, string Data);

    void Resize(string TerminalId, int Columns, int Rows);

    void Close(string TerminalId);
}

public interface IWorkbenchSessionStore : IDisposable
{
    List<WorkbenchWorkspace> ListWorkspaces();
    WorkbenchWorkspace? FindWorkspace(string WorkspaceId);
    WorkbenchWorkspace SaveWorkspace(WorkbenchWorkspace Workspace);
    void DeleteWorkspace(string WorkspaceId);

    List<WorkbenchThreadGroup> ListGroups(string? WorkspaceId = null);
    WorkbenchThreadGroup? FindGroup(string GroupId);
    WorkbenchThreadGroup SaveGroup(WorkbenchThreadGroup Group);
    void DeleteGroup(string GroupId);

    List<WorkbenchSeatSession> ListSeats(string? GroupId = null);
    WorkbenchSeatSession? FindSeat(string SeatId);
    WorkbenchSeatSession SaveSeat(WorkbenchSeatSession Seat);
    void DeleteSeat(string SeatId);

    List<WorkbenchTranscriptItem> ListItems(string SeatId);
    void ReplaceItems(string SeatId, IReadOnlyList<WorkbenchTranscriptItem> ItemList);
    WorkbenchTranscriptItem UpsertItem(WorkbenchTranscriptItem Item);

    WorkbenchPlan? ReadPlan(string SeatId);
    WorkbenchContextUsage? ReadContextUsage(string SeatId);
    void SaveContextUsage(string SeatId, WorkbenchContextUsage? Usage);
    void SavePlan(string SeatId, WorkbenchPlan? Plan);

    WorkbenchCommandReceipt? FindReceipt(string SeatId, string ClientRequestId);
    List<WorkbenchCommandReceipt> ListReceipts(string SeatId);
    WorkbenchCommandReceipt SaveReceipt(WorkbenchCommandReceipt Receipt);

    WorkbenchEventEnvelope AppendEvent(string SeatId, string TurnId, string ItemId, string EventType, JsonElement Payload);
    List<WorkbenchEventEnvelope> ListEventsAfter(string SeatId, long AfterSeq, int Limit = 500);
    long CurrentWatermark(string SeatId);
}

public interface IWorkbenchGateway : IDisposable
{
    Uri BaseUri { get; }
    string SessionToken { get; }
    Task StartAsync(CancellationToken Cancellation);
}
