using System.Text.Json;

namespace CodexInstanceManager;

public sealed record RelayProgressUpdate(string Now, List<string> DoneList, List<string> LeftList, List<string> FileList)
{
    public static RelayProgressUpdate? Read(JsonElement Data)
    {
        if (Data.ValueKind != JsonValueKind.Object ||
            !(Data.TryGetProperty("now", out _) || Data.TryGetProperty("done", out _) ||
              Data.TryGetProperty("left", out _) || Data.TryGetProperty("files", out _))) return null;
        string now = "";
        if (Data.TryGetProperty("now", out var Current))
        {
            if (Current.ValueKind != JsonValueKind.String) throw new InvalidDataException("now 必须是字符串");
            now = Current.GetString()!;
        }
        return new(now, ReadList(Data, "done"), ReadList(Data, "left"), ReadList(Data, "files"));
    }

    internal static RelayProgressUpdate? ReadMessage(string Message)
    {
        if (!Message.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        JsonDocument Document;
        try { Document = JsonDocument.Parse(Message); }
        catch (JsonException) { return null; }
        using (Document) return Read(Document.RootElement);
    }

    private static List<string> ReadList(JsonElement Data, string Key)
    {
        var ResultList = new List<string>();
        if (!Data.TryGetProperty(Key, out var Value)) return ResultList;
        if (Value.ValueKind != JsonValueKind.Array) throw new InvalidDataException(Key + " 必须是字符串数组");
        foreach (var Entry in Value.EnumerateArray())
        {
            if (Entry.ValueKind != JsonValueKind.String) throw new InvalidDataException(Key + " 必须是字符串数组");
            ResultList.Add(Entry.GetString()!);
        }
        return ResultList;
    }
}

public sealed partial class RelayCoordinator
{
    public async Task<RelayTask> ProgressAsync(string InstanceId, string ThreadId, string TaskId, string Stage, string Message, RelayProgressUpdate? Progress = null)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var Item = Store.Get(TaskId);
            RequireCaller(Item.Channel.WorkerInstance.Id, Item.Channel.WorkerThreadId, InstanceId, ThreadId);
            if (Item.State != eRelayState.Running) throw new InvalidOperationException("任务当前不接受进度 " + RelayLimits.StateText(Item.State));
            if (Stage is not ("started" or "progress" or "blocked")) throw new InvalidOperationException("进度阶段必须为 started progress 或 blocked");
            ArgumentNullException.ThrowIfNull(Message);
            if (Progress is null && RelayProgressUpdate.ReadMessage(Message) is { } Embedded)
            {
                Progress = Embedded;
                Message = "";
            }
            string now = Progress?.Now ?? "";
            var DoneList = Progress?.DoneList ?? new();
            var LeftList = Progress?.LeftList ?? new();
            var FileList = Progress?.FileList ?? new();
            var EntryList = DoneList.Concat(LeftList).Concat(FileList).ToList();
            if (now.Length != 0) ValidateText(now, "进度 now", RelayLimits.MaxEventLength);
            foreach (string entry in EntryList) ValidateText(entry, "进度条目", RelayLimits.MaxEventLength);
            if ((long)now.Length + EntryList.Sum(entry => (long)entry.Length) > RelayLimits.MaxEventLength)
                throw new InvalidOperationException("结构化进度长度不得超过 " + RelayLimits.MaxEventLength);
            if (Message.Length == 0) Message = now;
            if (Message.Length != 0 || EntryList.Count == 0) ValidateText(Message, "进度摘要", RelayLimits.MaxEventLength);
            if (Item.ProgressStage == Stage && Item.ProgressMessage == Message && Item.ProgressNow == now &&
                Item.ProgressDoneList.SequenceEqual(DoneList) && Item.ProgressLeftList.SequenceEqual(LeftList) &&
                Item.ProgressFileList.SequenceEqual(FileList)) return Item;
            Item.ProgressStage = Stage;
            Item.ProgressMessage = Message;
            Item.ProgressNow = now;
            Item.ProgressDoneList = DoneList;
            Item.ProgressLeftList = LeftList;
            Item.ProgressFileList = FileList;
            Item.ProgressAt = DateTimeOffset.UtcNow;
            Change(Item, Item.State, "执行方进度 " + Stage + (Message.Length == 0 ? "" : " " + Message),
                NativeSessionConfirmed: Stage == "started" && Item.Channel.WorkerInstance.Id == ClaudeRelayRunner.InstanceId);
            return Item;
        }
        finally { Gate.Release(); }
    }

    public async Task<RelayTask> ReconcileAsync(string InstanceId, string ThreadId, string TaskId, string WorkerThreadId, string WorkerTitle)
    {
        await Gate.WaitAsync(Lifetime.Token);
        try
        {
            var Item = Store.Get(TaskId);
            RequireCaller(Item.Channel.MainInstance.Id, Item.Channel.MainThreadId, InstanceId, ThreadId);
            if (Item.State != eRelayState.DispatchUncertain) throw new InvalidOperationException("仅派发待核对任务可确认已开始");
            ValidateText(WorkerThreadId, "执行会话 ID", 128);
            if (Item.Channel.WorkerThreadId.Length != 0 && Item.Channel.WorkerThreadId != WorkerThreadId) throw new InvalidOperationException("已有执行会话不能改派到其他会话");
            if (Store.Reservations().Any(Slot => Slot.Id != Item.Id && Slot.WorkerInstanceId == Item.Channel.WorkerInstance.Id && (Slot.WorkerThreadId.Length == 0 || Slot.WorkerThreadId == WorkerThreadId))) throw new InvalidOperationException("此执行会话已被其他任务占用");
            RequireAcyclic(Store.BlockingSlots(), InstanceId, ThreadId, Item.Channel.WorkerInstance.Id, WorkerThreadId);
            lock (Workbench.WorkbenchLeaseRegistry.ReservationGate)
            {
                RequireNativeSessionWritable(Item.Channel.WorkerInstance.Id, WorkerThreadId);
                Item.Channel.WorkerThreadId = WorkerThreadId;
                Item.Channel.WorkerTitle = WorkerTitle;
                Item.Channel.PreExistingWorkerThreadIdList = null;
                Item.DeadlineAt = Item.Channel.TimeoutMinutes == 0 ? null : DateTimeOffset.UtcNow.AddMinutes(Item.Channel.TimeoutMinutes);
                Change(Item, eRelayState.Running, "用户核对执行会话已开始 已恢复结果接收 未重复发送任务", NativeSessionConfirmed: true);
            }
            ArmDeadline(Item);
            _ = WatchWorkerAsync(Item);
            return Item;
        }
        finally { Gate.Release(); }
    }
}
