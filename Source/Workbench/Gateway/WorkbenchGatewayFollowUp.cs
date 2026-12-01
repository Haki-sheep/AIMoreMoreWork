using System.Diagnostics;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private async Task<WorkbenchSeatSession> TryMaterializeSeatAsync(IWorkbenchProvider Provider, WorkbenchSeatSession Seat,
        WorkbenchWorkspace Workspace, CancellationToken Cancellation)
    {
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            string Cwd = Seat.WorkingDirectory ?? Workspace.RootPath;
            var Session = await Provider.MaterializeSessionAsync(LoadSettings(), Seat.InstanceId, Seat.Title, Cwd,
                Seat.Model, Seat.Thinking, Deadline.Token).ConfigureAwait(false);
            if (Session is null) return Seat;
            CheckSessionCwd(Session, Cwd, RequireKnown: true);
            return Seat with { ExternalSessionId = Session.ExternalSessionId };
        }
        catch (Exception Error) when (!Cancellation.IsCancellationRequested)
        {
            Trace.TraceWarning("Workbench empty session {0}/{1}: {2}", Seat.Provider, Seat.InstanceId, Error.Message);
            return Seat;
        }
    }

    private async Task<MessageResponse> SteerTurnAsync(string SeatId, JsonElement Body, CancellationToken Cancellation)
    {
        string requestId = RequiredText(Body, "clientRequestId");
        if (requestId.Length > 256) throw BadRequest("clientRequestId 超过 256 字符");
        string? expectedTurnId = OptionalText(Body, "expectedTurnId");
        if (expectedTurnId is not null && (string.IsNullOrWhiteSpace(expectedTurnId) || expectedTurnId.Length > 256))
            throw BadRequest("expectedTurnId 须为 1 至 256 字符");
        string prompt = OptionalText(Body, "prompt") ?? "";
        var AttachmentIdList = ReadAttachmentIds(Body);
        if (AttachmentIdList.Count == 0 && string.IsNullOrWhiteSpace(prompt)) throw BadRequest("请输入消息或添加图片");
        WorkbenchSeatSession Seat;
        ActiveTurn Turn;
        string turnId;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            RequireNoDeliveryUnknown(Seat, Seat.ExternalSessionId);
            if (expectedTurnId is not null && TurnDict.GetValueOrDefault(SeatId)?.NativeTurnId is { } CurrentTurnId && CurrentTurnId != expectedTurnId)
                throw SteerTurnMismatch();
            if (Store.FindReceipt(SeatId, requestId) is { } Previous) return new(Previous, WithActiveTurn(Seat));
            Turn = RequireSteerableTurn(Seat, expectedTurnId);
            turnId = Turn.NativeTurnId!;
        }

        var Target = await FindTargetAsync(Seat.Provider, Seat.InstanceId, Cancellation).ConfigureAwait(false);
        if (Target?.Capabilities.SupportsSteer != true)
            throw new ApiError(409, "steer_not_supported", "当前客户端不支持运行中引导，请排队发送");
        if (AttachmentIdList.Count != 0 && !Target.Capabilities.SupportsImages)
            throw new ApiError(400, "images_not_supported", "此目标不支持发送图片");
        var Request = Turn.Request with
        {
            ClientRequestId = requestId,
            Prompt = prompt,
            Attachments = ResolveAttachments(SeatId, AttachmentIdList)
        };
        var Provider = RequireProvider(Seat.Provider);
        var Settings = LoadSettings();
        if (Request.Attachments.Count != 0 &&
            await Provider.ValidateAttachmentsAsync(Settings, Seat, Request, Cancellation).ConfigureAwait(false) is { } Validation)
            throw new ApiError(400, Validation.Code, Validation.Message);

        var Finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            RequireNoDeliveryUnknown(Seat, Seat.ExternalSessionId);
            if (TurnDict.GetValueOrDefault(SeatId) != Turn || Turn.NativeTurnId != turnId) throw SteerTurnMismatch();
            if (Store.FindReceipt(SeatId, requestId) is { } Previous) return new(Previous, WithActiveTurn(Seat));
            RequireSteerableTurn(Seat, turnId);
            var Group = RequireGroup(Seat.GroupId);
            if (Group.Archived) throw Conflict("此会话组已归档");
            if (Group.FormationRunId is { } RunId) RequireWritableFormation(ReadFormationRun(RunId));
            if (Turn.Steering is not null) throw new ApiError(409, "steer_in_progress", "此席位正在发送另一条引导");
            Cancellation.ThrowIfCancellationRequested();
            SaveSteerResult(SeatId, Request, turnId, eWorkbenchCommandState.Accepted, "");
            Turn.Steering = Finished;
        }

        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await Provider.SteerAsync(Settings, Seat, turnId, Request, Deadline.Token).ConfigureAwait(false);
            lock (SeatGate)
                return SaveSteerResult(SeatId, Request, turnId, eWorkbenchCommandState.Completed, "");
        }
        catch (WorkbenchSteerTurnEndedException)
        {
            lock (SeatGate)
                SaveSteerResult(SeatId, Request, turnId, eWorkbenchCommandState.Failed, "引导未发送，原轮次已结束");
            throw SteerTurnMismatch();
        }
        catch (CliRpcException Error)
        {
            lock (SeatGate)
                SaveSteerResult(SeatId, Request, turnId, eWorkbenchCommandState.Failed, Error.Message);
            throw new ApiError(409, "steer_rejected", Error.Message);
        }
        catch (Exception Error)
        {
            Trace.TraceWarning("Workbench steer {0}/{1}: {2}", SeatId, turnId, Error.Message);
            const string unknown = "无法确认引导是否送达，请核对原生会话后再发送";
            lock (SeatGate)
                SaveSteerResult(SeatId, Request, turnId, eWorkbenchCommandState.DeliveryUnknown, unknown);
            throw new ApiError(502, "steer_delivery_unknown", unknown);
        }
        finally
        {
            lock (SeatGate) Turn.Steering = null;
            Finished.TrySetResult();
        }
    }

    private WorkbenchSeatSession WithActiveTurn(WorkbenchSeatSession Seat) =>
        Seat with { ActiveTurnId = Seat.Running && TurnDict.TryGetValue(Seat.Id, out var Turn) ? ReadSteerableTurnId(Turn) : null };

    private static string? ReadSteerableTurnId(ActiveTurn Turn) =>
        Turn.DispatchStarted && !Turn.Finishing && Turn.TerminalState is null && !Turn.UserCancellationRequested ? Turn.NativeTurnId : null;

    private ActiveTurn RequireSteerableTurn(WorkbenchSeatSession Seat, string? ExpectedTurnId)
    {
        if (!TurnDict.TryGetValue(Seat.Id, out var Turn))
            throw Seat.Running ? SteerTurnNotReady() : new ApiError(409, "seat_not_running", "席位当前空闲，请正常发送");
        if (ExpectedTurnId is not null && Turn.NativeTurnId is { } NativeTurnId && NativeTurnId != ExpectedTurnId)
            throw SteerTurnMismatch();
        if (ReadSteerableTurnId(Turn) is null) throw SteerTurnNotReady();
        return Turn;
    }

    private static ApiError SteerTurnMismatch() => new(409, "steer_turn_mismatch", "目标轮次已变化，请刷新当前轮次");
    private static ApiError SteerTurnNotReady() => new(409, "steer_turn_not_ready", "当前轮次正在启动或收尾，请等待轮次状态更新");

    private MessageResponse SaveSteerResult(string SeatId, WorkbenchSendRequest Request, string TurnId, eWorkbenchCommandState State, string Error)
    {
        var EventList = new List<WorkbenchEventEnvelope>();
        var Result = Atomic(() =>
        {
            if (State == eWorkbenchCommandState.Completed)
                RecordItem(new("user:" + Request.ClientRequestId, SeatId, TurnId, eWorkbenchItemKind.UserMessage,
                    eWorkbenchItemStatus.Completed, Request.Prompt, null, null, 0, DateTimeOffset.UtcNow,
                    Request.Attachments.Count == 0 ? null : Request.Attachments.Select(Item => Item.ToWire()).ToList()),
                    WorkbenchEventTypes.ItemUpsert, EventList);
            var Receipt = RecordReceipt(SeatId, Request.ClientRequestId, TurnId, State, Error, EventList);
            return new MessageResponse(Receipt, WithActiveTurn(RequireSeat(SeatId)));
        });
        PublishEvents(EventList);
        return Result;
    }
}
