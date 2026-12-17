using System.IO;
using System.Text.Json;
using System.Windows;

namespace MCCTheaterCapture;

internal sealed partial class ViewerWindow
{
    private readonly CancellationTokenSource updateCancellation = new();
    private AppUpdater? updater;
    private bool restartForUpdate, windowsEnding;

    private bool JobRunning => HighlightRunning || batchRecording?.IsRunning == true || backgroundRecording?.IsRunning == true || IsRecordingActive;

    private object UpdateState()
    {
        var status = updater?.Status ?? new UpdateStatus(UpdatePhase.Idle);
        return new { phase = status.Phase.ToString().ToLowerInvariant(), status.Version, status.Percent, status.Message };
    }

    private void StartUpdater()
    {
        updater = AppUpdater.Create(args, () => JobRunning);
        if (updater == null) return;
        Application.Current.SessionEnding += (_, _) => windowsEnding = true;
        updater.Changed += _ => Dispatcher.BeginInvoke(PublishUpdate);
        updater.Log += message => Dispatcher.BeginInvoke(() => Record("update", new { message }));
        _ = Task.Run(() => updater.Run(updateCancellation.Token));
#if SINGLE_FILE_BUILD
        _ = Task.Run(() => AppUpdater.DeleteOldExtractions(AppContext.BaseDirectory));
#endif
    }

    private void PublishUpdate()
    {
#if !NATIVE_UI_BETA
        if (!closing && ready) browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "update-status", data = UpdateState() }, Json));
#endif
    }

    private void RestartForUpdate()
    {
        if (updater?.Status.Phase != UpdatePhase.Ready) throw new IOException("The update is not ready yet.");
        if (JobRunning) throw new IOException("Finish or stop the current job before restarting to update.");
        if (UpdateInstaller.OtherCopyRunning(updater.Paths.Executable)) throw new IOException("Close the other copy of MCC Theater Capture before updating.");
        restartForUpdate = true;
        Dispatcher.BeginInvoke(new Action(Close));
    }

    /// <summary>Runs after the window has closed and every job has stopped.</summary>
    internal void InstallUpdate()
    {
        if (updater?.Status is not { Phase: UpdatePhase.Ready } status || windowsEnding) return;
        // After a failed attempt, wait for the user to ask again. Never replace files under another open copy.
        if (!restartForUpdate && (status.Message.Length > 0 || UpdateInstaller.OtherCopyRunning(updater.Paths.Executable))) return;
        try { UpdateInstaller.Begin(updater, restartForUpdate, args); }
        catch (Exception error)
        {
            Record("update-install-error", new { error.Message });
            if (restartForUpdate)
                MessageBox.Show("The update could not be installed, so your current version was kept.\n\n" + error.Message, "MCC Theater Capture", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
