using System.Text.Json;

namespace CodexInstanceManager;

public sealed partial class RelayStore
{
    internal List<RelayTask> ListWorkbenchSeatTasks(string InstanceId, string SessionId)
    {
        using var Database = Open();
        using var Command = Database.CreateCommand();
        Command.CommandText = """
            SELECT data FROM relay_tasks
            WHERE json_extract(data,'$.Channel.MainInstance.Id')=$instance
              AND json_extract(data,'$.Channel.MainThreadId')=$session
            ORDER BY updated_at DESC,id
            """;
        Command.Parameters.AddWithValue("$instance", InstanceId);
        Command.Parameters.AddWithValue("$session", SessionId);
        using var Reader = Command.ExecuteReader();
        var TaskList = new List<RelayTask>();
        while (Reader.Read())
            TaskList.Add(JsonSerializer.Deserialize<RelayTask>(Reader.GetString(0)) ?? throw new InvalidDataException("席位联调任务数据为空"));
        return TaskList;
    }
}
