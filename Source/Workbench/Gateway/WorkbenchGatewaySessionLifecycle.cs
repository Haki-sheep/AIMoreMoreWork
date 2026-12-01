namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private readonly HashSet<string> LifecycleSeatHashList = new(StringComparer.Ordinal);

    private async Task<WorkbenchSeatSession> ArchiveSeatAsync(string SeatId, bool Archived, CancellationToken Cancellation)
    {
        await FormationGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            Task Apply;
            var Events = new List<WorkbenchEventEnvelope>();
            lock (SeatGate)
            lock (WorkbenchLeaseRegistry.ReservationGate)
            {
                var Seat = RequireSeat(SeatId);
                var Group = RequireGroup(Seat.GroupId);
                if (Group.Archived) throw Conflict("请先恢复该会话所在的编队或会话组");
                if (Seat.Archived == Archived) return Seat;
                if (Seat.NativeFormationSeat) throw Conflict("原生子代理没有独立会话");
                if (Group.FormationRunId is { } RunId)
                {
                    var Run = ReadFormationRun(RunId);
                    RequireWritableFormation(Run);
                    if (Seat.FormationMemberId is not { } MemberId) throw Conflict("工作台席位未关联编队成员");
                    try { FormationService.RequireWorkbenchMember(Run!, MemberId, Seat.InstanceId); }
                    catch (InvalidOperationException Error) { throw Conflict(Error.Message); }
                }
                Apply = ApplySeatLifecycleAsync([Seat], Archived ? eWorkbenchSessionAction.Archive : eWorkbenchSessionAction.Restore,
                    () => RecordSeat(RequireSeat(SeatId) with { Archived = Archived }, Events), Cancellation);
            }
            await Apply.ConfigureAwait(false);
            lock (SeatGate) PublishEvents(Events);
            return RequireSeat(SeatId);
        }
        finally { FormationGate.Release(); }
    }

    private async Task ApplySeatLifecycleAsync(List<WorkbenchSeatSession> SeatList, eWorkbenchSessionAction Action,
        Action Commit, CancellationToken Cancellation)
    {
        string holder = "workbench-lifecycle-" + NewId();
        var LeasedList = new List<WorkbenchSeatSession>();
        var AliasList = new List<WorkbenchSeatSession>();
        if (Action == eWorkbenchSessionAction.Delete && SeatList.Any(Seat => Seat.Provider == eWorkbenchProviderKind.Dsh && !string.IsNullOrEmpty(Seat.ExternalSessionId)))
            throw Conflict("DSH 仅支持归档和恢复，已保留会话");
        try
        {
            lock (SeatGate)
            {
                var SelectedHashList = SeatList.Select(Seat => Seat.Id).ToHashSet();
                AliasList = Store.ListSeats().Where(Other => !SelectedHashList.Contains(Other.Id) && SeatList.Any(Seat =>
                    !string.IsNullOrEmpty(Seat.ExternalSessionId) && SameNativeBinding(Seat, Other))).ToList();
                if (AliasList.Any(Other => RequireGroup(Other.GroupId).Kind != eWorkbenchGroupKind.Single || Store.ListSeats(Other.GroupId).Count != 1))
                    throw Conflict("同一原生会话还关联其他会话组，请先解除关联");
                foreach (var Seat in SeatList.Concat(AliasList))
                {
                    if (Seat.Running || TurnDict.ContainsKey(Seat.Id)) throw Conflict("会话仍在运行 " + Seat.Title);
                    LifecycleSeatHashList.Add(Seat.Id);
                    if (Seat.ExternalSessionId is not { Length: > 0 } id || LeasedList.Any(Item => SameNativeBinding(Item, Seat))) continue;
                    RequireNoDeliveryUnknown(Seat, id);
                    if (!Leases.TryAcquire(Seat.Provider, Seat.InstanceId, id, holder, out string current))
                        throw Conflict("原生会话正在使用 " + current);
                    LeasedList.Add(Seat);
                }
            }
            foreach (var Seat in LeasedList)
            {
                try { await RequireProvider(Seat.Provider).ApplySessionLifecycleAsync(LoadSettings(), Seat, Action, Cancellation).ConfigureAwait(false); }
                catch (Exception Error) when (Error is IOException or NotSupportedException or TimeoutException or UnauthorizedAccessException)
                {
                    throw Conflict(Seat.Title + " 原生会话操作未完成：" + Error.Message);
                }
            }
            lock (SeatGate) Atomic(() =>
            {
                if (Action == eWorkbenchSessionAction.Delete && Store is WorkbenchSessionStore Db)
                    foreach (var Seat in LeasedList) Db.RecordNativeDeletion(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId!);
                foreach (var Alias in AliasList)
                {
                    if (Action == eWorkbenchSessionAction.Delete) DeleteSeat(Alias.Id);
                    else Store.SaveGroup(RequireGroup(Alias.GroupId) with { Archived = Action == eWorkbenchSessionAction.Archive, UpdatedAt = DateTimeOffset.UtcNow });
                }
                Commit();
                return true;
            });
        }
        finally
        {
            lock (SeatGate)
            {
                foreach (var Seat in LeasedList) Leases.Release(Seat.Provider, Seat.InstanceId, Seat.ExternalSessionId!, holder);
                foreach (var Seat in SeatList.Concat(AliasList)) LifecycleSeatHashList.Remove(Seat.Id);
            }
        }
    }

    private async Task DeleteGroupWithSessionsAsync(string GroupId, CancellationToken Cancellation)
    {
        var Group = RequireGroup(GroupId);
        var SeatList = Store.ListSeats(GroupId);
        if (Group.FormationRunId is not { } runId)
        {
            await ApplySeatLifecycleAsync(SeatList, eWorkbenchSessionAction.Delete, () => DeleteGroup(GroupId), Cancellation);
            return;
        }
        try
        {
            lock (SeatGate)
            {
                foreach (var Seat in SeatList)
                {
                    if (Seat.Running || TurnDict.ContainsKey(Seat.Id)) throw Conflict("编队仍有进行中的工作台轮次");
                    RequireNoDeliveryUnknown(Seat, Seat.ExternalSessionId);
                }
                FormationLifecycleHashList.Add(runId);
            }
            var Plan = (FormationLifecyclePlan)await ExecuteFormationAsync("lifecycle-preview", new { run_id = runId, action = "delete" }, Cancellation);
            if (Plan.TargetList.Any(Item => Item.Conversation.Exists && (Item.DeleteConversation != true || Item.Conversation.Busy)))
                throw Conflict("编队有正在运行或不支持永久删除的原生会话，已保留编队");
            await ExecuteFormationAsync("delete", new { run_id = runId, operation_id = EmptyAsNull(Plan.ResumeOperationId) ?? NewId(), plan_token = Plan.Token }, Cancellation);
            lock (SeatGate) Atomic(() =>
            {
                if (Store is WorkbenchSessionStore Db)
                    foreach (var Item in Plan.TargetList)
                        if (InferProviderKind(Item.Conversation.InstanceId) is { } eProvider)
                            Db.RecordNativeDeletion(eProvider, Item.Conversation.InstanceId, Item.Conversation.SessionId);
                DeleteGroup(GroupId);
                return true;
            });
        }
        finally { lock (SeatGate) FormationLifecycleHashList.Remove(runId); }
    }
}
