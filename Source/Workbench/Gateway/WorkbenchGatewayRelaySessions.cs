using System.Diagnostics;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private void OnRelaySessionCreated(string TaskId)
    {
        lock (LifecycleGate)
        {
            if (disposed) return;
            var Import = Task.Run(() =>
            {
                try
                {
                    if (Relay?.FindTask(TaskId) is { } TaskItem) ImportRelaySessions([TaskItem]);
                }
                catch (Exception Error)
                {
                    Trace.TraceWarning("Workbench relay session {0}: {1}", TaskId, Error.Message);
                }
            });
            RequestHashList.Add(Import);
            _ = Import.ContinueWith(Completed =>
            {
                lock (LifecycleGate) RequestHashList.Remove(Completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void ImportRelaySessions()
    {
        if (Relay is null || Store.ListWorkspaces().Count == 0) return;
        try { ImportRelaySessions(Relay.ListWorkbenchCreatedSessions()); }
        catch (Exception Error)
        {
            Trace.TraceWarning("Workbench relay session sync: {0}", Error.Message);
        }
    }

    private void ImportRelaySessions(List<RelayTask> TaskList)
    {
        if (TaskList.Count == 0) return;
        lock (SeatGate)
        {
            Atomic(() =>
            {
                var WorkspaceList = Store.ListWorkspaces();
                var SeatList = Store.ListSeats();
                var BindingHashList = SeatList.Select(Seat => (Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId)).ToHashSet();
                foreach (var TaskItem in TaskList)
                {
                    var Channel = TaskItem.Channel;
                    if (!Channel.WorkerSessionCreated || Channel.CreateTitle.Length == 0 || Channel.WorkerThreadId.Length == 0 ||
                        InferProviderKind(Channel.WorkerInstance.Id) is not { } eProvider) continue;
                    var Binding = (eProvider, Channel.WorkerInstance.Id, (string?)Channel.WorkerThreadId);
                    if (BindingHashList.Contains(Binding) || Store is WorkbenchSessionStore Db &&
                        Db.NativeSessionDeleted(eProvider, Channel.WorkerInstance.Id, Channel.WorkerThreadId)) continue;
                    bool CanImport(WorkbenchWorkspace Item) => !Item.ImportedPathsOnly || TaskItem.CreatedAt >= Item.CreatedAt;
                    var Workspace = Channel.WorkingDirectory.Length == 0 ? null : WorkspaceList.Find(Item =>
                        CanImport(Item) && SameWorkspacePath(Item.RootPath, Channel.WorkingDirectory)) ?? WorkspaceList.Find(Item =>
                        CanImport(Item) && Item.Roots.Any(Root => SameWorkspacePath(Root, Channel.WorkingDirectory)));
                    string? Cwd = EmptyAsNull(Channel.WorkingDirectory);
                    if (Channel.WorkingDirectory.Length == 0 && Channel.MainThreadId.Length != 0)
                    {
                        var Parent = SeatList.Find(Seat => Seat.InstanceId == Channel.MainInstance.Id && Seat.ExternalSessionId == Channel.MainThreadId);
                        if (Parent is not null)
                        {
                            Workspace = WorkspaceList.Find(Item => Item.Id == Parent.WorkspaceId && CanImport(Item));
                            Cwd = Parent.WorkingDirectory;
                        }
                    }
                    if (Workspace is null) continue;
                    string title = Channel.CreateTitle;
                    var Now = DateTimeOffset.UtcNow;
                    var Group = new WorkbenchThreadGroup(NewId(), Workspace.Id, eWorkbenchGroupKind.Single, title, null, false, TaskItem.CreatedAt, Now);
                    var SeatItem = new WorkbenchSeatSession(NewId(), Group.Id, Workspace.Id, eProvider, Channel.WorkerInstance.Id,
                        Channel.WorkerThreadId, title, Channel.WorkerModel, Channel.WorkerThinking, eWorkbenchSeatOwner.External, null,
                        false, 0, TaskItem.CreatedAt, Now, WorkingDirectory: Cwd ?? Workspace.RootPath);
                    Store.SaveGroup(Group);
                    SeatList.Add(Store.SaveSeat(SeatItem));
                    BindingHashList.Add(Binding);
                }
                return true;
            });
        }
    }

    private async Task<WorkbenchHistoryResponse> ReadSeatHistoryAsync(string SeatId, CancellationToken Cancellation)
    {
        if (await ReadObservedFormationHistoryAsync(SeatId, Cancellation).ConfigureAwait(false) is { } FormationHistory)
            return FormationHistory;
        WorkbenchHistoryResponse Snapshot;
        lock (SeatGate) Snapshot = ReadHistory(SeatId);
        var Seat = Snapshot.Seat;
        if (Snapshot.Items.Count != 0 || Seat.Running || Seat.ExternalSessionId is not { Length: > 0 } ExternalId)
            return Snapshot;
        var TaskItem = Relay?.FindWorkbenchCreatedSession(Seat.InstanceId, ExternalId);
        bool ownedAntigravity = Seat.Provider == eWorkbenchProviderKind.Antigravity && Seat.Owner == eWorkbenchSeatOwner.Workbench;
        if (!ownedAntigravity && (Seat.Owner != eWorkbenchSeatOwner.External || TaskItem is null))
            return Snapshot;
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(6));
        List<WorkbenchTranscriptItem> ItemList;
        try
        {
            ItemList = await RequireProvider(Seat.Provider).LoadHistoryAsync(LoadSettings(), Seat, Deadline.Token).ConfigureAwait(false);
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            Trace.TraceWarning("Workbench relay session history {0}: {1}", SeatId, Error.Message);
            lock (SeatGate) return ReadHistory(SeatId);
        }
        lock (SeatGate)
        {
            var Current = ReadHistory(SeatId);
            if (!SameNativeBinding(Current.Seat, Seat) || Current.Items.Count != 0 || Current.Seat.Running) return Current;
            if (ownedAntigravity || TaskItem?.State is eRelayState.Sending or eRelayState.Running or eRelayState.Recovering or eRelayState.DispatchUncertain)
                return Current with { Items = ItemList };
            ReplaceSeatHistory(SeatId, ItemList);
            return ReadHistory(SeatId);
        }
    }
}
