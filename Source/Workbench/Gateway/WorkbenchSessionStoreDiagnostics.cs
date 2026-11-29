using Microsoft.Data.Sqlite;

namespace CodexInstanceManager.Workbench;

internal sealed record WorkbenchSessionDiagnosticSnapshot(
    WorkbenchWorkspace Workspace, WorkbenchThreadGroup Group, WorkbenchSeatSession Seat,
    List<WorkbenchTranscriptItem> ToolItemList, List<WorkbenchCommandReceipt> ReceiptList,
    List<WorkbenchDeliveryUnknownLock> DeliveryLockList);

public sealed partial class WorkbenchSessionStore
{
    internal static WorkbenchSessionDiagnosticSnapshot ReadDiagnostics(string Selector, string? Project, string? DatabasePath)
    {
        string path = Path.GetFullPath(DatabasePath ?? Path.Combine(ManagerPaths.Root, "workbench", "workbench.sqlite"));
        if (!File.Exists(path)) throw new FileNotFoundException("未找到工作台会话数据库", path);

        using var Database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        Database.Open();
        using var Snapshot = Database.BeginTransaction(deferred: true);
        using var MatchCommand = Database.CreateCommand();
        MatchCommand.Transaction = Snapshot;
        MatchCommand.CommandText = """
            SELECT w.data, g.data, s.data, s.id,
                   CASE WHEN s.id=$selector COLLATE NOCASE THEN 0
                        WHEN json_extract(s.data,'$.externalSessionId')=$selector COLLATE NOCASE THEN 1
                        ELSE 2 END AS match_priority
            FROM seats s
            JOIN groups g ON g.id=s.group_id
            JOIN workspaces w ON w.id=s.workspace_id
            WHERE ($project IS NULL OR w.id=$project COLLATE NOCASE OR json_extract(w.data,'$.name')=$project COLLATE NOCASE)
              AND (s.id=$selector COLLATE NOCASE OR json_extract(s.data,'$.externalSessionId')=$selector COLLATE NOCASE
                   OR json_extract(s.data,'$.title')=$selector COLLATE NOCASE OR json_extract(g.data,'$.title')=$selector COLLATE NOCASE)
            ORDER BY match_priority, s.id
            """;
        MatchCommand.Parameters.AddWithValue("$selector", Selector);
        MatchCommand.Parameters.AddWithValue("$project", (object?)Project ?? DBNull.Value);
        WorkbenchWorkspace Workspace;
        WorkbenchThreadGroup Group;
        WorkbenchSeatSession Seat;
        using (var Reader = MatchCommand.ExecuteReader())
        {
            if (!Reader.Read()) throw new InvalidOperationException("未找到工作台会话 " + Selector);
            Workspace = Deserialize<WorkbenchWorkspace>(Reader.GetString(0));
            Group = Deserialize<WorkbenchThreadGroup>(Reader.GetString(1));
            Seat = Deserialize<WorkbenchSeatSession>(Reader.GetString(2));
            int priority = Reader.GetInt32(4);
            if (Reader.Read() && Reader.GetInt32(4) == priority)
            {
                var SeatIdList = new List<string> { Seat.Id, Reader.GetString(3) };
                while (Reader.Read() && Reader.GetInt32(4) == priority) SeatIdList.Add(Reader.GetString(3));
                throw new InvalidOperationException("匹配到多个工作台席位 请指定 --project 或准确席位 ID " + string.Join(", ", SeatIdList));
            }
        }

        var ToolItemList = ReadSeatRows<WorkbenchTranscriptItem>(ToolItemsSql);
        var ReceiptList = ReadSeatRows<WorkbenchCommandReceipt>(ReceiptListSql);
        return new(Workspace, Group, Seat, ToolItemList, ReceiptList,
            ReadDiagnosticDeliveryLocks(Database, Snapshot, Seat));

        List<T> ReadSeatRows<T>(string Sql)
        {
            using var Command = Database.CreateCommand();
            Command.Transaction = Snapshot;
            Command.CommandText = Sql;
            Command.Parameters.AddWithValue("$seat", Seat.Id);
            using var Reader = Command.ExecuteReader();
            var ItemList = new List<T>();
            while (Reader.Read()) ItemList.Add(Deserialize<T>(Reader.GetString(0)));
            return ItemList;
        }
    }

    private static List<WorkbenchDeliveryUnknownLock> ReadDiagnosticDeliveryLocks(
        SqliteConnection Database, SqliteTransaction Snapshot, WorkbenchSeatSession Seat)
    {
        if (Seat.ExternalSessionId is not { Length: > 0 } SessionId) return [];
        using var Command = Database.CreateCommand();
        Command.Transaction = Snapshot;
        Command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='delivery_unknown_locks'";
        if (Command.ExecuteScalar() is null) return [];
        Command.CommandText = DeliveryLocksBySessionSql;
        Command.Parameters.AddWithValue("$provider", Seat.Provider.ToString());
        Command.Parameters.AddWithValue("$instance", Seat.InstanceId);
        Command.Parameters.AddWithValue("$external", SessionId);
        using var Reader = Command.ExecuteReader();
        var LockList = new List<WorkbenchDeliveryUnknownLock>();
        while (Reader.Read()) LockList.Add(ReadDeliveryUnknownLock(Reader));
        return LockList;
    }
}
