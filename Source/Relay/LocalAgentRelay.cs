using System.Text.Json;
using CodexInstanceManager.Workbench;

namespace CodexInstanceManager;

internal sealed class LocalAgentRelay : IDisposable
{
    internal static readonly string[] Instances = [OpenCodeWorkbenchProvider.Instance, DevinWorkbenchProvider.Instance];
    private readonly OpenCodeWorkbenchProvider OpenCode = new();
    private readonly DevinWorkbenchProvider Devin = new();

    internal static bool IsWorker(string Id) => Id is OpenCodeWorkbenchProvider.Instance or DevinWorkbenchProvider.Instance;
    internal static InstanceProfile Profile(string Id) => new()
    {
        Id = Id,
        Name = Id == OpenCodeWorkbenchProvider.Instance ? "OpenCode Desktop" : "Devin Local（ACP）",
        HomePath = ""
    };

    internal static IWorkbenchProvider CreateProvider(string Id) =>
        Id == OpenCodeWorkbenchProvider.Instance ? new OpenCodeWorkbenchProvider() : new DevinWorkbenchProvider();

    internal IWorkbenchProvider Provider(string Id) => Id == OpenCodeWorkbenchProvider.Instance ? OpenCode : Devin;

    internal Task<string> OpenCodeServerIdentityAsync(CancellationToken Cancellation) => OpenCode.ServerIdentityAsync(Cancellation);

    internal static async Task<AgentHealthReport> DoctorAsync(string Id, ManagerSettings Settings, CancellationToken Cancellation)
    {
        using var provider = CreateProvider(Id);
        var target = (await provider.ProbeTargetsAsync(Settings, Cancellation)).Single();
        return new(Id, [new(target.DisplayName, target.Availability == eWorkbenchAvailability.Ready, target.StatusDetail)]);
    }

    internal async Task PrepareAsync(RelayTask Item, ManagerSettings Settings, Action Bind, CancellationToken Cancellation)
    {
        var channel = Item.Channel;
        var provider = Provider(channel.WorkerInstance.Id);
        var target = (await provider.ProbeTargetsAsync(Settings, Cancellation)).Single();
        if (target.Availability != eWorkbenchAvailability.Ready) throw new InvalidOperationException(target.StatusDetail);
        await VerifyBackendAsync(channel, Cancellation);
        if (channel.WorkerThreadId.Length != 0) return;
        var session = await provider.CreateSessionAsync(Settings, channel.WorkerInstance.Id, channel.CreateTitle,
            channel.WorkingDirectory, "", "", Cancellation);
        try
        {
            if (!ManagerPaths.Same(session.Cwd, channel.WorkingDirectory))
                throw new InvalidDataException("执行端创建的会话目录与任务不匹配");
            channel.WorkerThreadId = session.ExternalSessionId;
            channel.WorkerTitle = session.Title;
            channel.WorkerSessionCreated = true;
            Bind();
        }
        catch
        {
            await provider.ReleaseUnusedSessionAsync(Settings, channel.WorkerInstance.Id, session.ExternalSessionId);
            throw;
        }
    }

    internal async Task<RelayWorkerReport?> RunAsync(RelayTask Item, bool ObserveOnly, CancellationToken Cancellation,
        Func<string, string, RelayProgressUpdate?, Task>? Progress = null)
    {
        var channel = Item.Channel;
        await VerifyBackendAsync(channel, Cancellation);
        var provider = Provider(channel.WorkerInstance.Id);
        string reply;
        if (ObserveOnly)
        {
            if (provider is not OpenCodeWorkbenchProvider openCode) return null;
            reply = await openCode.RecoverReplyAsync(channel.WorkerThreadId, channel.WorkingDirectory, Item.Id, Cancellation);
        }
        else
        {
            var now = DateTimeOffset.UtcNow;
            var seat = new WorkbenchSeatSession(Item.Id, "", "", provider.Kind, channel.WorkerInstance.Id, channel.WorkerThreadId,
                channel.WorkerTitle, "", "", eWorkbenchSeatOwner.Relay, null, false, 0, now, now);
            var request = new WorkbenchSendRequest(seat.Id, Item.Id, RelayWorkerReport.BuildPrompt(Item, channel.WorkerInstance.Name),
                "", "", channel.WorkingDirectory);
            var text = new Dictionary<string, string>(StringComparer.Ordinal);
            var settings = new ManagerSettings();
            var projector = new NativeProgressProjector(Progress);
            WorkbenchCommandReceipt receipt;
            try
            {
                receipt = await provider.SendMessageAsync(settings, seat, request, async Event =>
                {
                    if (Event.Payload is WorkbenchTranscriptItem { Kind: eWorkbenchItemKind.AssistantMessage } part)
                        text[part.ItemId] = part.Text;
                    await projector.HandleAsync(Event).ConfigureAwait(false);
                }, Cancellation);
            }
            finally
            {
                if (channel.WorkerSessionCreated)
                    await provider.ReleaseUnusedSessionAsync(settings, channel.WorkerInstance.Id, channel.WorkerThreadId);
            }
            if (receipt.State == eWorkbenchCommandState.DeliveryUnknown) return null;
            if (receipt.State != eWorkbenchCommandState.Completed)
                return new("failed", string.IsNullOrWhiteSpace(receipt.ErrorMessage) ? "原生轮次未完成" : receipt.ErrorMessage, []);
            reply = string.Join("\n", text.Values);
        }

        try { return RelayWorkerReport.Parse(reply, channel.WorkerInstance.Name); }
        catch (InvalidDataException error) { return new("failed", error.Message, []); }
    }

    private sealed class NativeProgressProjector(Func<string, string, RelayProgressUpdate?, Task>? Progress)
    {
        private readonly List<string> DoneList = new();
        private readonly List<string> FileList = new();
        private string Now = "";
        private DateTimeOffset LastPublish = DateTimeOffset.MinValue;

        public async Task HandleAsync(WorkbenchProviderEvent Event)
        {
            if (Progress is null) return;
            string? now = null;
            bool important = false;
            if (Event.EventType == WorkbenchEventTypes.TurnStarted)
            {
                await PublishAsync("started", "原生轮次已启动", true).ConfigureAwait(false);
                return;
            }
            if (Event.Payload is not WorkbenchTranscriptItem item) return;
            if (item.Kind == eWorkbenchItemKind.ToolCall && item.Tool is { } tool)
            {
                foreach (string file in ExtractFiles(tool.InputJson)) AddUnique(FileList, file, 8);
                string label = string.IsNullOrWhiteSpace(item.Text) ? tool.Name : item.Text;
                switch (item.Status)
                {
                    case eWorkbenchItemStatus.Running:
                    case eWorkbenchItemStatus.Streaming:
                    case eWorkbenchItemStatus.Pending:
                        now = "正在运行 " + Shorten(label, 100);
                        break;
                    case eWorkbenchItemStatus.Completed:
                        AddUnique(DoneList, Shorten(label, 100), 8);
                        now = "已完成 " + Shorten(label, 100);
                        important = true;
                        break;
                    case eWorkbenchItemStatus.Failed:
                        now = "工具失败 " + Shorten(label, 100);
                        important = true;
                        break;
                    case eWorkbenchItemStatus.Cancelled:
                        now = "工具已取消 " + Shorten(label, 100);
                        important = true;
                        break;
                }
            }
            else if (item.Kind == eWorkbenchItemKind.AssistantMessage && item.Text.Length != 0 && Now.Length == 0)
                now = "正在生成回复";
            if (now is not null) await PublishAsync("progress", now, important).ConfigureAwait(false);
        }

        private async Task PublishAsync(string stage, string now, bool important)
        {
            if (Progress is null) return;
            now = Shorten(now, RelayLimits.MaxEventLength);
            if (now == Now && stage != "started") return;
            var at = DateTimeOffset.UtcNow;
            if (!important && at - LastPublish < TimeSpan.FromMilliseconds(1200)) return;
            Now = now;
            LastPublish = at;
            try
            {
                await Progress(stage, now, new RelayProgressUpdate(now, DoneList.ToList(), [], FileList.ToList())).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or OperationCanceledException or IOException)
            {
                // 原生观察不能因进度投影失败而中断；最终回报仍是任务事实来源。
            }
        }

        private static void AddUnique(List<string> list, string value, int maximum)
        {
            value = Shorten(value.Trim(), RelayLimits.MaxEventLength);
            if (value.Length == 0 || list.Contains(value, StringComparer.Ordinal)) return;
            if (list.Count >= maximum) list.RemoveAt(0);
            list.Add(value);
        }

        private static IEnumerable<string> ExtractFiles(string inputJson)
        {
            if (string.IsNullOrWhiteSpace(inputJson) || inputJson.Length > 20000) yield break;
            JsonDocument document;
            try { document = JsonDocument.Parse(inputJson); }
            catch (JsonException) { yield break; }
            using (document)
                foreach (string file in ExtractFiles(document.RootElement).Take(8)) yield return file;
        }

        private static IEnumerable<string> ExtractFiles(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    string name = property.Name;
                    if ((name.Contains("path", StringComparison.OrdinalIgnoreCase) || name.Contains("file", StringComparison.OrdinalIgnoreCase)) &&
                        property.Value.ValueKind == JsonValueKind.String)
                    {
                        string text = property.Value.GetString() ?? "";
                        if (text.Length is > 0 and <= 512) yield return text;
                    }
                    foreach (string child in ExtractFiles(property.Value)) yield return child;
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var child in value.EnumerateArray()) foreach (string file in ExtractFiles(child)) yield return file;
        }

        private static string Shorten(string value, int maximum) => value.Length <= maximum ? value : value[..Math.Max(0, maximum - 1)] + "…";
    }

    private async Task VerifyBackendAsync(RelayChannel Channel, CancellationToken Cancellation)
    {
        if (Channel.WorkerInstance.Id == OpenCodeWorkbenchProvider.Instance &&
            Channel.LocalAgentServer != await OpenCode.ServerIdentityAsync(Cancellation))
            throw new InvalidOperationException("OpenCode 服务地址与任务保存的地址不同");
    }

    public void Dispose()
    {
        OpenCode.Dispose();
        Devin.Dispose();
    }
}
