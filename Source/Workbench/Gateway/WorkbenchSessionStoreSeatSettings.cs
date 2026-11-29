using Microsoft.Data.Sqlite;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchSessionStore
{
    internal bool WasCursorSessionElevated(string InstanceId, string ExternalSessionId) => Use("""
        SELECT 1 FROM cursor_elevated_sessions WHERE instance_id=$instance AND external_session_id=$session
        """, Command => Command.ExecuteScalar() is not null, ("$instance", InstanceId), ("$session", ExternalSessionId));

    internal void MarkCursorSessionElevated(string InstanceId, string ExternalSessionId) => Execute("""
        INSERT INTO cursor_elevated_sessions(instance_id,external_session_id) VALUES($instance,$session)
        ON CONFLICT(instance_id,external_session_id) DO NOTHING
        """, ("$instance", InstanceId), ("$session", ExternalSessionId));

    private static void MigrateSeatSettings(SqliteConnection Database)
    {
        using var Migration = Database.BeginTransaction(deferred: false);
        using var Query = Database.CreateCommand();
        Query.Transaction = Migration;
        Query.CommandText = "PRAGMA table_info(seats)";
        var ColumnHashList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var Reader = Query.ExecuteReader())
            while (Reader.Read()) ColumnHashList.Add(Reader.GetString(1));
        if (!ColumnHashList.Contains("permission_mode"))
        {
            Query.CommandText = "ALTER TABLE seats ADD COLUMN permission_mode INTEGER";
            Query.ExecuteNonQuery();
        }
        if (!ColumnHashList.Contains("title_customized"))
        {
            Query.CommandText = "ALTER TABLE seats ADD COLUMN title_customized INTEGER";
            Query.ExecuteNonQuery();
        }
        Migration.Commit();
    }
}
