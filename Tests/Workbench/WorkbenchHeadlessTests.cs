using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static class WorkbenchHeadlessTests
{
    public static async Task RunAsync(string root, bool useDsh)
    {
        using IWorkbenchProvider Provider = useDsh ? new DshWorkbenchProvider() : new AntigravityWorkbenchProvider();
        string instance = useDsh ? "dsh" : "antigravity";
        string app = useDsh ? "DeepSeek Harness" : "Antigravity";
        RequireNoWindow(app);
        var Settings = new ManagerSettings();
        using var Deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var Target = (await Provider.ProbeTargetsAsync(Settings, Deadline.Token)).Single();
        if (Target.Availability != eWorkbenchAvailability.Ready) throw new InvalidOperationException(Target.StatusDetail);
        if (!useDsh && !Target.StatusDetail.Contains("CLI")) throw new InvalidOperationException("反重力桌面后台仍在运行");
        string cwd = root;
        if (useDsh)
        {
            using var Client = await DshDesktopClient.ConnectAsync(Settings.Dsh, Deadline.Token);
            cwd = Client.Workspaces().First(Workspace => Workspace.Path.Length != 0 && Directory.Exists(Workspace.Path)).Path;
        }
        string title = "请只回复 MIEDECK_FIRST_" + Guid.NewGuid().ToString("N")[..8] + "，不调用工具";
        var Session = await Provider.CreateSessionAsync(Settings, instance, title, cwd, "", "", Deadline.Token);
        var Now = DateTimeOffset.UtcNow;
        var Seat = new WorkbenchSeatSession("live-seat", "live-group", "live-workspace", Provider.Kind, instance, Session.ExternalSessionId,
            title, "", "", eWorkbenchSeatOwner.Workbench, null, false, 0, Now, Now);
        Console.WriteLine($"{instance} backend={Target.StatusDetail} created={Session.ExternalSessionId}");
        foreach (string prompt in new[] { title, "只回复 MIEDECK_OK，不调用工具" })
        {
            var Request = new WorkbenchSendRequest(Seat.Id, Guid.NewGuid().ToString("D"), prompt, "", "", cwd);
            var Receipt = await Provider.SendMessageAsync(Settings, Seat, Request, async Event =>
            {
                if (Event.EventType == WorkbenchEventTypes.TurnStarted) Console.WriteLine(instance + " turn started");
                if (Event.EventType == WorkbenchEventTypes.ApprovalRequested && Event.Payload is WorkbenchApprovalDetail Approval)
                    await Provider.RespondApprovalAsync(Settings, Seat, Approval.ApprovalId, eWorkbenchApprovalDecision.Reject, Deadline.Token);
            }, Deadline.Token);
            if (Receipt.State != eWorkbenchCommandState.Completed) throw new InvalidOperationException(Receipt.State + " " + Receipt.ErrorMessage);
            Console.WriteLine($"{instance} completed request={Request.ClientRequestId}");
        }
        var HistoryList = await Provider.LoadHistoryAsync(Settings, Seat, Deadline.Token);
        if (!HistoryList.Any(Item => Item.Kind == eWorkbenchItemKind.UserMessage && Item.Text == title) ||
            !HistoryList.Any(Item => Item.Kind == eWorkbenchItemKind.AssistantMessage && Item.Text.Contains("MIEDECK_OK")))
            throw new InvalidDataException($"{instance} 历史未包含首条标题与第二轮回复");
        RequireNoWindow(app);
        Console.WriteLine($"PASS {instance} headless new/title/resume/history on {Session.ExternalSessionId}; visible windows=0");
    }

    private static void RequireNoWindow(string app)
    {
        foreach (var Process in System.Diagnostics.Process.GetProcessesByName(app))
            using (Process)
                if (Process.MainWindowHandle != IntPtr.Zero) throw new InvalidOperationException("请先退出桌面 App " + app);
    }
}
