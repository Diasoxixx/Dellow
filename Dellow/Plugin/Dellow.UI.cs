using Dellow.Services.ModelViewer;
using Dellow.UI.Windows;

namespace Dellow;

public sealed partial class Dellow
{
    private void OnCommand(string command, string args)
    {
        var text = args.Trim();
        args = text.ToLowerInvariant();

        if (args == "config")
        {
            ConfigWindow.IsOpen = true;
            return;
        }

        if (args == "shortcuts")
        {
            ShortcutWindow.Toggle();
            return;
        }

        if (args == "selftest")
        {
            StartSelfTest();
            return;
        }

        if (args == "selftest stop")
        {
            StopSelfTest();
            return;
        }

        if (args.Length == 0)
            ToggleMainUI();
        else if (!MainWindow.RunCommand(text))
            Notify.Error($"Dellow does not know \"{text}\". It knows:\n{MainWindow.CommandHelp}");
    }

    private void DrawUI()
    {
        // The plugin can close between two frames. A look for a job would be put on again after everything was taken off.
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return;

        // The last frame is on the screen by now.
        ShownPicture.ReleaseOld();
        while (_mainThreadActions.TryDequeue(out var action))
        {
            try
            {
                action.Invoke();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"A queued UI action failed: {ex}");
            }
        }

        ActiveSnapshotManager.RestoreAfterReload();
        ConfigWindow.RunAutomaticBackupIfDue();
        MainWindow.UpdateJobLook();
        MainWindow.UpdateOwnLook();
        MainWindow.UpdateSavingPeople();
        WindowSystem.Draw();
        SyncedLookPhotographer.Update();
        DellowTheme.Push();
        FileDialogManager.Draw();
        DellowTheme.Pop();
    }

    public void DrawConfigUI()
    {
        ConfigWindow.Toggle();
    }

    public void ToggleMainUI()
    {
        MainWindow.Toggle();
    }
}
