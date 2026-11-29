using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class CliTurnDeliveryException(string Message, Exception Cause) : IOException(Message, Cause);

internal sealed class CliWorkbenchTurn
{
    private readonly CancellationTokenSource Lifetime;
    private readonly Func<WorkbenchProviderEvent, Task> OnEvent;
    private readonly Dictionary<string, WorkbenchTranscriptItem> ItemDict = new(StringComparer.Ordinal);

    public WorkbenchSendRequest Request { get; }
    public string SessionId { get; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public CancellationToken Token { get; }

    public CliWorkbenchTurn(WorkbenchSendRequest Request, string SessionId, Func<WorkbenchProviderEvent, Task> OnEvent, CancellationTokenSource Lifetime)
    {
        this.Request = Request;
        this.SessionId = SessionId;
        this.OnEvent = OnEvent;
        this.Lifetime = Lifetime;
        Token = Lifetime.Token;
    }

    public void Cancel() => Lifetime.Cancel();

    public Task EmitAsync(string Type, string ItemId, object Payload)
        => OnEvent(new(Id, ItemId, Type, Payload));

    public Task StartedAsync() => EmitAsync(WorkbenchEventTypes.TurnStarted, "", new { clientRequestId = Request.ClientRequestId });

    public Task ContextAsync(WorkbenchContextUsage? Usage) =>
        Usage is null ? Task.CompletedTask : EmitAsync(WorkbenchEventTypes.ContextUpdated, "", Usage);

    public Task PlanAsync(JsonElement Entries, string TextField)
    {
        var StepList = WorkbenchPlans.ReadSteps(Entries, TextField);
        return StepList is null ? Task.CompletedTask : EmitAsync(WorkbenchEventTypes.PlanUpdated, "", new WorkbenchPlan(Id, StepList));
    }

    public async Task DeltaAsync(string Type, string ItemId, string Delta)
    {
        if (Delta.Length == 0) return;
        var eKind = Type == WorkbenchEventTypes.ReasoningDelta ? eWorkbenchItemKind.Reasoning : eWorkbenchItemKind.AssistantMessage;
        var Previous = ItemDict.GetValueOrDefault(ItemId);
        ItemDict[ItemId] = new(ItemId, Request.SeatId, Id, eKind, eWorkbenchItemStatus.Streaming,
            (Previous?.Text ?? "") + Delta, null, null, 0, DateTimeOffset.UtcNow, Phase: Previous?.Phase);
        await EmitAsync(Type, ItemId, new { delta = Delta, text = Delta, kind = eKind }).ConfigureAwait(false);
    }

    public Task ItemAsync(string ItemId, eWorkbenchItemKind Kind, eWorkbenchItemStatus Status, string Text, WorkbenchToolDetail? Tool = null,
        WorkbenchApprovalDetail? Approval = null, string? Phase = null)
    {
        string type = Kind == eWorkbenchItemKind.ToolCall ? WorkbenchEventTypes.ToolUpdate : WorkbenchEventTypes.ItemUpsert;
        var Item = new WorkbenchTranscriptItem(ItemId, Request.SeatId, Id, Kind, Status, Text, Tool, Approval, 0, DateTimeOffset.UtcNow, Phase: Phase);
        if (ItemDict.TryGetValue(ItemId, out var Previous) && Previous == (Item with { UpdatedAt = Previous.UpdatedAt })) return Task.CompletedTask;
        ItemDict[ItemId] = Item;
        return EmitAsync(type, ItemId, Item);
    }

    public async Task FinishItemsAsync(eWorkbenchCommandState State)
    {
        foreach (var Item in ItemDict.Values.Where(Item => Item.Status is eWorkbenchItemStatus.Streaming or eWorkbenchItemStatus.Running or eWorkbenchItemStatus.Pending).ToList())
        {
            var eStatus = State switch
            {
                eWorkbenchCommandState.Completed when Item.Kind != eWorkbenchItemKind.ToolCall => eWorkbenchItemStatus.Completed,
                eWorkbenchCommandState.Completed or eWorkbenchCommandState.Cancelled => eWorkbenchItemStatus.Cancelled,
                _ => eWorkbenchItemStatus.Failed
            };
            await ItemAsync(Item.ItemId, Item.Kind, eStatus, Item.Text, Item.Tool, Item.Approval, Item.Phase).ConfigureAwait(false);
        }
    }
}

internal sealed class CliWorkbenchTurns : IDisposable
{
    private sealed record PendingApproval(string SeatId, TaskCompletionSource<eWorkbenchApprovalDecision> Result);
    private readonly ConcurrentDictionary<string, PendingApproval> ApprovalDict = new();
    private readonly Dictionary<string, CliWorkbenchTurn> TurnDict = new(StringComparer.Ordinal);
    private readonly object Gate = new();
    private bool disposed;

    #region Turns
    public bool IsRunning(string InstanceId, string SessionId)
    {
        lock (Gate) return TurnDict.ContainsKey(MakeKey(InstanceId, SessionId));
    }

    public async Task<WorkbenchCommandReceipt> RunAsync(
        WorkbenchSeatSession Seat, WorkbenchSendRequest Request, Func<WorkbenchProviderEvent, Task> OnEvent,
        Func<CliWorkbenchTurn, Task<eWorkbenchCommandState>> Run, CancellationToken Cancellation)
    {
        string sessionId = CliWorkbenchJson.RequireSession(Seat);
        string key = MakeKey(Seat.InstanceId, sessionId);
        using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var Turn = new CliWorkbenchTurn(Request, sessionId, OnEvent, Lifetime);
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!TurnDict.TryAdd(key, Turn)) throw new InvalidOperationException("此会话已有进行中的轮次 " + sessionId);
        }
        try
        {
            eWorkbenchCommandState eState;
            string error = "";
            try
            {
                Turn.Token.ThrowIfCancellationRequested();
                eState = await Run(Turn).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Turn.Token.IsCancellationRequested) { eState = eWorkbenchCommandState.Cancelled; }
            catch (CliTurnDeliveryException Error)
            {
                eState = eWorkbenchCommandState.DeliveryUnknown;
                error = Error.Message;
            }
            catch (Exception Error)
            {
                eState = eWorkbenchCommandState.Failed;
                error = Error.Message;
            }

            string type = eState switch
            {
                eWorkbenchCommandState.Completed => WorkbenchEventTypes.TurnCompleted,
                eWorkbenchCommandState.Cancelled => WorkbenchEventTypes.TurnCancelled,
                _ => WorkbenchEventTypes.TurnFailed
            };
            var Result = new WorkbenchCommandReceipt(Request.ClientRequestId, Seat.Id, Turn.Id, eState, error, 0, DateTimeOffset.UtcNow);
            await Turn.FinishItemsAsync(eState).ConfigureAwait(false);
            await Turn.EmitAsync(type, "", new { clientRequestId = Request.ClientRequestId, state = eState, errorMessage = error, message = error }).ConfigureAwait(false);
            return Result;
        }
        finally
        {
            lock (Gate) TurnDict.Remove(key);
        }
    }

    public Task CancelAsync(WorkbenchSeatSession Seat, string? ClientRequestId, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        string key = MakeKey(Seat.InstanceId, CliWorkbenchJson.RequireSession(Seat));
        lock (Gate)
        {
            if (TurnDict.TryGetValue(key, out var Turn) && Turn.Request.SeatId == Seat.Id &&
                (ClientRequestId is null || ClientRequestId == Turn.Request.ClientRequestId)) Turn.Cancel();
        }
        return Task.CompletedTask;
    }
    #endregion

    #region Approvals
    public async Task HandleApprovalAsync(
        CliWorkbenchTurn Turn, WorkbenchApprovalDetail Approval, Func<eWorkbenchApprovalDecision, Task> Respond, CancellationToken Cancellation)
    {
        var Pending = new PendingApproval(Turn.Request.SeatId, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!ApprovalDict.TryAdd(Approval.ApprovalId, Pending)) throw new InvalidOperationException("审批 ID 重复 " + Approval.ApprovalId);
        try
        {
            await Turn.EmitAsync(WorkbenchEventTypes.ApprovalRequested, Approval.ApprovalId, Approval).ConfigureAwait(false);
            var eDecision = await Pending.Result.Task.WaitAsync(Cancellation).ConfigureAwait(false);
            await Respond(eDecision).ConfigureAwait(false);
            await Turn.EmitAsync(WorkbenchEventTypes.ApprovalResolved, Approval.ApprovalId, Approval with { Resolved = true, Decision = eDecision }).ConfigureAwait(false);
        }
        finally { ApprovalDict.TryRemove(Approval.ApprovalId, out _); }
    }

    public Task RespondAsync(WorkbenchSeatSession Seat, string ApprovalId, eWorkbenchApprovalDecision Decision, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (!ApprovalDict.TryGetValue(ApprovalId, out var Pending) || Pending.SeatId != Seat.Id || !Pending.Result.TrySetResult(Decision))
            throw new InvalidOperationException("此席位没有待处理审批 " + ApprovalId);
        return Task.CompletedTask;
    }
    #endregion

    public void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var Turn in TurnDict.Values) Turn.Cancel();
        }
    }

    private static string MakeKey(string InstanceId, string SessionId) => InstanceId + "\0" + SessionId;
}

internal static class CliWorkbenchProcess
{
    public static Task<(int ExitCode, string Error)> RunAsync(
        ProcessStartInfo Info, string Agent, string? Input, Func<string, Task> OnLine, CancellationToken Cancellation)
        => RunCoreAsync(Info, Agent, Input, async (Line, _, _) =>
        {
            await OnLine(Line).ConfigureAwait(false);
            return false;
        }, false, Cancellation);

    public static Task<(int ExitCode, string Error)> RunInteractiveAsync(
        ProcessStartInfo Info, string Agent, string Input,
        Func<string, StreamWriter, CancellationToken, Task<bool>> OnLine, CancellationToken Cancellation)
        => RunCoreAsync(Info, Agent, Input, OnLine, true, Cancellation);

    private static async Task<(int ExitCode, string Error)> RunCoreAsync(
        ProcessStartInfo Info, string Agent, string? Input, Func<string, StreamWriter, CancellationToken, Task<bool>> OnLine,
        bool Interactive, CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        JsonRpcStdioClient.ConfigureStdio(Info);
        using var Interaction = Interactive ? CancellationTokenSource.CreateLinkedTokenSource(Cancellation) : null;
        using var Child = new Process { StartInfo = Info, EnableRaisingEvents = Interactive };
        if (Interaction is not null) Child.Exited += (_, _) =>
        {
            try { Interaction.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        if (!Child.Start()) throw new IOException("无法启动 " + Agent);
        using var Job = RelayProcessJob.Attach(Child, Agent);
        using var Registration = Cancellation.Register(Job.Dispose);
        var ErrorTask = ReadErrorAsync(Child.StandardError);
        var Writer = Child.StandardInput;
        var InputTask = Interactive ? WriteInputAsync(Writer, Input!, Cancellation) : SendInputAsync(Writer, Input);
        try
        {
            if (Interactive) await InputTask.ConfigureAwait(false);
            bool inputClosed = !Interactive;
            while (await Child.StandardOutput.ReadLineAsync(Cancellation).ConfigureAwait(false) is { } Line)
            {
                if (string.IsNullOrWhiteSpace(Line)) continue;
                if (await OnLine(Line, Writer, Interaction?.Token ?? Cancellation).ConfigureAwait(false) && !inputClosed)
                {
                    Writer.Close();
                    inputClosed = true;
                }
            }
            await Child.WaitForExitAsync(Cancellation).ConfigureAwait(false);
            string error = await ErrorTask.ConfigureAwait(false);
            try { await InputTask.ConfigureAwait(false); }
            catch (IOException) when (Child.ExitCode != 0) { }
            return (Child.ExitCode, error);
        }
        catch
        {
            Job.Dispose();
            try { await Task.WhenAll(ErrorTask, InputTask).ConfigureAwait(false); }
            catch (IOException) { }
            throw;
        }
    }

    public static async Task WriteInputAsync(StreamWriter Writer, string Input, CancellationToken Cancellation)
    {
        await Writer.WriteAsync(Input.AsMemory(), Cancellation).ConfigureAwait(false);
        await Writer.FlushAsync(Cancellation).ConfigureAwait(false);
    }

    private static async Task SendInputAsync(StreamWriter Writer, string? Input)
    {
        using (Writer)
            if (Input is not null) await Writer.WriteAsync(Input).ConfigureAwait(false);
    }

    private static async Task<string> ReadErrorAsync(StreamReader Reader)
    {
        var Error = new System.Text.StringBuilder();
        var BufferList = new char[1024];
        int count;
        while ((count = await Reader.ReadAsync(BufferList.AsMemory()).ConfigureAwait(false)) > 0)
        {
            Error.Append(BufferList, 0, count);
            if (Error.Length > 4096) Error.Remove(0, Error.Length - 4096);
        }
        return Error.ToString().Trim();
    }

    public static void CheckResult(string Agent, int ExitCode, string Error, JsonElement Result)
    {
        if (ExitCode == 0 && Result.Text("subtype") == "success" && !Result.Flag("is_error")) return;
        string detail = CliWorkbenchJson.Or(Error, Result.Text("result"));
        if (detail.Length == 0)
            detail = string.Join(" ", Result.Field("errors").Elements().Select(Item => Item.Display()));
        throw new IOException(Agent + " 轮次执行失败 " + CliWorkbenchJson.Or(detail, "退出码 " + ExitCode + " " + Result.Text("subtype")));
    }
}
