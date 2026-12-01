using System.Text.Json;
using Velopack;
using Velopack.Sources;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchForm
{
    private const string UpdateFeed = "https://github.com/Haki-sheep/AIMoreMoreWork/releases/latest/download/";
    private readonly Action<Action>? RestartForUpdate;
    private readonly CancellationTokenSource UpdateLifetime = new();
    private UpdateManager? Updater;
    private UpdateInfo? PendingUpdate;
    private bool CheckingUpdate;
    private bool DownloadingUpdate;
    private object UpdateMessage = new { type = "appUpdate", phase = "unavailable" };

    private async void HandleUpdateAction(string? Action)
    {
        if (RestartForUpdate is not { } Restart) return;
        if (Action == "check") await CheckForUpdateAsync();
        else if (Action == "apply" && PendingUpdate is { } Update && Updater is { } Manager && !DownloadingUpdate)
            await ApplyUpdateAsync(Manager, Update, Restart);
    }

    private async Task CheckForUpdateAsync()
    {
        SendUpdateMessage();
        if (CheckingUpdate || DownloadingUpdate) return;
        CheckingUpdate = true;
        try
        {
            Updater ??= new UpdateManager(new SimpleWebSource(UpdateFeed));
            if (!Updater.IsInstalled) return;
            var Update = await Updater.CheckForUpdatesAsync();
            if (DownloadingUpdate || Disposing || IsDisposed) return;
            PendingUpdate = Update;
            if (Update is null) SetUpdateMessage(new { type = "appUpdate", phase = "unavailable" });
            else SetUpdateMessage(new { type = "appUpdate", phase = "available", version = Update.TargetFullRelease.Version.ToString() });
        }
        catch (Exception Error) { Program.LogError(Error); }
        finally { CheckingUpdate = false; }
    }

    private async Task ApplyUpdateAsync(UpdateManager Manager, UpdateInfo Update, Action<Action> Restart)
    {
        DownloadingUpdate = true;
        string version = Update.TargetFullRelease.Version.ToString();
        bool restarting = false;
        void ReportProgress(int Percent)
        {
            if (DownloadingUpdate && !restarting)
                SetUpdateMessage(new { type = "appUpdate", phase = "downloading", version, progress = Percent });
        }
        IProgress<int> Progress = new Progress<int>(ReportProgress);
        try
        {
            ReportProgress(0);
            await Manager.DownloadUpdatesAsync(Update, Progress.Report, UpdateLifetime.Token);
            restarting = true;
            SetUpdateMessage(new { type = "appUpdate", phase = "restarting", version });
            Restart(() => Manager.WaitExitThenApplyUpdates(Update.TargetFullRelease, restartArgs: ["--workbench"]));
        }
        catch (OperationCanceledException) when (Disposing || IsDisposed) { }
        catch (Exception Error)
        {
            Program.LogError(Error);
            SetUpdateMessage(new { type = "appUpdate", phase = "available", version, error = "更新未完成 · " + Error.Message });
        }
        finally { DownloadingUpdate = false; }
    }

    private void SetUpdateMessage(object Message)
    {
        UpdateMessage = Message;
        SendUpdateMessage();
    }

    private void SendUpdateMessage()
    {
        if (!Disposing && !IsDisposed && Browser.CoreWebView2 is { } Core)
            Core.PostWebMessageAsJson(JsonSerializer.Serialize(UpdateMessage));
    }
}
