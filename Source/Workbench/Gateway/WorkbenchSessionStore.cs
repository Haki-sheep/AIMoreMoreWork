using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexInstanceManager.Workbench;

public sealed record WorkbenchDeliveryUnknownLock(
    eWorkbenchProviderKind Provider,
    string InstanceId,
    string ExternalSessionId,
    string ClientRequestId,
    string SeatId,
    string ErrorMessage,
    DateTimeOffset UpdatedAt);

public sealed partial class WorkbenchSessionStore : IWorkbenchSessionStore
{
    private readonly object Gate = new();
    private readonly string ConnectionString;
    private const string ToolItemsSql = "SELECT data FROM transcript_items WHERE seat_id=$seat AND json_extract(data,'$.kind')='toolCall' ORDER BY rowid";
    private const string ReceiptListSql = "SELECT data FROM command_receipts WHERE seat_id=$seat ORDER BY rowid";
    private const string DeliveryLocksBySessionSql = """
        SELECT provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at
        FROM delivery_unknown_locks
        WHERE provider=$provider AND instance_id=$instance AND external_session_id=$external
        ORDER BY rowid
        """;
    private SqliteTransaction? Transaction;
    private volatile bool recoveryCompleted;
    private bool disposed;

    internal string DatabasePath { get; }
    internal bool RecoveryCompleted => recoveryCompleted;

    internal void CompleteRecovery(Action RecoveryWork)
    {
        lock (Gate)
        {
            InTransaction(() =>
            {
                RecoveryWork();
                return true;
            });
            recoveryCompleted = true;
        }
    }

    public WorkbenchSessionStore(string? DatabasePath = null)
    {
        string FullPath = Path.GetFullPath(DatabasePath ?? Path.Combine(ManagerPaths.Root, "workbench", "workbench.sqlite"));
        this.DatabasePath = FullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(FullPath)!);
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FullPath,
            ForeignKeys = true,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
        using var Database = Open();
        using var Command = Database.CreateCommand();
        Command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS workbench_preferences(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workspaces(id TEXT PRIMARY KEY, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS groups(
                id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
                data TEXT NOT NULL, UNIQUE(id, workspace_id));
            CREATE INDEX IF NOT EXISTS groups_workspace ON groups(workspace_id);
            CREATE TABLE IF NOT EXISTS seats(
                id TEXT PRIMARY KEY, group_id TEXT NOT NULL, workspace_id TEXT NOT NULL,
                last_seq INTEGER NOT NULL DEFAULT 0, data TEXT NOT NULL,
                permission_mode INTEGER, title_customized INTEGER,
                FOREIGN KEY(group_id, workspace_id) REFERENCES groups(id, workspace_id) ON DELETE CASCADE);
            CREATE INDEX IF NOT EXISTS seats_group ON seats(group_id);
            CREATE TABLE IF NOT EXISTS deleted_native_sessions(provider INTEGER NOT NULL, instance_id TEXT NOT NULL, external_id TEXT NOT NULL,
                PRIMARY KEY(provider, instance_id, external_id));
            CREATE TABLE IF NOT EXISTS cursor_elevated_sessions(
                instance_id TEXT NOT NULL, external_session_id TEXT NOT NULL,
                PRIMARY KEY(instance_id, external_session_id));
            CREATE TABLE IF NOT EXISTS workbench_attachments(
                attachment_id TEXT PRIMARY KEY, seat_id TEXT NOT NULL REFERENCES seats(id) ON DELETE CASCADE,
                file_name TEXT NOT NULL, mime_type TEXT NOT NULL, size_bytes INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS workbench_attachments_seat ON workbench_attachments(seat_id);
            CREATE TABLE IF NOT EXISTS workbench_attachment_cleanup(
                attachment_id TEXT PRIMARY KEY, seat_id TEXT NOT NULL, mime_type TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS workbench_attachment_cascade AFTER DELETE ON workbench_attachments
                BEGIN
                    INSERT INTO workbench_attachment_cleanup VALUES(old.attachment_id, old.seat_id, old.mime_type);
                END;
            CREATE TABLE IF NOT EXISTS transcript_items(
                seat_id TEXT NOT NULL REFERENCES seats(id) ON DELETE CASCADE, item_id TEXT NOT NULL,
                seq INTEGER NOT NULL, data TEXT NOT NULL, PRIMARY KEY(seat_id, item_id));
            CREATE TABLE IF NOT EXISTS seat_plans(
                seat_id TEXT PRIMARY KEY REFERENCES seats(id) ON DELETE CASCADE, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS seat_context_usage(
                seat_id TEXT PRIMARY KEY REFERENCES seats(id) ON DELETE CASCADE, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS command_receipts(
                seat_id TEXT NOT NULL REFERENCES seats(id) ON DELETE CASCADE, client_request_id TEXT NOT NULL,
                seq INTEGER NOT NULL, data TEXT NOT NULL, PRIMARY KEY(seat_id, client_request_id));
            CREATE TABLE IF NOT EXISTS event_log(
                seat_id TEXT NOT NULL REFERENCES seats(id) ON DELETE CASCADE, seq INTEGER NOT NULL,
                data TEXT NOT NULL, PRIMARY KEY(seat_id, seq));
            CREATE TABLE IF NOT EXISTS delivery_unknown_locks(
                provider TEXT NOT NULL, instance_id TEXT NOT NULL, external_session_id TEXT NOT NULL,
                client_request_id TEXT NOT NULL, seat_id TEXT NOT NULL, error_message TEXT NOT NULL,
                updated_at TEXT NOT NULL, PRIMARY KEY(provider, instance_id, external_session_id, seat_id, client_request_id));
            CREATE INDEX IF NOT EXISTS delivery_unknown_locks_instance ON delivery_unknown_locks(instance_id, external_session_id);
            """;
        Command.ExecuteNonQuery();
        MigrateSeatSettings(Database);
        MigrateDeliveryUnknownLockTable(Database);
        SyncLegacyDeliveryUnknownLocks(Database);
        DrainAttachmentCleanup();
        WorkbenchLeaseRegistry.RegisterStore(this);
    }

    public string ReadTheme() => Use("SELECT value FROM workbench_preferences WHERE key='ui.theme'",
        Command => Command.ExecuteScalar() as string ?? "dark");

    public void SaveTheme(string Theme)
    {
        if (Theme is not ("dark" or "light")) throw new ArgumentException("主题只能为 dark 或 light", nameof(Theme));
        Execute("""
            INSERT INTO workbench_preferences(key,value) VALUES('ui.theme',$theme)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """, ("$theme", Theme));
    }

    private static void SyncLegacyDeliveryUnknownLocks(SqliteConnection Database)
    {
        using var Scan = Database.CreateCommand();
        Scan.CommandText = """
            SELECT s.data, r.data
            FROM seats s
            INNER JOIN command_receipts r ON r.seat_id = s.id
            """;
        var PendingList = new List<WorkbenchDeliveryUnknownLock>();
        using (var Reader = Scan.ExecuteReader())
        {
            while (Reader.Read())
            {
                var Seat = Deserialize<WorkbenchSeatSession>(Reader.GetString(0));
                if (string.IsNullOrWhiteSpace(Seat.ExternalSessionId)) continue;
                var Receipt = Deserialize<WorkbenchCommandReceipt>(Reader.GetString(1));
                if (Receipt.State == eWorkbenchCommandState.DeliveryUnknown)
                    PendingList.Add(new(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId, Receipt.ClientRequestId, Seat.Id, Receipt.ErrorMessage, Receipt.UpdatedAt));
            }
        }
        if (PendingList.Count == 0) return;
        using var Tx = Database.BeginTransaction(deferred: false);
        foreach (var Lock in PendingList)
        {
            using var Insert = Database.CreateCommand();
            Insert.Transaction = Tx;
            Insert.CommandText = """
                INSERT OR IGNORE INTO delivery_unknown_locks(provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at)
                VALUES($provider,$instance,$external,$request,$seat,$error,$updated)
                """;
            Insert.Parameters.AddWithValue("$provider", Lock.Provider.ToString());
            Insert.Parameters.AddWithValue("$instance", Lock.InstanceId);
            Insert.Parameters.AddWithValue("$external", Lock.ExternalSessionId);
            Insert.Parameters.AddWithValue("$request", Lock.ClientRequestId);
            Insert.Parameters.AddWithValue("$seat", Lock.SeatId);
            Insert.Parameters.AddWithValue("$error", Lock.ErrorMessage);
            Insert.Parameters.AddWithValue("$updated", Lock.UpdatedAt.ToString("O"));
            Insert.ExecuteNonQuery();
        }
        Tx.Commit();
    }

    private static void MigrateDeliveryUnknownLockTable(SqliteConnection Database)
    {
        bool clientRequestInPk = false;
        bool seatInPk = false;
        using (var Info = Database.CreateCommand())
        {
            Info.CommandText = "PRAGMA table_info(delivery_unknown_locks)";
            using var Reader = Info.ExecuteReader();
            while (Reader.Read())
            {
                string col = Reader.GetString(1);
                bool inPk = Reader.GetInt32(5) > 0;
                if (col == "client_request_id" && inPk) clientRequestInPk = true;
                if (col == "seat_id" && inPk) seatInPk = true;
            }
        }
        if (clientRequestInPk && seatInPk) return;
        using var Migration = Database.BeginTransaction(deferred: false);
        using var Step = Database.CreateCommand();
        Step.Transaction = Migration;
        Step.CommandText = """
            CREATE TABLE delivery_unknown_locks_v3(
                provider TEXT NOT NULL, instance_id TEXT NOT NULL, external_session_id TEXT NOT NULL,
                client_request_id TEXT NOT NULL, seat_id TEXT NOT NULL, error_message TEXT NOT NULL,
                updated_at TEXT NOT NULL, PRIMARY KEY(provider, instance_id, external_session_id, seat_id, client_request_id));
            INSERT OR IGNORE INTO delivery_unknown_locks_v3(provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at)
                SELECT provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at FROM delivery_unknown_locks;
            DROP TABLE delivery_unknown_locks;
            ALTER TABLE delivery_unknown_locks_v3 RENAME TO delivery_unknown_locks;
            CREATE INDEX IF NOT EXISTS delivery_unknown_locks_instance ON delivery_unknown_locks(instance_id, external_session_id);
            """;
        Step.ExecuteNonQuery();
        Migration.Commit();
    }

    #region Workspaces and groups

    public List<WorkbenchWorkspace> ListWorkspaces() => Query<WorkbenchWorkspace>("SELECT data FROM workspaces ORDER BY rowid");

    public WorkbenchWorkspace? FindWorkspace(string WorkspaceId) =>
        Query<WorkbenchWorkspace>("SELECT data FROM workspaces WHERE id=$id", ("$id", WorkspaceId)).SingleOrDefault();

    public WorkbenchWorkspace SaveWorkspace(WorkbenchWorkspace Workspace)
    {
        Execute("INSERT INTO workspaces(id,data) VALUES($id,$data) ON CONFLICT(id) DO UPDATE SET data=excluded.data",
            ("$id", Workspace.Id), ("$data", Serialize(Workspace)));
        return Workspace;
    }

    public void DeleteWorkspace(string WorkspaceId) => DeleteWithAttachments("DELETE FROM workspaces WHERE id=$id", WorkspaceId);

    public List<WorkbenchThreadGroup> ListGroups(string? WorkspaceId = null) => WorkspaceId is null
        ? Query<WorkbenchThreadGroup>("SELECT data FROM groups ORDER BY rowid")
        : Query<WorkbenchThreadGroup>("SELECT data FROM groups WHERE workspace_id=$workspace ORDER BY rowid", ("$workspace", WorkspaceId));

    public WorkbenchThreadGroup? FindGroup(string GroupId) =>
        Query<WorkbenchThreadGroup>("SELECT data FROM groups WHERE id=$id", ("$id", GroupId)).SingleOrDefault();

    public WorkbenchThreadGroup SaveGroup(WorkbenchThreadGroup Group)
    {
        Execute("""
            INSERT INTO groups(id,workspace_id,data) VALUES($id,$workspace,$data)
            ON CONFLICT(id) DO UPDATE SET workspace_id=excluded.workspace_id,data=excluded.data
            """, ("$id", Group.Id), ("$workspace", Group.WorkspaceId), ("$data", Serialize(Group)));
        return Group;
    }

    public void DeleteGroup(string GroupId) => DeleteWithAttachments("DELETE FROM groups WHERE id=$id", GroupId);

    #endregion

    #region Seats, items and receipts

    public List<WorkbenchSeatSession> ListSeats(string? GroupId = null) => GroupId is null
        ? ReadSeats("SELECT data,last_seq,permission_mode,title_customized FROM seats ORDER BY rowid")
        : ReadSeats("SELECT data,last_seq,permission_mode,title_customized FROM seats WHERE group_id=$group ORDER BY rowid", ("$group", GroupId));

    public WorkbenchSeatSession? FindSeat(string SeatId) =>
        ReadSeats("SELECT data,last_seq,permission_mode,title_customized FROM seats WHERE id=$id", ("$id", SeatId)).SingleOrDefault();

    internal static bool ReadFormationSeatArchived(string DatabasePath, string RunId, string MemberId)
    {
        if (!File.Exists(DatabasePath)) return false;
        using var Database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        Database.Open();
        using var Query = Database.CreateCommand();
        Query.CommandText = """
            SELECT EXISTS(SELECT 1 FROM seats JOIN groups ON groups.id=seats.group_id
                WHERE json_extract(groups.data,'$.formationRunId')=$run
                AND json_extract(seats.data,'$.formationMemberId')=$member AND json_extract(seats.data,'$.archived')=1)
            """;
        Query.Parameters.AddWithValue("$run", RunId);
        Query.Parameters.AddWithValue("$member", MemberId);
        return (long)Query.ExecuteScalar()! != 0;
    }

    public WorkbenchSeatSession SaveSeat(WorkbenchSeatSession Seat)
    {
        long seq = Use("""
            INSERT INTO seats(id,group_id,workspace_id,data,permission_mode,title_customized) VALUES($id,$group,$workspace,$data,$permission,$customTitle)
            ON CONFLICT(id) DO UPDATE SET group_id=excluded.group_id,workspace_id=excluded.workspace_id,data=excluded.data,
                permission_mode=excluded.permission_mode,title_customized=excluded.title_customized
            RETURNING last_seq
            """, Command => (long)Command.ExecuteScalar()!, ("$id", Seat.Id), ("$group", Seat.GroupId),
            ("$workspace", Seat.WorkspaceId), ("$data", Serialize(Seat with { PermissionMode = null })),
            ("$permission", Seat.PermissionMode is { } eMode ? (object)(int)eMode : DBNull.Value),
            ("$customTitle", Seat.FormationTitleCustomized is { } customized ? (object)(customized ? 1 : 0) : DBNull.Value));
        return Seat with { LastSeq = seq };
    }

    public void DeleteSeat(string SeatId) => DeleteWithAttachments("DELETE FROM seats WHERE id=$id", SeatId);

    internal bool NativeSessionDeleted(eWorkbenchProviderKind Provider, string InstanceId, string ExternalId) =>
        Use("SELECT 1 FROM deleted_native_sessions WHERE provider=$provider AND instance_id=$instance AND external_id=$id",
            Query => Query.ExecuteScalar() is not null, ("$provider", (int)Provider), ("$instance", InstanceId), ("$id", ExternalId));

    internal void RecordNativeDeletion(eWorkbenchProviderKind Provider, string InstanceId, string ExternalId) =>
        Execute("INSERT OR IGNORE INTO deleted_native_sessions(provider,instance_id,external_id) VALUES($provider,$instance,$id)",
            ("$provider", (int)Provider), ("$instance", InstanceId), ("$id", ExternalId));

    public List<WorkbenchTranscriptItem> ListItems(string SeatId) =>
        Query<WorkbenchTranscriptItem>("SELECT data FROM transcript_items WHERE seat_id=$seat ORDER BY rowid", ("$seat", SeatId));

    public WorkbenchPlan? ReadPlan(string SeatId) =>
        Query<WorkbenchPlan>("SELECT data FROM seat_plans WHERE seat_id=$seat", ("$seat", SeatId)).SingleOrDefault();

    public WorkbenchContextUsage? ReadContextUsage(string SeatId) =>
        Query<WorkbenchContextUsage>("SELECT data FROM seat_context_usage WHERE seat_id=$seat", ("$seat", SeatId)).SingleOrDefault();

    public void SaveContextUsage(string SeatId, WorkbenchContextUsage? Usage)
    {
        if (Usage is null) Execute("DELETE FROM seat_context_usage WHERE seat_id=$seat", ("$seat", SeatId));
        else Execute("INSERT INTO seat_context_usage(seat_id,data) VALUES($seat,$data) ON CONFLICT(seat_id) DO UPDATE SET data=excluded.data",
            ("$seat", SeatId), ("$data", Serialize(Usage)));
    }

    public void SavePlan(string SeatId, WorkbenchPlan? Plan)
    {
        if (Plan is null) Execute("DELETE FROM seat_plans WHERE seat_id=$seat", ("$seat", SeatId));
        else Execute("""
            INSERT INTO seat_plans(seat_id,data) VALUES($seat,$data)
            ON CONFLICT(seat_id) DO UPDATE SET data=excluded.data
            """, ("$seat", SeatId), ("$data", Serialize(Plan)));
    }

    internal WorkbenchTranscriptItem? FindItem(string SeatId, string ItemId) =>
        Query<WorkbenchTranscriptItem>("SELECT data FROM transcript_items WHERE seat_id=$seat AND item_id=$id", ("$seat", SeatId), ("$id", ItemId)).SingleOrDefault();

    internal WorkbenchTranscriptItem? FindPendingFollowUp(string SeatId) => Query<WorkbenchTranscriptItem>("""
        SELECT data FROM transcript_items WHERE seat_id=$seat
            AND json_extract(data,'$.status')='pending' AND json_extract(data,'$.userInput.followUp')=1
        ORDER BY rowid DESC LIMIT 1
        """, ("$seat", SeatId)).SingleOrDefault();

    internal WorkbenchTranscriptItem? FindLatestAssistantReply(string SeatId, string TurnId) => Query<WorkbenchTranscriptItem>("""
        SELECT data FROM transcript_items WHERE seat_id=$seat AND json_extract(data,'$.turnId')=$turn
            AND json_extract(data,'$.kind')='assistantMessage' AND json_extract(data,'$.phase') IS NOT 'commentary'
            AND json_extract(data,'$.text')<>'' ORDER BY rowid DESC LIMIT 1
        """, ("$seat", SeatId), ("$turn", TurnId)).SingleOrDefault();

    public void ReplaceItems(string SeatId, IReadOnlyList<WorkbenchTranscriptItem> ItemList)
    {
        if (ItemList.Any(Item => Item.SeatId != SeatId)) throw new ArgumentException("历史记录包含其他席位", nameof(ItemList));
        InTransaction(() =>
        {
            Execute("DELETE FROM transcript_items WHERE seat_id=$seat", ("$seat", SeatId));
            foreach (var Item in ItemList) UpsertItem(Item);
            return true;
        });
    }

    public WorkbenchTranscriptItem UpsertItem(WorkbenchTranscriptItem Item)
    {
        Execute("""
            INSERT INTO transcript_items(seat_id,item_id,seq,data) VALUES($seat,$id,$seq,$data)
            ON CONFLICT(seat_id,item_id) DO UPDATE SET seq=excluded.seq,data=excluded.data
            """, ("$seat", Item.SeatId), ("$id", Item.ItemId), ("$seq", Item.Seq), ("$data", Serialize(Item)));
        return Item;
    }

    internal List<WorkbenchTranscriptItem> ListToolItems(string SeatId) => Query<WorkbenchTranscriptItem>(
        ToolItemsSql, ("$seat", SeatId));

    public WorkbenchCommandReceipt? FindReceipt(string SeatId, string ClientRequestId) => Query<WorkbenchCommandReceipt>(
        "SELECT data FROM command_receipts WHERE seat_id=$seat AND client_request_id=$id", ("$seat", SeatId), ("$id", ClientRequestId)).SingleOrDefault();

    public List<WorkbenchCommandReceipt> ListReceipts(string SeatId) => Query<WorkbenchCommandReceipt>(
        ReceiptListSql, ("$seat", SeatId));

    internal void ResetReceiptsForRebind(WorkbenchSeatSession Seat)
    {
        if (Seat.ExternalSessionId is { Length: > 0 } SessionId)
        {
            foreach (var Receipt in ListReceipts(Seat.Id).Where(Receipt => Receipt.State == eWorkbenchCommandState.DeliveryUnknown))
                SaveDeliveryUnknownLock(new(Seat.Provider, Seat.InstanceId, SessionId, Receipt.ClientRequestId, Seat.Id, Receipt.ErrorMessage, Receipt.UpdatedAt));
        }
        Execute("DELETE FROM command_receipts WHERE seat_id=$seat", ("$seat", Seat.Id));
    }

    public WorkbenchCommandReceipt SaveReceipt(WorkbenchCommandReceipt Receipt) => InTransaction(() =>
    {
        Execute("""
            INSERT INTO command_receipts(seat_id,client_request_id,seq,data) VALUES($seat,$id,$seq,$data)
            ON CONFLICT(seat_id,client_request_id) DO UPDATE SET seq=excluded.seq,data=excluded.data
            WHERE excluded.seq > command_receipts.seq
            """, ("$seat", Receipt.SeatId), ("$id", Receipt.ClientRequestId), ("$seq", Receipt.Seq), ("$data", Serialize(Receipt)));
        return FindReceipt(Receipt.SeatId, Receipt.ClientRequestId)!;
    });

    /// <summary>按原生会话与请求 ID 独立持久化的待核对禁写锁 不随席位组或工作区级联删除</summary>
    public List<WorkbenchDeliveryUnknownLock> FindDeliveryUnknownLocks(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId)) return [];
        return Read(DeliveryLocksBySessionSql, ReadDeliveryUnknownLock,
            [("$provider", Provider.ToString()), ("$instance", InstanceId), ("$external", ExternalSessionId)]);
    }

    public WorkbenchDeliveryUnknownLock? FindDeliveryUnknownLock(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId) =>
        FindDeliveryUnknownLocks(Provider, InstanceId, ExternalSessionId).FirstOrDefault();

    public WorkbenchDeliveryUnknownLock? FindDeliveryUnknownLockByInstance(string InstanceId, string ExternalSessionId)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId)) return null;
        lock (Gate)
        {
            var Lock = Read("""
                SELECT provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at
                FROM delivery_unknown_locks
                WHERE instance_id=$instance AND external_session_id=$external
                ORDER BY rowid LIMIT 1
                """, ReadDeliveryUnknownLock,
                [("$instance", InstanceId), ("$external", ExternalSessionId)]).SingleOrDefault();
            if (Lock is not null || recoveryCompleted) return Lock;
            // 与 CompleteRecovery 共用 Store.Gate 避免提交恢复与置位瞬间的竞态放行
            return FindUnrecoveredReceiptLock(InstanceId, ExternalSessionId);
        }
    }

    private WorkbenchDeliveryUnknownLock? FindUnrecoveredReceiptLock(string InstanceId, string ExternalSessionId) => Use("""
        SELECT s.data, r.data
        FROM seats s
        INNER JOIN command_receipts r ON r.seat_id = s.id
        ORDER BY r.rowid
        """, Command =>
    {
        using var Reader = Command.ExecuteReader();
        while (Reader.Read())
        {
            var Seat = Deserialize<WorkbenchSeatSession>(Reader.GetString(0));
            if (Seat.InstanceId != InstanceId || Seat.ExternalSessionId != ExternalSessionId) continue;
            var Receipt = Deserialize<WorkbenchCommandReceipt>(Reader.GetString(1));
            if (Receipt.State is eWorkbenchCommandState.DeliveryUnknown or eWorkbenchCommandState.Active or eWorkbenchCommandState.Accepted or eWorkbenchCommandState.Queued)
            {
                string reason = Receipt.State == eWorkbenchCommandState.DeliveryUnknown
                    ? Receipt.ErrorMessage
                    : "工作台正在启动恢复 存在未确认的在途请求 请稍候核对";
                return new WorkbenchDeliveryUnknownLock(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId, Receipt.ClientRequestId, Seat.Id, reason, Receipt.UpdatedAt);
            }
        }
        return null;
    });

    public List<WorkbenchDeliveryUnknownLock> ListDeliveryUnknownLocks() => Read("""
        SELECT provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at
        FROM delivery_unknown_locks ORDER BY rowid
        """, ReadDeliveryUnknownLock, []);

    public void SaveDeliveryUnknownLock(WorkbenchDeliveryUnknownLock Lock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Lock.InstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Lock.ExternalSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Lock.ClientRequestId);
        Execute("""
            INSERT INTO delivery_unknown_locks(provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at)
            VALUES($provider,$instance,$external,$request,$seat,$error,$updated)
            ON CONFLICT(provider,instance_id,external_session_id,seat_id,client_request_id) DO UPDATE SET
                error_message=excluded.error_message,updated_at=excluded.updated_at
            """, ("$provider", Lock.Provider.ToString()), ("$instance", Lock.InstanceId), ("$external", Lock.ExternalSessionId),
            ("$request", Lock.ClientRequestId), ("$seat", Lock.SeatId), ("$error", Lock.ErrorMessage),
            ("$updated", Lock.UpdatedAt.ToString("O")));
    }

    public bool DeleteDeliveryUnknownLock(eWorkbenchProviderKind Provider, string InstanceId, string ExternalSessionId, string ClientRequestId, string? SeatId = null)
    {
        if (string.IsNullOrWhiteSpace(InstanceId) || string.IsNullOrWhiteSpace(ExternalSessionId) || string.IsNullOrWhiteSpace(ClientRequestId)) return false;
        if (!string.IsNullOrWhiteSpace(SeatId))
            return Use("""
                DELETE FROM delivery_unknown_locks
                WHERE provider=$provider AND instance_id=$instance AND external_session_id=$external AND seat_id=$seat AND client_request_id=$request
                """, Command => Command.ExecuteNonQuery() > 0,
                ("$provider", Provider.ToString()), ("$instance", InstanceId), ("$external", ExternalSessionId), ("$seat", SeatId), ("$request", ClientRequestId));
        return Use("""
            DELETE FROM delivery_unknown_locks
            WHERE provider=$provider AND instance_id=$instance AND external_session_id=$external AND client_request_id=$request
            """, Command => Command.ExecuteNonQuery() > 0,
            ("$provider", Provider.ToString()), ("$instance", InstanceId), ("$external", ExternalSessionId), ("$request", ClientRequestId));
    }

    internal static WorkbenchDeliveryUnknownLock? QueryDeliveryUnknownLockFromFile(string FullPath, string InstanceId, string ExternalSessionId)
    {
        try
        {
            // 仅在内核明确报告文件或目录不存在时放行 权限受限或 IO 异常一律 fail-closed
            using var Probe = new FileStream(FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception Error) when (Error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception Error)
        {
            return new(eWorkbenchProviderKind.Codex, InstanceId, ExternalSessionId, "workbench-db-unreadable", "",
                "无法确认工作台持久锁文件状态 暂缓写入 " + Error.Message, DateTimeOffset.UtcNow);
        }
        string ReadOnlyConnection = new SqliteConnectionStringBuilder
        {
            DataSource = FullPath,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 2,
            Pooling = false
        }.ToString();
        try
        {
            using var Database = new SqliteConnection(ReadOnlyConnection);
            Database.Open();
            bool hasLockTable;
            using (var CheckTable = Database.CreateCommand())
            {
                CheckTable.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='delivery_unknown_locks'";
                hasLockTable = CheckTable.ExecuteScalar() is not null;
            }
            if (hasLockTable)
            {
                using var Command = Database.CreateCommand();
                Command.CommandText = """
                    SELECT provider,instance_id,external_session_id,client_request_id,seat_id,error_message,updated_at
                    FROM delivery_unknown_locks
                    WHERE instance_id=$instance AND external_session_id=$external
                    ORDER BY rowid LIMIT 1
                    """;
                Command.Parameters.AddWithValue("$instance", InstanceId);
                Command.Parameters.AddWithValue("$external", ExternalSessionId);
                using var Reader = Command.ExecuteReader();
                if (Reader.Read()) return ReadDeliveryUnknownLock(Reader);
            }

            // 冷启动尚未执行 Gateway 恢复时 兜底检查 command_receipts 中残留的未结或旧版 deliveryUnknown 回执
            bool hasReceiptTables;
            using (var CheckReceipts = Database.CreateCommand())
            {
                CheckReceipts.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('seats','command_receipts')";
                hasReceiptTables = Convert.ToInt64(CheckReceipts.ExecuteScalar()) == 2;
            }
            if (!hasReceiptTables) return null;
            using var Scan = Database.CreateCommand();
            Scan.CommandText = """
                SELECT s.data, r.data
                FROM seats s
                INNER JOIN command_receipts r ON r.seat_id = s.id
                ORDER BY r.rowid
                """;
            using var ScanReader = Scan.ExecuteReader();
            while (ScanReader.Read())
            {
                var Seat = Deserialize<WorkbenchSeatSession>(ScanReader.GetString(0));
                if (Seat.InstanceId != InstanceId || Seat.ExternalSessionId != ExternalSessionId) continue;
                var Receipt = Deserialize<WorkbenchCommandReceipt>(ScanReader.GetString(1));
                if (Receipt.State is eWorkbenchCommandState.DeliveryUnknown or eWorkbenchCommandState.Active or eWorkbenchCommandState.Accepted or eWorkbenchCommandState.Queued)
                {
                    string reason = Receipt.State == eWorkbenchCommandState.DeliveryUnknown
                        ? Receipt.ErrorMessage
                        : "工作台存在未恢复的在途请求 请先打开工作台恢复并核对";
                    return new(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId, Receipt.ClientRequestId, Seat.Id, reason, Receipt.UpdatedAt);
                }
            }
            return null;
        }
        catch (Exception Error) when (Error is SqliteException or IOException or JsonException or InvalidDataException)
        {
            // 数据库已存在但无法确认状态时必须 fail-closed 暂缓写入 禁止静默放行
            return new(eWorkbenchProviderKind.Codex, InstanceId, ExternalSessionId, "workbench-db-unreadable", "",
                "无法读取工作台持久锁数据库 暂缓写入 请先核对工作台状态 " + Error.Message, DateTimeOffset.UtcNow);
        }
    }

    private static WorkbenchDeliveryUnknownLock ReadDeliveryUnknownLock(SqliteDataReader Reader) => new(
        Enum.Parse<eWorkbenchProviderKind>(Reader.GetString(0), ignoreCase: true),
        Reader.GetString(1),
        Reader.GetString(2),
        Reader.GetString(3),
        Reader.GetString(4),
        Reader.GetString(5),
        DateTimeOffset.Parse(Reader.GetString(6)));

    #endregion

    #region Event journal

    public WorkbenchEventEnvelope AppendEvent(string SeatId, string TurnId, string ItemId, string EventType, JsonElement Payload) =>
        AppendEvent(SeatId, TurnId, ItemId, EventType, (_, _) => Payload);

    internal WorkbenchEventEnvelope AppendEvent(string SeatId, string TurnId, string ItemId, string EventType,
        Func<long, DateTimeOffset, JsonElement> CreatePayload) => InTransaction(() =>
    {
        long seq = Use("UPDATE seats SET last_seq=last_seq+1 WHERE id=$seat RETURNING last_seq",
            Command => (long?)Command.ExecuteScalar(), ("$seat", SeatId)) ?? throw new KeyNotFoundException(SeatId);
        var Timestamp = DateTimeOffset.UtcNow;
        var Event = new WorkbenchEventEnvelope(WorkbenchProtocol.Version, SeatId, seq, TurnId, ItemId, EventType, CreatePayload(seq, Timestamp), Timestamp);
        Execute("INSERT INTO event_log(seat_id,seq,data) VALUES($seat,$seq,$data)",
            ("$seat", SeatId), ("$seq", seq), ("$data", Serialize(Event)));
        return Event;
    });

    public List<WorkbenchEventEnvelope> ListEventsAfter(string SeatId, long AfterSeq, int Limit = 500)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(AfterSeq);
        ArgumentOutOfRangeException.ThrowIfNegative(Limit);
        return Query<WorkbenchEventEnvelope>("SELECT data FROM event_log WHERE seat_id=$seat AND seq>$after ORDER BY seq LIMIT $limit",
            ("$seat", SeatId), ("$after", AfterSeq), ("$limit", Limit));
    }

    public long CurrentWatermark(string SeatId) => Use("SELECT last_seq FROM seats WHERE id=$seat",
        Command => (long?)Command.ExecuteScalar() ?? 0, ("$seat", SeatId));

    #endregion

    #region SQLite access

    internal T InTransaction<T>(Func<T> Action)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Transaction is not null) return Action();
            using var Database = Open();
            using var Active = Database.BeginTransaction(deferred: false);
            Transaction = Active;
            try
            {
                var Result = Action();
                Active.Commit();
                Transaction = null;
                DrainAttachmentCleanupIfPending();
                return Result;
            }
            finally { Transaction = null; }
        }
    }

    public void Dispose()
    {
        WorkbenchLeaseRegistry.UnregisterStore(this);
        lock (Gate) disposed = true;
    }

    private List<WorkbenchSeatSession> ReadSeats(string Sql, params (string Name, object Value)[] ParameterList) =>
        Read(Sql, Reader =>
        {
            var Seat = Deserialize<WorkbenchSeatSession>(Reader.GetString(0));
            return Seat with
            {
                LastSeq = Reader.GetInt64(1),
                PermissionMode = Reader.IsDBNull(2) ? Seat.PermissionMode : (eWorkbenchPermissionMode)Reader.GetInt32(2),
                FormationTitleCustomized = Reader.IsDBNull(3) ? null : Reader.GetBoolean(3)
            };
        }, ParameterList);

    private List<T> Query<T>(string Sql, params (string Name, object Value)[] ParameterList) =>
        Read(Sql, Reader => Deserialize<T>(Reader.GetString(0)), ParameterList);

    private List<T> Read<T>(string Sql, Func<SqliteDataReader, T> Map, (string Name, object Value)[] ParameterList) => Use(Sql, Command =>
    {
        using var Reader = Command.ExecuteReader();
        var ResultList = new List<T>();
        while (Reader.Read()) ResultList.Add(Map(Reader));
        return ResultList;
    }, ParameterList);

    private void Execute(string Sql, params (string Name, object Value)[] ParameterList) =>
        Use(Sql, Command => Command.ExecuteNonQuery(), ParameterList);

    private T Use<T>(string Sql, Func<SqliteCommand, T> Action, params (string Name, object Value)[] ParameterList)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var OwnedDatabase = Transaction is null ? Open() : null;
            using var Command = (OwnedDatabase ?? Transaction!.Connection!).CreateCommand();
            Command.Transaction = Transaction;
            Command.CommandText = Sql;
            foreach (var (Name, Value) in ParameterList) Command.Parameters.AddWithValue(Name, Value);
            return Action(Command);
        }
    }

    private SqliteConnection Open()
    {
        var Database = new SqliteConnection(ConnectionString);
        try { Database.Open(); return Database; }
        catch { Database.Dispose(); throw; }
    }

    private static string Serialize<T>(T Value) => JsonSerializer.Serialize(Value, WorkbenchWireJson.Options);

    private static T Deserialize<T>(string Value) => JsonSerializer.Deserialize<T>(Value, WorkbenchWireJson.Options)
        ?? throw new InvalidDataException("工作台数据库记录为 null");

    #endregion
}
