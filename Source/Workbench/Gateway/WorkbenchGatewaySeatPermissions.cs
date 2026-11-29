using System.Diagnostics;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private static bool CanManagePermissions(eWorkbenchProviderKind Provider) =>
        Provider is eWorkbenchProviderKind.Codex or eWorkbenchProviderKind.Claude or eWorkbenchProviderKind.Cursor;

    private async Task<WorkbenchAgentTarget?> FindTargetAsync(eWorkbenchProviderKind Provider, string InstanceId, CancellationToken Cancellation)
    {
        if (!ProviderDict.ContainsKey(Provider)) return null;
        try
        {
            var TargetList = await GetTargetsAsync(false, Cancellation).ConfigureAwait(false);
            return TargetList.FirstOrDefault(Item => Item.Provider == Provider && Item.InstanceId == InstanceId);
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            Trace.TraceWarning("Workbench target capability check {0}: {1}", Provider, Error.Message);
            return null;
        }
    }

    private async Task<eWorkbenchPermissionMode?> ReadInitialPermissionModeAsync(eWorkbenchProviderKind Provider, string InstanceId,
        CancellationToken Cancellation, eWorkbenchPermissionMode? DefaultMode = null)
    {
        if (!CanManagePermissions(Provider)) return null;
        var Target = await FindTargetAsync(Provider, InstanceId, Cancellation).ConfigureAwait(false);
        return Target?.Capabilities.SupportsPermissionMode == true ? DefaultMode ?? ReadPreferences().DefaultPermissionMode : null;
    }

    private void RequireCursorPermission(WorkbenchSeatSession Seat, string? ExternalId, eWorkbenchPermissionMode? Mode, bool IncludePending = false)
    {
        if (Seat.Provider != eWorkbenchProviderKind.Cursor) return;
        if (Mode == eWorkbenchPermissionMode.Full)
        {
            if (Store is not WorkbenchSessionStore)
                throw new ApiError(503, "permission_store_unavailable", "无法记录 Cursor 原生会话的完全访问权限");
            return;
        }
        if (ExternalId is null) return;
        bool elevated = Store is WorkbenchSessionStore Database && Database.WasCursorSessionElevated(Seat.InstanceId, ExternalId);
        if (!elevated && IncludePending)
            elevated = TurnDict.Values.Any(Turn => Turn.Request.PermissionMode == eWorkbenchPermissionMode.Full &&
                Store.FindSeat(Turn.Request.SeatId) is { Provider: eWorkbenchProviderKind.Cursor } Other &&
                Other.InstanceId == Seat.InstanceId && Other.ExternalSessionId == ExternalId);
        if (elevated) throw CursorDowngradeNotSupported();
    }

    private async Task RequireNativeCursorPermissionAsync(WorkbenchSeatSession Seat, eWorkbenchPermissionMode? Mode, CancellationToken Cancellation)
    {
        RequireCursorPermission(Seat, Seat.ExternalSessionId, Mode);
        if (Seat.ExternalSessionId is not { Length: > 0 } Id || Mode == eWorkbenchPermissionMode.Full ||
            ProviderDict.GetValueOrDefault(Seat.Provider) is not CursorWorkbenchProvider) return;
        bool elevated;
        try { elevated = await CursorWorkbenchNativePermissions.HasPersistedFullPermissionAsync(Id, Cancellation).ConfigureAwait(false); }
        catch (Exception Error) when (Error is IOException or InvalidDataException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or TimeoutException)
        {
            Trace.TraceWarning("Workbench Cursor permission check {0}: {1}", Id, Error.GetType().Name);
            throw new ApiError(503, "permission_capability_unavailable", "无法核对该 Cursor 原生会话存储的访问权限，请重试或新建会话");
        }
        if (!elevated) return;
        if (Store is WorkbenchSessionStore Database) Database.MarkCursorSessionElevated(Seat.InstanceId, Id);
        throw CursorDowngradeNotSupported();
    }

    private static ApiError CursorDowngradeNotSupported() => new(409, "cursor_permission_downgrade_unsupported",
        "该 Cursor 原生会话已启用过完全访问权限，原生 CLI 会保留自动批准，请新建会话以使用较低权限");
}
