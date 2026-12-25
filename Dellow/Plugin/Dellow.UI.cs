using Dellow.Services.ModelViewer;

namespace Dellow;

public sealed partial class Dellow
{
    private void OnCommand(string command, string args)
    {
        args = args.Trim().ToLowerInvariant();

        if (args == "config")
        {
            ConfigWindow.IsOpen = true;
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

        ToggleMainUI();
    }

    private void DrawUI()
    {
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

        ConfigWindow.RunAutomaticBackupIfDue();
        WindowSystem.Draw();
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
