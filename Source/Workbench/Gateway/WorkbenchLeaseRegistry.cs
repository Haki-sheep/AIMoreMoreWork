using System.Diagnostics;

namespace CodexInstanceManager.Workbench;

public sealed class WorkbenchSessionBusyException : InvalidOperationException
{
    public string InstanceId { get; }
    public string ExternalSessionId { get; }
    public string ConflictHolder { get; }

    public WorkbenchSessionBusyException(string InstanceId, string ExternalSessionId, string ConflictHolder, string Message)
        : base(Message)
    {
        this.InstanceId = InstanceId;
        this.ExternalSessionId = ExternalSessionId;
        this.ConflictHolder = ConflictHolder;
    }
}

public sealed class WorkbenchLeaseRegistry : IWorkbenchLeaseRegistry
{
    private static readonly Dictionary<(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId), string> HolderDict = new();
    private static readonly Dictionary<(string InstanceId, string ExternalSessionId), string> ExternalSendLeaseDict = new();
    private static readonly Dictionary<string, Dictionary<string, HashSet<string>>> PendingCreateHolderDict = new(StringComparer.Ordinal);
    private static readonly HashSet<WorkbenchSessionStore> ActiveStoreHashList = new();
    private static readonly HashSet<RelayStore> ActiveRelayStoreHashList = new();
    private static readonly Dictionary<string, int> DatabasePathRefCountDict = new(StringComparer.OrdinalIgnoreCase);
    private readonly RelayStore? Relay;

    /// <summary>联调和编队须在同一锁内检查工作台占用 短期发送租约 持久禁写锁并持久化活跃预约</summary>
    public static object ReservationGate { get; } = new();

    /// <summary>工作台租约 发送租约 联调预约或待核对禁写锁释放后在锁外通知挂起队列</summary>
    public static event Action<string, string>? LeaseReleased;

    public WorkbenchLeaseRegistry(RelayStore? Relay = null) => this.Relay = Relay;

    internal static void RegisterStore(WorkbenchSessionStore Store)
    {
        lock (ReservationGate) ActiveStoreHashList.Add(Store);
    }

    internal static void UnregisterStore(WorkbenchSessionStore Store)
    {
        lock (ReservationGate) ActiveStoreHashList.Remove(Store);
    }

    internal static void RegisterRelayStore(RelayStore Store)
    {
        lock (ReservationGate) ActiveRelayStoreHashList.Add(Store);
    }

    internal static void UnregisterRelayStore(RelayStore Store)
    {
        lock (ReservationGate) ActiveRelayStoreHashList.Remove(Store);
    }

    internal static void RegisterDatabasePath(string DatabasePath)
    {
        string FullPath = Path.GetFullPath(DatabasePath);
        lock (ReservationGate)
        {
            DatabasePathRefCountDict[FullPath] = DatabasePathRefCountDict.GetValueOrDefault(FullPath) + 1;
        }
    }

    internal static void UnregisterDatabasePath(string DatabasePath)
    {
        string FullPath = Path.GetFullPath(DatabasePath);
        lock (ReservationGate)
        {
            if (!DatabasePathRefCountDict.TryGetValue(FullPath, out int count)) return;
            if (count <= 1) DatabasePathRefCountDict.Remove(FullPath);
            else DatabasePathRefCountDict[FullPath] = count - 1;
        }
    }

    internal static HashSet<string> CollectKnownWorkbenchSessions(string InstanceId)
    {
        List<WorkbenchSessionStore> StoreList;
        lock (ReservationGate) StoreList = ActiveStoreHashList.ToList();
        var ResultHashList = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Store in StoreList)
        {
            try
            {
                foreach (var Seat in Store.ListSeats())
                {
                    if (Seat.InstanceId == InstanceId && !string.IsNullOrWhiteSpace(Seat.ExternalSessionId))
                        ResultHashList.Add(Seat.ExternalSessionId);
                }
            }
            catch (ObjectDisposedException) { }
        }
        return ResultHashList;
    }

    internal static List<WorkbenchRegisteredSession> FindNamedSessions(eWorkbenchProviderKind Provider, string InstanceId, string Title, string? Cwd)
    {
        return RegisteredDatabasePaths().SelectMany(PathValue => WorkbenchSessionStore.ReadNamedSessions(PathValue, Provider, InstanceId, Title))
            .Where(Session => string.IsNullOrWhiteSpace(Cwd) || ManagerPaths.Same(Session.Cwd, Cwd))
            .DistinctBy(Session => Session.Id).ToList();
    }

    internal static bool HasWorkbenchOwnedCursorSession(string SessionId, string Cwd) =>
        RegisteredDatabasePaths().Any(PathValue => WorkbenchSessionStore.ReadNamedSessions(PathValue,
            eWorkbenchProviderKind.Cursor, CursorRelayRunner.InstanceId, SessionId, OwnedExact: true)
            .Any(Session => ManagerPaths.Same(Session.Cwd, Cwd)));

    private static List<string> RegisteredDatabasePaths()
    {
        lock (ReservationGate)
            return DatabasePathRefCountDict.Keys.Concat(ActiveStoreHashList.Select(Store => Store.DatabasePath))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool IsFormationSeatArchived(string RunId, string MemberId) =>
        RegisteredDatabasePaths().Any(PathValue => WorkbenchSessionStore.ReadFormationSeatArchived(PathValue, RunId, MemberId));

    /// <summary>新建目标在桌面返回真实线程 ID 前阻止工作台抢占非既有新会话 同时保留既有会话可用</summary>
    internal static void BeginPendingSessionCreate(string InstanceId, string HolderKey, HashSet<string> PreExistingIds)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(HolderKey)) return;
        lock (ReservationGate)
        {
            if (!PendingCreateHolderDict.TryGetValue(InstanceId, out var HolderMap))
            {
                HolderMap = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                PendingCreateHolderDict[InstanceId] = HolderMap;
            }
            HolderMap[HolderKey] = new HashSet<string>(PreExistingIds, StringComparer.Ordinal);
        }
    }

    internal static void EndPendingSessionCreate(string InstanceId, string HolderKey)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(HolderKey)) return;
        lock (ReservationGate) EndPendingSessionCreateLocked(InstanceId, HolderKey);
    }

    internal static void EndPendingSessionCreateLocked(string InstanceId, string HolderKey)
    {
        if (!PendingCreateHolderDict.TryGetValue(InstanceId, out var HolderMap)) return;
        HolderMap.Remove(HolderKey);
        if (HolderMap.Count == 0) PendingCreateHolderDict.Remove(InstanceId);
    }

    /// <summary>新建未绑定会话 ID 的空目标不与已有工作台会话冲突</summary>
    public static bool IsHeldByWorkbench(string InstanceId, string ExternalSessionId)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId)) return false;
        lock (ReservationGate)
            return HolderDict.Keys.Any(Key => Key.InstanceId == InstanceId && Key.ExternalSessionId == ExternalSessionId);
    }

    /// <summary>检查原生会话是否正在被编队或联调短期发送租约占用</summary>
    public static bool IsHeldByExternalSend(string InstanceId, string ExternalSessionId, out string Holder)
    {
        Holder = "";
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId)) return false;
        lock (ReservationGate)
        {
            if (ExternalSendLeaseDict.TryGetValue((InstanceId, ExternalSessionId), out string? Found))
            {
                Holder = Found;
                return true;
            }
            return false;
        }
    }

    /// <summary>检查原生会话是否存在尚未人工核对解锁的持久化 DeliveryUnknown 禁写锁或未恢复在途请求</summary>
    public static bool TryGetDeliveryUnknownLock(string InstanceId, string ExternalSessionId, out WorkbenchDeliveryUnknownLock Lock)
    {
        Lock = null!;
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId)) return false;
        List<WorkbenchSessionStore> StoreList;
        List<string> FallbackPathList;
        lock (ReservationGate)
        {
            StoreList = ActiveStoreHashList.ToList();
            var CoveredHashList = new HashSet<string>(StoreList.Select(Store => Store.DatabasePath), StringComparer.OrdinalIgnoreCase);
            FallbackPathList = DatabasePathRefCountDict.Keys.Where(PathValue => !CoveredHashList.Contains(PathValue)).ToList();
        }
        foreach (var Store in StoreList)
        {
            try
            {
                if (Store.FindDeliveryUnknownLockByInstance(InstanceId, ExternalSessionId) is { } Found)
                {
                    Lock = Found;
                    return true;
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception Error)
            {
                Lock = new(eWorkbenchProviderKind.Codex, InstanceId, ExternalSessionId, "workbench-db-unreadable", "",
                    "无法读取工作台持久锁 暂缓写入 " + Error.Message, DateTimeOffset.UtcNow);
                return true;
            }
        }
        foreach (string PathValue in FallbackPathList)
        {
            if (WorkbenchSessionStore.QueryDeliveryUnknownLockFromFile(PathValue, InstanceId, ExternalSessionId) is { } Found)
            {
                Lock = Found;
                return true;
            }
        }
        return false;
    }

    /// <summary>联调通知与编队激活/通知发送前原子取得短期写租约 与无关 Relay worker 预约互斥 允许直属父任务回传</summary>
    public static bool TryAcquireExternalSend(
        string InstanceId,
        string ExternalSessionId,
        string HolderKey,
        out string ConflictHolder,
        string? AllowedWorkerReservationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(InstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ExternalSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(HolderKey);
        lock (ReservationGate)
        {
            foreach (var Entry in HolderDict)
            {
                if (Entry.Key.InstanceId == InstanceId && Entry.Key.ExternalSessionId == ExternalSessionId)
                {
                    ConflictHolder = Entry.Value;
                    return false;
                }
            }

            var Key = (InstanceId, ExternalSessionId);
            if (ExternalSendLeaseDict.TryGetValue(Key, out string? ExternalHolder) && ExternalHolder != HolderKey)
            {
                ConflictHolder = ExternalHolder;
                return false;
            }

            if (FindWorkerRelayReservationLocked(null, InstanceId, ExternalSessionId, AllowedWorkerReservationId) is { } WorkerReservation)
            {
                ConflictHolder = "relay-worker:" + WorkerReservation.Id;
                return false;
            }

            if (PendingCreateHolderDict.TryGetValue(InstanceId, out var CreateHolders))
            {
                foreach (var Entry in CreateHolders)
                {
                    if (!Entry.Value.Contains(ExternalSessionId))
                    {
                        ConflictHolder = Entry.Key;
                        return false;
                    }
                }
            }

            if (FindUncertainCreateConflictLocked(null, InstanceId, ExternalSessionId) is { } UncertainTaskId)
            {
                ConflictHolder = "relay-uncertain-create:" + UncertainTaskId;
                return false;
            }

            if (TryGetDeliveryUnknownLock(InstanceId, ExternalSessionId, out var UnknownLock))
            {
                ConflictHolder = "deliveryUnknown:" + UnknownLock.ClientRequestId;
                return false;
            }

            ExternalSendLeaseDict[Key] = HolderKey;
            ConflictHolder = "";
            return true;
        }
    }

    public static void ReleaseExternalSend(string InstanceId, string ExternalSessionId, string HolderKey)
    {
        bool released = false;
        lock (ReservationGate)
        {
            var Key = (InstanceId, ExternalSessionId);
            if (ExternalSendLeaseDict.TryGetValue(Key, out string? Holder) && Holder == HolderKey)
            {
                ExternalSendLeaseDict.Remove(Key);
                released = true;
            }
        }
        if (released) NotifyLeaseReleased(InstanceId, ExternalSessionId);
    }

    internal static void NotifyLeaseReleased(string InstanceId, string ExternalSessionId)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId)) return;
        var Handler = LeaseReleased;
        if (Handler is null) return;
        foreach (var Subscriber in Handler.GetInvocationList())
        {
            try { ((Action<string, string>)Subscriber)(InstanceId, ExternalSessionId); }
            catch (Exception Error) { Trace.TraceError("Workbench LeaseReleased subscriber failed: {0}", Error); }
        }
    }

    public bool TryAcquire(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId, string HolderKey, out string ConflictHolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(InstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ExternalSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(HolderKey);
        lock (ReservationGate)
        {
            var Key = (Provider, InstanceId, ExternalSessionId);
            if (HolderDict.TryGetValue(Key, out string? Holder) && Holder != HolderKey)
            {
                ConflictHolder = Holder;
                return false;
            }

            if (ExternalSendLeaseDict.TryGetValue((InstanceId, ExternalSessionId), out string? ExternalHolder))
            {
                ConflictHolder = ExternalHolder;
                return false;
            }

            if (PendingCreateHolderDict.TryGetValue(InstanceId, out var CreateHolders))
            {
                foreach (var Entry in CreateHolders)
                {
                    if (!Entry.Value.Contains(ExternalSessionId))
                    {
                        ConflictHolder = Entry.Key;
                        return false;
                    }
                }
            }

            if (TryGetDeliveryUnknownLock(InstanceId, ExternalSessionId, out var UnknownLock))
            {
                ConflictHolder = "deliveryUnknown:" + UnknownLock.ClientRequestId;
                return false;
            }

            if (FindAnyRelayReservationLocked(Relay, InstanceId, ExternalSessionId) is { } Reservation)
            {
                ConflictHolder = "relay:" + Reservation.Id;
                return false;
            }

            if (FindUncertainCreateConflictLocked(Relay, InstanceId, ExternalSessionId) is { } UncertainTaskId)
            {
                ConflictHolder = "relay-uncertain-create:" + UncertainTaskId;
                return false;
            }

            HolderDict[Key] = HolderKey;
            ConflictHolder = "";
            return true;
        }
    }

    public void Release(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId, string HolderKey)
    {
        bool released = false;
        lock (ReservationGate)
        {
            var Key = (Provider, InstanceId, ExternalSessionId);
            if (HolderDict.TryGetValue(Key, out string? Holder) && Holder == HolderKey)
            {
                HolderDict.Remove(Key);
                released = true;
            }
        }
        if (released) NotifyLeaseReleased(InstanceId, ExternalSessionId);
    }

    public string? CurrentHolder(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId)
    {
        lock (ReservationGate)
        {
            if (HolderDict.TryGetValue((Provider, InstanceId, ExternalSessionId), out string? Holder)) return Holder;
            return ExternalSendLeaseDict.GetValueOrDefault((InstanceId, ExternalSessionId));
        }
    }

    private static RelayReservation? FindWorkerRelayReservationLocked(
        RelayStore? LocalStore,
        string InstanceId,
        string ExternalSessionId,
        string? AllowedWorkerReservationId)
    {
        foreach (var Store in EnumerateRelayStoresLocked(LocalStore))
        {
            var Slot = Store.Reservations().Find(Item =>
                Item.WorkerInstanceId == InstanceId &&
                Item.WorkerThreadId.Length != 0 &&
                Item.WorkerThreadId == ExternalSessionId &&
                (string.IsNullOrEmpty(AllowedWorkerReservationId) || Item.Id != AllowedWorkerReservationId));
            if (Slot is not null) return Slot;
        }
        return null;
    }

    private static RelayReservation? FindAnyRelayReservationLocked(RelayStore? LocalStore, string InstanceId, string ExternalSessionId)
    {
        foreach (var Store in EnumerateRelayStoresLocked(LocalStore))
        {
            var Slot = Store.Reservations().Find(Item =>
                (Item.WorkerInstanceId == InstanceId && Item.WorkerThreadId.Length != 0 && Item.WorkerThreadId == ExternalSessionId) ||
                (Item.MainInstanceId == InstanceId && Item.MainThreadId == ExternalSessionId));
            if (Slot is not null) return Slot;
        }
        return null;
    }

    private static string? FindUncertainCreateConflictLocked(RelayStore? LocalStore, string InstanceId, string ExternalSessionId)
    {
        foreach (var Store in EnumerateRelayStoresLocked(LocalStore))
        {
            foreach (var (TaskId, PreExistingIds) in Store.UncertainCreateReservations(InstanceId))
            {
                if (!PreExistingIds.Contains(ExternalSessionId)) return TaskId;
            }
        }
        return null;
    }

    private static IEnumerable<RelayStore> EnumerateRelayStoresLocked(RelayStore? LocalStore)
    {
        if (LocalStore is not null) yield return LocalStore;
        foreach (var Store in ActiveRelayStoreHashList)
        {
            if (!ReferenceEquals(Store, LocalStore)) yield return Store;
        }
    }
}
