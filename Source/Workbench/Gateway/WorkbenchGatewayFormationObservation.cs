namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private async Task<WorkbenchHistoryResponse?> ReadObservedFormationHistoryAsync(string SeatId, CancellationToken Cancellation)
    {
        WorkbenchSeatSession Seat;
        FormationRun Run;
        FormationMember Member;
        List<RelayTask> TaskList;
        lock (SeatGate)
        {
            var Current = RequireSeat(SeatId);
            var Group = RequireGroup(Current.GroupId);
            if (Current.Archived || Current.Running || TurnDict.ContainsKey(SeatId) || Group.Archived ||
                Group.FormationRunId is not { } RunId || ReadFormationRun(RunId) is not { Archived: false, CardDeleted: false, RemovedFromView: false } Found ||
                Found.MemberList.Find(Item => Item.Id == Current.FormationMemberId) is not
                    { Role: not eFormationRole.Coordinator, DispatchMode: eFormationDispatchMode.Session, SessionId.Length: > 0 } Bound) return null;
            Run = Found;
            Member = Bound;
            TaskList = FindObservedFormationTasks(Run, Member);
            if (TaskList.Count == 0) return null;
            var Projection = ProjectMember(Current, Member);
            if (!SameNativeBinding(Current, Projection))
            {
                if (LifecycleSeatHashList.Contains(SeatId) || RenamingSeatHashList.Contains(SeatId)) return null;
                var EventList = new List<WorkbenchEventEnvelope>();
                Atomic(() =>
                {
                    ApplyFormationSeat(new(Current, Projection, true, false), null, EventList);
                    return true;
                });
                PublishEvents(EventList);
            }
            Seat = RequireSeat(SeatId);
        }

        var NativeItems = await LoadFormationHistoryAsync(Seat, Cancellation).ConfigureAwait(false) ?? [];
        var Observed = ProjectObservedFormationTasks(Seat.Id, TaskList, NativeItems);
        lock (SeatGate)
        {
            var Current = ReadHistory(SeatId);
            if (Current.Seat.Archived || Current.Seat.Running || TurnDict.ContainsKey(SeatId) || !SameNativeBinding(Current.Seat, Seat) ||
                ReadFormationRun(Run.Id)?.MemberList.Find(Item => Item.Id == Member.Id) is not { } Bound ||
                Bound.InstanceId != Seat.InstanceId || Bound.SessionId != Seat.ExternalSessionId)
                return Current;
            var ObservedHashList = Observed.Select(Item => Item.ItemId).ToHashSet(StringComparer.Ordinal);
            var Items = Current.Items.Where(Item => !ObservedHashList.Contains(Item.ItemId)).Concat(Observed)
                .GroupBy(Item => Item.TurnId.Length == 0 ? Item.ItemId : Item.TurnId)
                .OrderBy(Turn => Turn.Min(Item => Item.UpdatedAt)).SelectMany(Turn => Turn).ToList();
            return Current with { Items = Items };
        }
    }

    private List<RelayTask> FindObservedFormationTasks(FormationRun Run, FormationMember Member)
    {
        if (Relay is null) return [];
        var AttemptDict = Run.TaskList.SelectMany(Task => Task.AttemptList)
            .Where(Attempt => Attempt.MemberId == Member.Id && Attempt.DispatchMode == eFormationDispatchMode.Session &&
                Attempt.InstanceId == Member.InstanceId && Attempt.SessionId == Member.SessionId)
            .ToDictionary(Attempt => Attempt.ControllerInstanceId + "/" + Attempt.ControllerSessionId + "/" + Attempt.RequestId);
        return Relay.FormationTasks(Run.Id).Where(Task => AttemptDict.TryGetValue(Task.RequestKey, out var Attempt) &&
            Task.Channel.WorkerInstance.Id == Member.InstanceId && Task.Channel.WorkerThreadId == Member.SessionId &&
            Task.Channel.MainInstance.Id == Attempt.ControllerInstanceId && Task.Channel.MainThreadId == Attempt.ControllerSessionId)
            .OrderBy(Task => Task.CreatedAt).ToList();
    }

    private static List<WorkbenchTranscriptItem> ProjectObservedFormationTasks(string SeatId, List<RelayTask> Tasks,
        List<WorkbenchTranscriptItem> NativeItems)
    {
        var TaskDict = Tasks.ToDictionary(Task => Task.Id, _ => new List<WorkbenchTranscriptItem>());
        List<WorkbenchTranscriptItem>? Current = null;
        foreach (var Item in NativeItems)
        {
            if (Item.Kind == eWorkbenchItemKind.UserMessage)
            {
                var Task = Tasks.Find(Task => IsRelayPrompt(Item.Text, Task.Id));
                Current = Task is null ? null : TaskDict[Task.Id];
            }
            Current?.Add(Item);
        }
        var Result = new List<WorkbenchTranscriptItem>();
        foreach (var Task in Tasks)
        {
            var Items = TaskDict[Task.Id];
            if (Items.Count != 0) Result.AddRange(Items);
            else
            {
                string TurnId = "formation-relay:" + Task.Id;
                AddContextItem(Items, SeatId, TurnId, eWorkbenchItemKind.UserMessage, Task.Instructions, Task.CreatedAt);
                AddContextItem(Items, SeatId, TurnId, eWorkbenchItemKind.SystemNotice, RelayProgressText(Task), Task.ProgressAt ?? Task.UpdatedAt);
                AddContextItem(Items, SeatId, TurnId, eWorkbenchItemKind.AssistantMessage, Task.Result, Task.UpdatedAt);
                Result.AddRange(Items);
            }
        }
        return Result;
    }
}
