using System.Collections.Concurrent;

namespace CodexInstanceManager;

public sealed partial class RelayCoordinator
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> LocalObservations = new(StringComparer.Ordinal);

    private void LaunchLocalAgent(RelayTask Item, bool ObserveOnly = false)
    {
        var observation = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        if (!LocalObservations.TryAdd(Item.Id, observation))
        {
            observation.Dispose();
            throw new InvalidOperationException("原生任务轮次已有观察者");
        }
        _ = ObserveLocalAgentAsync(Item, ObserveOnly, observation);
    }

    private void StopLocalAgent(string TaskId)
    {
        if (!LocalObservations.TryGetValue(TaskId, out var observation)) return;
        try { observation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task ObserveLocalAgentAsync(RelayTask Item, bool ObserveOnly, CancellationTokenSource Observation)
    {
        try
        {
            if (ObserveOnly) Observation.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await LocalAgents!.RunAsync(Item, ObserveOnly, Observation.Token,
                ObserveOnly ? null : (stage, message, update) => ProgressAsync(Item.Channel.WorkerInstance.Id, Item.Channel.WorkerThreadId, Item.Id, stage, message, update)).ConfigureAwait(false);
            if (result is null)
            {
                await MarkLocalAgentUnknownAsync(Item.Id, "已经尝试投递，原生轮次结果待核对");
                return;
            }
            Observation.Token.ThrowIfCancellationRequested();
            await ReportAsync(Item.Channel.WorkerInstance.Id, Item.Channel.WorkerThreadId, Item.Id,
                result.Outcome, result.Summary, result.Artifacts, WaitForNotification: false, Review: result.Review);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            await MarkLocalAgentUnknownAsync(Item.Id,
                error is OperationCanceledException ? "未观察到原生轮次终态" : error.Message);
        }
        finally
        {
            LocalObservations.TryRemove(Item.Id, out _);
            Observation.Dispose();
        }
    }

    private async Task MarkLocalAgentUnknownAsync(string TaskId, string Detail)
    {
        if (Lifetime.IsCancellationRequested) return;
        try
        {
            await Gate.WaitAsync(Lifetime.Token);
            try
            {
                var item = Store.Get(TaskId);
                if (item.State != eRelayState.Running) return;
                StopDeadline(TaskId);
                Change(item, eRelayState.Interrupted, "原生轮次结果待核对 · " + Detail);
            }
            finally { Gate.Release(); }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
    }
}
