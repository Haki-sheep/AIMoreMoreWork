namespace CodexInstanceManager;

internal static class RelayReviewPolicy
{
    internal const string CallerDirect = "caller_direct";
    internal const string CallerSubagent = "caller_subagent";
    internal const string WorkerSelf = "worker_self";

    internal static string Resolve(string? requestedMode, string? access)
    {
        if (string.IsNullOrWhiteSpace(requestedMode)) return access == "write" ? CallerSubagent : CallerDirect;
        return requestedMode is CallerDirect or CallerSubagent or WorkerSelf ? requestedMode
            : throw new InvalidOperationException("review_mode 必须为 caller_subagent、worker_self 或 caller_direct");
    }

    internal static void ValidateWorker(string mode, string workerInstanceId, int subagentMax)
    {
        if (mode == WorkerSelf && (RelaySessionIdentity.IsExternal(workerInstanceId) || subagentMax < 1))
            throw new InvalidOperationException("worker_self 需要 Codex 执行端且 worker_limits.subagent_max 至少为 1。外部叶子端或零子代理预算无法执行侧独立自审，请改用 caller_subagent 或 caller_direct");
    }

    internal static string Instruction(string mode, bool passed = false) => mode switch
    {
        CallerDirect => "调用方直接核对结果与产物 通过后 relay_accept/accept",
        CallerSubagent => "调用方开只读审核子代理 独立复核通过后 relay_accept/accept",
        WorkerSelf when passed => "review=passed 核对执行侧审核摘要后 relay_accept/accept",
        WorkerSelf => "执行侧独立自审 回报后核对审核摘要再 relay_accept/accept",
        _ => throw new InvalidOperationException("未知 review_mode " + mode)
    };
}
