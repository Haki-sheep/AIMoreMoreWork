using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CodexInstanceManager.Workbench;

internal sealed record WorkbenchRegisteredSession(string Id, string Title, string Cwd, string Model, string Thinking);

public sealed partial class WorkbenchSessionStore
{
    internal static List<WorkbenchRegisteredSession> ReadNamedSessions(string PathValue, eWorkbenchProviderKind Provider, string InstanceId,
        string Title, bool OwnedExact = false)
    {
        if (!File.Exists(PathValue)) return [];
        try
        {
            using var Database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = PathValue, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            Database.Open();
            using var Command = Database.CreateCommand();
            Command.CommandText = """
                SELECT s.data, w.data FROM seats s
                JOIN groups g ON g.id=s.group_id
                JOIN workspaces w ON w.id=s.workspace_id
                WHERE json_extract(s.data,'$.instanceId')=$instance
                  AND json_extract(s.data,'$.provider')=$provider
                  AND ($includeUnbound=1 OR COALESCE(json_extract(s.data,'$.externalSessionId'),'')<>'')
                  AND (($owned=1 AND json_extract(s.data,'$.owner')='workbench'
                        AND json_extract(s.data,'$.externalSessionId')=$title COLLATE NOCASE)
                    OR ($owned=0 AND COALESCE(json_extract(g.data,'$.archived'),0)=0
                        AND ($cursor=0 OR json_extract(s.data,'$.owner')='workbench')
                        AND (json_extract(s.data,'$.title')=$title OR json_extract(g.data,'$.title')=$title
                          OR ($cli=1 AND json_extract(s.data,'$.externalSessionId')=$title))))
                """;
            Command.Parameters.AddWithValue("$instance", InstanceId);
            Command.Parameters.AddWithValue("$includeUnbound", Provider == eWorkbenchProviderKind.Antigravity && !OwnedExact);
            Command.Parameters.AddWithValue("$provider", Provider.ToString().ToLowerInvariant());
            Command.Parameters.AddWithValue("$title", Title);
            Command.Parameters.AddWithValue("$cli", Provider is eWorkbenchProviderKind.Claude or eWorkbenchProviderKind.Cursor);
            Command.Parameters.AddWithValue("$owned", OwnedExact);
            Command.Parameters.AddWithValue("$cursor", Provider == eWorkbenchProviderKind.Cursor);
            using var Reader = Command.ExecuteReader();
            var SessionList = new List<WorkbenchRegisteredSession>();
            while (Reader.Read())
            {
                var Seat = Deserialize<WorkbenchSeatSession>(Reader.GetString(0));
                var Workspace = Deserialize<WorkbenchWorkspace>(Reader.GetString(1));
                SessionList.Add(new(Seat.ExternalSessionId ?? "", Seat.ExternalSessionId == Title ? Seat.Title : Title,
                    Seat.WorkingDirectory ?? Workspace.RootPath, Seat.Model, Seat.Thinking));
            }
            return SessionList;
        }
        catch (Exception Error) when (Error is SqliteException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (Provider == eWorkbenchProviderKind.Antigravity)
                throw new IOException("无法核对工作台会话登记 请按原生 ID 重试 " + Title, Error);
            Trace.TraceWarning("Workbench named sessions {0}: {1}", PathValue, Error.Message);
            return [];
        }
    }
}
