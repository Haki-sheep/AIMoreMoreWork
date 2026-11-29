using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexInstanceManager.Workbench;

internal static class WorkbenchPlans
{
    private static readonly string[] PlanRequestTerms = ["计划卡", "计划工具", "结构化计划", "plan card", "plan tool", "update_plan"];
    private const string ApplicationGuidance = "在 MieDeck 中，用户要求显示计划卡时，调用可用的结构化计划工具创建计划，并随执行更新步骤状态。";
    private static readonly Regex TaskCreated = new(@"\ATask #(\S+) created successfully:", RegexOptions.CultureInvariant);
    private static readonly Regex TaskRow = new(@"\A#(\S+) \[(pending|in_progress|completed)\] (.+)\z", RegexOptions.CultureInvariant);

    internal static string? GuidanceFor(string Prompt) =>
        PlanRequestTerms.Any(Term => Prompt.Contains(Term, StringComparison.OrdinalIgnoreCase)) ? ApplicationGuidance : null;

    internal static List<WorkbenchPlanStep>? ReadSteps(JsonElement Entries, string TextField)
    {
        if (Entries.ValueKind != JsonValueKind.Array) return null;
        var StepList = new List<WorkbenchPlanStep>();
        var IdCountDict = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var Entry in Entries.EnumerateArray())
        {
            string text = Entry.Text(TextField).Trim();
            string? status = ReadStatus(Entry.Text("status"));
            if (text.Length == 0 || status is null) return null;
            string id = Entry.Text("id");
            string key = id.Length > 0 ? "native:" + id : "step:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 12));
            int occurrence = IdCountDict.GetValueOrDefault(key) + 1;
            if (id.Length > 0 && occurrence != 1) return null;
            IdCountDict[key] = occurrence;
            StepList.Add(new(id.Length > 0 ? key : key + ":" + occurrence.ToString(CultureInfo.InvariantCulture), text, status));
        }
        return StepList;
    }

    internal static bool IsTaskTool(string Name) =>
        Name is "TodoWrite" or "todo_write" or "write_todos" or "writeTodos" or "update_plan" or "TaskCreate" or "TaskUpdate" or "TaskList";

    internal static List<WorkbenchPlanStep>? ReadTool(eWorkbenchProviderKind Provider, WorkbenchToolDetail Tool, WorkbenchPlan? Previous)
    {
        var Input = ReadJson(Tool.InputJson);
        if (Tool.Name == "update_plan") return ReadSteps(Input.Field("plan"), "step");
        if (Tool.Name is "TodoWrite" or "todo_write" or "write_todos" or "writeTodos")
        {
            var Updated = ReadJson(Tool.OutputText).Field("newTodos");
            return ReadSteps(Updated.ValueKind == JsonValueKind.Array ? Updated : Input.Field("todos"), "content");
        }
        if (Provider != eWorkbenchProviderKind.Claude) return null;
        var Output = ReadJson(Tool.OutputText);
        if (Tool.Name == "TaskList") return ReadTaskList(Output, Tool.OutputText);

        var StepList = Previous?.Steps.ToList() ?? [];
        if (Tool.Name == "TaskCreate")
        {
            var Task = Output.Field("task");
            string id = CliWorkbenchJson.Or(Task.Text("id"), TaskCreated.Match(Tool.OutputText).Groups[1].Value);
            string text = CliWorkbenchJson.Or(Task.Text("subject"), Input.Text("subject")).Trim();
            if (id.Length == 0 || text.Length == 0) return null;
            int existing = StepList.FindIndex(Step => Step.Id == "native:" + id);
            if (existing < 0) StepList.Add(new("native:" + id, text, "pending"));
            else StepList[existing] = StepList[existing] with { Text = text };
            return StepList;
        }
        if (Tool.Name != "TaskUpdate" || Output.Field("success").ValueKind == JsonValueKind.False) return null;
        int index = StepList.FindIndex(Step => Step.Id == "native:" + Input.Text("taskId"));
        if (index < 0) return null;
        string update = CliWorkbenchJson.Or(Output.Field("statusChange").Text("to"), Input.Text("status"));
        if (update == "deleted") StepList.RemoveAt(index);
        else
        {
            var Step = StepList[index];
            StepList[index] = Step with { Text = CliWorkbenchJson.Or(Input.Text("subject").Trim(), Step.Text), Status = ReadStatus(update) ?? Step.Status };
        }
        return StepList;
    }

    private static List<WorkbenchPlanStep>? ReadTaskList(JsonElement Output, string Text)
    {
        if (Output.Field("tasks") is { ValueKind: JsonValueKind.Array } Tasks) return ReadSteps(Tasks, "subject");
        if (Text == "No tasks found") return [];
        var StepList = new List<WorkbenchPlanStep>();
        foreach (string line in Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var Match = TaskRow.Match(line);
            if (!Match.Success) return null;
            StepList.Add(new("native:" + Match.Groups[1].Value, Match.Groups[3].Value, Match.Groups[2].Value));
        }
        return StepList.Count == 0 ? null : StepList;
    }

    private static string? ReadStatus(string Value) => Value switch
    {
        "pending" or "completed" => Value,
        "inProgress" or "in_progress" => "in_progress",
        _ => null
    };

    private static JsonElement ReadJson(string Text)
    {
        if (!Text.AsSpan().TrimStart().StartsWith("{")) return default;
        try { return JsonSerializer.Deserialize<JsonElement>(Text); }
        catch (JsonException) { return default; }
    }
}
