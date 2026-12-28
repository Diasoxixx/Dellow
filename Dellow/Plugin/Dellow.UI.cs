using System.Diagnostics;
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

    // Everybody notices this as a stutter.
    private const double SlowMs = 100;

    /// <summary> Writes down what kept the game waiting, so that the log tells where a freeze comes from. </summary>
    private static void WarnIfSlow(long start, Func<string> getName)
    {
        var duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (duration >= SlowMs)
            PluginLog.Warning($"[Speed] The game waited {duration:0} ms for {getName()}.");
    }

    private void DrawUI()
    {
        var start = Stopwatch.GetTimestamp();
        DrawFrame();
        WarnIfSlow(start, () => "Dellow in one frame");
    }

    private void DrawFrame()
    {
        // The plugin can close between two frames. A look for a job would be put on again after everything was taken off.
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return;

        // The last frame is on the screen by now.
        ShownPicture.ReleaseOld();
        while (_mainThreadActions.TryDequeue(out var action))
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                action.Invoke();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"A queued UI action failed: {ex}");
            }

            WarnIfSlow(start, () => $"{action.Method.DeclaringType?.Name}.{action.Method.Name}");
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
