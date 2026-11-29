using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexInstanceManager;

public sealed class RelayRequestException : InvalidOperationException
{
    public const string ResponseTooLarge = "response_too_large";
    internal const string DeliveryUncertain = "delivery_uncertain";
    internal const string DependencyUnavailable = "dependency_unavailable";
    internal const string ManagerUnavailable = "manager_unavailable";
    internal const string InvalidRequest = "invalid_request";
    internal const string QueryFailed = "query_failed";
    internal const string Rejected = "rejected";
    public string Kind { get; }
    public RelayRequestException(string Kind, string Message) : base(Message) => this.Kind = Kind;

    public object ErrorPayload() => new
    {
        error = Message, error_kind = Kind,
        operation_completed = Kind switch { ResponseTooLarge => true, ManagerUnavailable or InvalidRequest => false, _ => (bool?)null }
    };

    internal static bool IsQuery(string Command) => Command is "agent_instances" or "agent_projects" or "agent_sessions" or
        "agent_task" or "agent_tree" or "agent_inbox" or "agent_doctor" or "dsh_reply" or "relay_channel" or "agent_ping";

    internal static bool UsesRequestId(string Command) => Command is "agent_start" or "relay_dispatch" or "dsh_create" or "dsh_send";
}

public static class RelayOutbox
{
    public static string Root => Path.Combine(RelayLimits.Root, "outbox");

    public static async Task<JsonElement> DeliverAsync(RelayRequest Request, CancellationToken Cancellation, string? PipeName = null, string? DirectoryPath = null)
    {
        var Pending = SavePending(Request, DirectoryPath ?? Root);
        try
        {
            var Result = await RelayHost.RequestAsync(Request, Cancellation, PipeName);
            Pending.Acknowledge();
            return Result;
        }
        catch (RelayRequestException Error) when (Error.Kind == RelayRequestException.Rejected)
        {
            string? Retained = Pending.Reject();
            if (Retained is null) throw;
            throw new RelayRequestException(Error.Kind, Error.Message + " 原回报已保留供核对 " + Retained);
        }
        catch (RelayRequestException Error) when (Error.Kind == RelayRequestException.ResponseTooLarge)
        {
            Pending.Acknowledge();
            throw;
        }
        catch (Exception Error) when (Error is IOException or TimeoutException or OperationCanceledException or RelayRequestException)
        {
            throw new IOException("回报未确认 本地发件箱会自动补录 " + Pending.PathValue + " 原因 " + Error.Message, Error);
        }
    }

    public static async Task<(int Recovered, int Failed)> ReplayOnceAsync(RelayCoordinator Coordinator, CancellationToken Cancellation, string? DirectoryPath = null, bool WaitForNotification = true)
    {
        string Folder = DirectoryPath ?? Root;
        if (!Directory.Exists(Folder)) return (0, 0);
        int Recovered = 0;
        int Failed = 0;
        foreach (string PathValue in Directory.GetFiles(Folder, "*.pending.json"))
        {
            Cancellation.ThrowIfCancellationRequested();
            PendingReport? Pending = null;
            try
            {
                Pending = WithFileLock(PathValue, () =>
                {
                    if (new FileInfo(PathValue).Length > RelayLimits.MaxFrameBytes)
                    {
                        PreserveRejected(PathValue);
                        throw new InvalidDataException("发件箱文件超过限制 " + PathValue);
                    }
                    return new PendingReport(PathValue, File.ReadAllBytes(PathValue));
                });
                var Request = JsonSerializer.Deserialize<RelayRequest>(Pending.ContentList) ?? throw new InvalidDataException("发件箱请求为空 " + PathValue);
                var Arguments = Request.Arguments;
                await Coordinator.ReportAsync(Request.InstanceId, Request.ThreadId, Arguments.GetProperty("task_id").GetString()!, Arguments.GetProperty("outcome").GetString()!, Arguments.GetProperty("summary").GetString()!, Arguments.GetProperty("artifacts").EnumerateArray().Select(Item => Item.GetString()!).ToList(), WaitForNotification, RelayWorkerReport.ReadReview(Arguments));
                Pending.Acknowledge();
                Recovered++;
            }
            catch (FileNotFoundException) when (!File.Exists(PathValue)) { }
            catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { throw; }
            catch (Exception Error) when (Error is IOException or InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException)
            {
                Program.LogError(Error);
                if (Error is not IOException) Pending?.Reject();
                Failed++;
            }
        }
        return (Recovered, Failed);
    }

    private static string PreserveRejected(string PathValue)
    {
        string Retained = PathValue + "." + Guid.NewGuid().ToString("N") + ".rejected";
        File.Move(PathValue, Retained);
        return Retained;
    }

    internal sealed record PendingReport(string PathValue, byte[] ContentList)
    {
        internal void Acknowledge() => Finish(false);

        internal string? Reject() => Finish(true);

        private string? Finish(bool rejected) => WithFileLock<string?>(PathValue, () =>
        {
            var Info = new FileInfo(PathValue);
            if (!Info.Exists || Info.Length != ContentList.Length || !File.ReadAllBytes(PathValue).AsSpan().SequenceEqual(ContentList)) return null;
            if (rejected) return PreserveRejected(PathValue);
            File.Delete(PathValue);
            return null;
        });
    }

    private static T WithFileLock<T>(string PathValue, Func<T> Operation)
    {
        using var Gate = new Mutex(false, "Local\\AIMoreMoreWork-Outbox-" + Path.GetFileName(PathValue));
        try { Gate.WaitOne(); }
        catch (AbandonedMutexException) { /* 前一进程退出后当前线程已持有锁 */ }
        try { return Operation(); }
        finally { Gate.ReleaseMutex(); }
    }

    public static string Save(RelayRequest Request, string DirectoryPath) => SavePending(Request, DirectoryPath).PathValue;

    internal static PendingReport SavePending(RelayRequest Request, string DirectoryPath)
    {
        var Arguments = Request.Arguments;
        string TaskId = Arguments.GetProperty("task_id").GetString()!;
        string Outcome = Arguments.GetProperty("outcome").GetString()!;
        string Summary = Arguments.GetProperty("summary").GetString()!;
        var ArtifactList = Arguments.GetProperty("artifacts").EnumerateArray().Select(Item => Item.GetString()!).ToList();
        if (string.IsNullOrWhiteSpace(TaskId) || TaskId.Length > 128 || Outcome is not ("completed" or "needs_decision" or "failed") || string.IsNullOrWhiteSpace(Summary) || Summary.Length > RelayLimits.MaxTextLength || ArtifactList.Count > 20 || ArtifactList.Any(PathValue => string.IsNullOrWhiteSpace(PathValue) || PathValue.Length > 1024 || !Path.IsPathFullyQualified(PathValue))) throw new InvalidDataException("回报参数不符合联调契约");
        var Report = new RelayWorkerReport(Outcome, Summary, ArtifactList) { Review = RelayWorkerReport.ReadReview(Arguments) };
        var Canonical = Request with { Arguments = Report.ToArguments(TaskId) };
        byte[] ContentList = JsonSerializer.SerializeToUtf8Bytes(Canonical);
        if (ContentList.Length > RelayLimits.MaxFrameBytes) throw new InvalidDataException("回报超过发件箱限制");
        Directory.CreateDirectory(DirectoryPath);
        string PathValue = PendingPath(Request.InstanceId, Request.ThreadId, TaskId, DirectoryPath);
        return WithFileLock(PathValue, () =>
        {
            if (File.Exists(PathValue))
            {
                if (new FileInfo(PathValue).Length > RelayLimits.MaxFrameBytes) throw new InvalidDataException("已有回报超过发件箱限制");
                if (!File.ReadAllBytes(PathValue).AsSpan().SequenceEqual(ContentList)) throw new InvalidOperationException("该任务有尚未确认的回报 禁止替换已保存内容 " + PathValue);
            }
            else
            {
                string Temporary = PathValue + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(Temporary, ContentList);
                    File.Move(Temporary, PathValue);
                }
                finally { if (File.Exists(Temporary)) File.Delete(Temporary); }
            }
            return new PendingReport(PathValue, ContentList);
        });
    }

    internal static string PendingPath(string InstanceId, string ThreadId, string TaskId, string DirectoryPath)
    {
        string Key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(InstanceId + "/" + ThreadId + "/" + TaskId)));
        return Path.Combine(DirectoryPath, Key + ".pending.json");
    }
}
