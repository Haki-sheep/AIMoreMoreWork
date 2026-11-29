using System.Diagnostics;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private async Task<WorkbenchSubagentContextResponse> ReadSubagentContextAsync(string SeatId, string SubagentId, CancellationToken Cancellation)
    {
        WorkbenchSeatSession Parent;
        WorkbenchSeatSubagentCard Card;
        lock (SeatGate)
        {
            Parent = RequireSeat(SeatId);
            Card = BuildSeatSubagents(SeatId).Cards.Find(Item => Item.Id == SubagentId)
                ?? throw NotFound("子智能体不属于当前席位");
            if (Card.Source == eWorkbenchSubagentSource.Formation && Card.SeatId is { } ChildSeatId)
                return new(Card, Store.ListItems(ChildSeatId), Card.OutputPreview, "编队席位", Card.UpdatedAt);
        }

        if (Card.Source == eWorkbenchSubagentSource.Relay)
            return await ReadRelaySubagentContextAsync(Parent, Card, Cancellation).ConfigureAwait(false);

        if (Card.ChildSessionId is { Length: > 0 } ChildId && Parent.ExternalSessionId is { Length: > 0 } ParentId &&
            ChildId != ParentId)
        {
            using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Deadline.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                var Provider = RequireProvider(Parent.Provider);
                var Child = Parent with { ExternalSessionId = ChildId };
                var ItemList = Provider switch
                {
                    AntigravityWorkbenchProvider Desktop => await Desktop.LoadChildHistoryAsync(Parent, ChildId, Deadline.Token).ConfigureAwait(false),
                    CodexWorkbenchProvider Codex => await Codex.LoadChildHistoryAsync(LoadSettings(), Child, Deadline.Token).ConfigureAwait(false),
                    _ => new List<WorkbenchTranscriptItem>()
                };
                if (ItemList.Count != 0)
                    return new(Card, ItemList, Card.OutputPreview, "原生子会话", ItemList.Max(Item => Item.UpdatedAt));
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested &&
                Error is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or
                    System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
            {
                Trace.TraceWarning("Workbench subagent context {0}/{1}: {2}", SeatId, SubagentId, Error.Message);
            }
        }

        var FallbackList = new List<WorkbenchTranscriptItem>();
        AddContextItem(FallbackList, SeatId, Card.Id, eWorkbenchItemKind.UserMessage, Card.Detail, Card.StartedAt);
        AddContextItem(FallbackList, SeatId, Card.Id, eWorkbenchItemKind.AssistantMessage, Card.OutputPreview, Card.UpdatedAt);
        return new(Card, FallbackList, Card.OutputPreview, "父会话记录", Card.UpdatedAt);
    }

    private async Task<WorkbenchSubagentContextResponse> ReadRelaySubagentContextAsync(WorkbenchSeatSession Parent,
        WorkbenchSeatSubagentCard Card, CancellationToken Cancellation)
    {
        var TaskItem = Relay?.FindTask(Card.Id["relay:".Length..]);
        if (TaskItem is null || TaskItem.Channel.MainInstance.Id != Parent.InstanceId || TaskItem.Channel.MainThreadId != Parent.ExternalSessionId)
            throw NotFound("联调子任务不属于当前席位");
        var Channel = TaskItem.Channel;
        string progress = RelayProgressText(TaskItem);
        if (Channel.WorkerThreadId.Length != 0 && Card.Provider is { } eProvider && ProviderDict.TryGetValue(eProvider, out var Provider))
        {
            var Child = new WorkbenchSeatSession(Card.Id, Parent.GroupId, Parent.WorkspaceId, eProvider, Channel.WorkerInstance.Id,
                Channel.WorkerThreadId, Channel.WorkerTitle, Channel.WorkerModel, Channel.WorkerThinking, eWorkbenchSeatOwner.External,
                null, Card.State == eWorkbenchSubagentCardState.Running, 0, TaskItem.CreatedAt, Card.UpdatedAt);
            using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            Deadline.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                var HistoryList = await Provider.LoadHistoryAsync(LoadSettings(), Child, Deadline.Token).ConfigureAwait(false);
                var ItemList = new List<WorkbenchTranscriptItem>();
                bool currentTask = false;
                foreach (var Item in HistoryList)
                {
                    if (Item.Kind == eWorkbenchItemKind.UserMessage) currentTask = IsRelayPrompt(Item.Text, TaskItem.Id);
                    if (currentTask) ItemList.Add(Item);
                }
                if (ItemList.Count != 0)
                {
                    AddContextItem(ItemList, Child.Id, Card.Id, eWorkbenchItemKind.SystemNotice,
                        progress.Length == 0 ? TaskItem.ProgressMessage : progress, TaskItem.ProgressAt ?? Card.UpdatedAt);
                    var UpdatedAt = ItemList.Max(Item => Item.UpdatedAt > Card.UpdatedAt ? Item.UpdatedAt : Card.UpdatedAt);
                    return new(Card, ItemList, Card.OutputPreview, "执行会话记录", UpdatedAt);
                }
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                Trace.TraceWarning("Workbench relay context {0}: {1}", TaskItem.Id, Error.Message);
            }
        }
        var EventList = new List<WorkbenchTranscriptItem>();
        AddContextItem(EventList, Parent.Id, Card.Id, eWorkbenchItemKind.UserMessage, TaskItem.Instructions, TaskItem.CreatedAt);
        foreach (string Event in TaskItem.EventList)
            AddContextItem(EventList, Parent.Id, Card.Id, eWorkbenchItemKind.SystemNotice, Event, TaskItem.UpdatedAt);
        if (progress.Length != 0 || !TaskItem.EventList.Any(Event => Event.Contains(TaskItem.ProgressMessage, StringComparison.Ordinal)))
            AddContextItem(EventList, Parent.Id, Card.Id, eWorkbenchItemKind.SystemNotice,
                progress.Length == 0 ? TaskItem.ProgressMessage : progress, TaskItem.ProgressAt ?? Card.UpdatedAt);
        AddContextItem(EventList, Parent.Id, Card.Id, eWorkbenchItemKind.AssistantMessage, TaskItem.Result, Card.UpdatedAt);
        if (TaskItem.ArtifactList.Count != 0)
            AddContextItem(EventList, Parent.Id, Card.Id, eWorkbenchItemKind.SystemNotice,
                "产物\n" + string.Join("\n", TaskItem.ArtifactList), Card.UpdatedAt);
        return new(Card, EventList, Card.OutputPreview, "联调任务记录", Card.UpdatedAt);
    }

    private static bool IsRelayPrompt(string text, string TaskId)
    {
        string prompt = text.TrimStart();
        if (prompt.StartsWith("<codex_delegation>", StringComparison.Ordinal))
        {
            try { prompt = System.Xml.Linq.XElement.Parse(prompt).Element("input")?.Value.TrimStart() ?? ""; }
            catch (System.Xml.XmlException) { return false; }
        }
        if (!prompt.StartsWith("[AIMoreMoreWork ", StringComparison.Ordinal)) return false;
        var LineList = prompt.Split('\n');
        int headerIndex = 0;
        if (LineList[0].TrimEnd() == "[AIMoreMoreWork 原任务恢复]")
        {
            headerIndex = Array.FindIndex(LineList, 1, Line => Line.StartsWith("[AIMoreMoreWork 联调任务]", StringComparison.Ordinal));
            if (headerIndex < 0) return false;
        }
        string header = LineList[headerIndex].TrimEnd();
        int delimiter = header.IndexOf(']');
        if (delimiter < 0) return false;
        string label = header[..(delimiter + 1)];
        string identity = header[(delimiter + 1)..].TrimStart();
        if (label == "[AIMoreMoreWork 联调任务]" && identity.StartsWith("task_id=", StringComparison.Ordinal))
            identity = identity["task_id=".Length..];
        else if (identity.Length == 0 && label is ("[AIMoreMoreWork 联调任务]" or "[AIMoreMoreWork Antigravity 联调任务]" or
            "[AIMoreMoreWork Claude Code 联调任务]" or "[AIMoreMoreWork Cursor 联调任务]" or "[AIMoreMoreWork DSH 联调任务]"))
            return LineList.Skip(headerIndex + 1).Take(2).Any(Line => Line.TrimEnd() == "任务 ID " + TaskId);
        else if (label is not ("[AIMoreMoreWork Antigravity]" or "[AIMoreMoreWork Claude Code]" or "[AIMoreMoreWork Cursor]" or "[AIMoreMoreWork DSH]"))
            return false;
        return identity == TaskId || identity.StartsWith(TaskId + " ", StringComparison.Ordinal);
    }

    private static string RelayProgressText(RelayTask TaskItem)
    {
        var LineList = new List<string>();
        if (TaskItem.ProgressNow.Length != 0) LineList.Add("当前 " + TaskItem.ProgressNow);
        if (TaskItem.ProgressDoneList.Count != 0) LineList.Add("已完成 " + string.Join("、", TaskItem.ProgressDoneList));
        if (TaskItem.ProgressLeftList.Count != 0) LineList.Add("待完成 " + string.Join("、", TaskItem.ProgressLeftList));
        if (TaskItem.ProgressFileList.Count != 0) LineList.Add("涉及文件 " + string.Join("、", TaskItem.ProgressFileList));
        return string.Join("\n", LineList);
    }

    private static void AddContextItem(List<WorkbenchTranscriptItem> ItemList, string SeatId, string ContextId,
        eWorkbenchItemKind Kind, string? Text, DateTimeOffset UpdatedAt)
    {
        if (string.IsNullOrWhiteSpace(Text)) return;
        long seq = ItemList.Count == 0 ? 1 : ItemList.Max(Item => Item.Seq) + 1;
        ItemList.Add(new(ContextId + ":notice:" + seq, SeatId, ContextId, Kind, eWorkbenchItemStatus.Completed,
            Text, null, null, seq, UpdatedAt));
    }
}
