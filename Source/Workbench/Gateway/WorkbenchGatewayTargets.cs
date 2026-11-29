using System.Diagnostics;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private const long TargetCacheLifetimeMs = 30_000;
    private readonly object TargetGate = new();
    private WorkbenchAgentTarget[]? CachedTargetList;
    private long targetCacheExpiresAt;
    private Task<WorkbenchAgentTarget[]>? InFlightTargetProbe;

    private WorkbenchAgentTarget? FindCachedTarget(eWorkbenchProviderKind Provider, string InstanceId)
    {
        lock (TargetGate) return CachedTargetList?.FirstOrDefault(Item => Item.Provider == Provider && Item.InstanceId == InstanceId);
    }

    private Task<WorkbenchAgentTarget[]>? ReadInFlightTargetProbe()
    {
        lock (TargetGate) return InFlightTargetProbe is { IsCompleted: false } ? InFlightTargetProbe : null;
    }

    private Task<WorkbenchAgentTarget[]> GetTargetsAsync(bool Refresh, CancellationToken Cancellation)
    {
        lock (TargetGate)
        {
            Cancellation.ThrowIfCancellationRequested();
            if (!Refresh && CachedTargetList is { } TargetList && Environment.TickCount64 < targetCacheExpiresAt)
                return Task.FromResult(TargetList);
            if (InFlightTargetProbe is not { IsCompleted: false })
            {
                var LifetimeToken = Lifetime.Token;
                InFlightTargetProbe = Task.Run(() => ProbeAndPublishTargetsAsync(LifetimeToken), LifetimeToken);
            }
            return InFlightTargetProbe.WaitAsync(Cancellation);
        }
    }

    private async Task RefreshTargetsAfterLaunchAsync(CancellationToken Cancellation)
    {
        if (ReadInFlightTargetProbe() is { } Previous)
        {
            try { await Previous.WaitAsync(Cancellation).ConfigureAwait(false); }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested && !Lifetime.IsCancellationRequested)
            {
                Trace.TraceWarning("Workbench pre-launch target probe: {0}", Error.Message);
            }
        }
        await GetTargetsAsync(true, Cancellation).ConfigureAwait(false);
    }

    private async Task<WorkbenchAgentTarget[]> ProbeAndPublishTargetsAsync(CancellationToken Cancellation)
    {
        var TargetList = await ProbeTargetsAsync(Cancellation).ConfigureAwait(false);
        Cancellation.ThrowIfCancellationRequested();
        lock (TargetGate)
        {
            CachedTargetList = TargetList;
            targetCacheExpiresAt = Environment.TickCount64 + TargetCacheLifetimeMs;
        }
        lock (SeatGate)
            PublishToPeers(PeerHashList, Encode(new { type = "targets.updated", targets = TargetList }));
        return TargetList;
    }
}
