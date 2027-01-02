using System.Diagnostics;
using Dellow.Services.ModelViewer;
using Dellow.Services.World;
using Dellow.UI.Windows;

namespace Dellow;

public sealed partial class Dellow
{
    private const string VisibilityCommandHelp = $"Opens the list of who targeted you.\n"
                                                 + $"{VisibilityCommandName} options → Opens the window for hiding and highlighting other players.\n"
                                                 + $"{VisibilityCommandName} emotes → Opens the list of the emotes that others used on you.\n"
                                                 + $"{VisibilityCommandName} reply → Uses the newest of these emotes on the one who used it on you.\n"
                                                 + $"{VisibilityCommandName} hide, hide on, hide off → Hides other players.\n"
                                                 + $"{VisibilityCommandName} effect, effect on, effect off → An effect around people who target you.";

    /// <summary> A command of its own for everything about other players. </summary>
    private void OnVisibilityCommand(string command, string args)
    {
        var words = args.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? known = words switch
        {
            [] or ["list"] => "targets",
            ["options"] => "visibility",
            ["emotes"] => "emotes",
            ["reply"] => "reply",
            ["hide"] => "crowd",
            ["hide", "on" or "off"] => $"crowd {words[1]}",
            ["effect"] => "glow",
            ["effect", "on" or "off"] => $"glow {words[1]}",
            _ => null
        };
        if (known != null)
            OnCommand(command, known);
        else
            Notify.Error($"There is no command \"{args.Trim()}\". There are: options, emotes, reply, hide, hide on, hide off, effect, effect on, effect off.");
    }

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

        if (args is "targets" or "targeters")
        {
            TargeterWindow.ToggleTargeters();
            return;
        }

        if (args == "emotes")
        {
            TargeterWindow.ShowEmotes();
            return;
        }

        if (args == "reply")
        {
            if (EmoteWatch.Book.Entries is [.., var newest])
                EmoteReply.Use(newest);
            else
                Notify.Info("Nobody has used an emote on you yet.");
            return;
        }

        if (args is "visibility" or "visible")
        {
            VisibilityWindow.Toggle();
            return;
        }

        if (args is "tail" or "ears")
        {
            TailMixWindow.Toggle();
            return;
        }

        if (args is "chess" or "checkers")
        {
            BoardHintWindow.Toggle();
            return;
        }

        if (args == "summary")
        {
            GameSummaryWindow.Toggle();
            return;
        }

        if (args == "chess test")
        {
            BoardHintWindow.ToggleTest();
            return;
        }

        if (args.StartsWith("dev ", StringComparison.Ordinal))
        {
            BoardHintWindow.SetDeveloperKey(text["dev ".Length..].Trim());
            return;
        }

        if (args is "games" or "game")
        {
            GameHelper.Toggle();
            return;
        }

        // Only for the developer. Everybody else is told that there is no such command.
        if (args == "cards" && BoardHintWindow.IsDeveloper)
        {
            CardHelperWindow.Toggle();
            return;
        }

        if (args == "pool" && BoardHintWindow.IsDeveloper)
        {
            PoolHelperWindow.Toggle();
            return;
        }

        if (args == "race" && BoardHintWindow.IsDeveloper)
        {
            RaceHelperWindow.Toggle();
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

    // A frame has about 16 ms, and the game needs most of them.
    private const double QueueMs = 4;

    /// <summary> Writes down what kept the game waiting, so that the log tells where a freeze comes from. </summary>
    internal static void WarnIfSlow(long start, Func<string> getName)
    {
        var duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (duration >= SlowMs)
            PluginLog.Warning($"[Speed] The game waited {duration:0} ms for {getName()}.");
    }

    private TimeSpan _lastMemoryPause = GC.GetTotalPauseDuration();

    /// <summary> Cleaning up memory stops the game and all plugins. Any of the plugins can be the reason for it. </summary>
    private void WarnIfMemoryIsSlow()
    {
        var pause = GC.GetTotalPauseDuration();
        var duration = (pause - _lastMemoryPause).TotalMilliseconds;
        _lastMemoryPause = pause;
        if (duration >= SlowMs)
            PluginLog.Warning($"[Speed] The game waited {duration:0} ms while the memory of the plugins was cleaned up.");
    }

    private void DrawUI()
    {
        WarnIfMemoryIsSlow();
        var start = Stopwatch.GetTimestamp();
        DrawFrame();
        WarnIfSlow(start, () => "Dellow in one frame");
    }

    /// <summary> Whether the windows are gone together with the interface of the game. </summary>
    private bool HidesWindows
        => !Configuration.StaysWhenGameUiIsHidden && Svc.GameGui.GameUiHidden;

    private void DrawFrame()
    {
        // The plugin can close between two frames. A look for a job would be put on again after everything was taken off.
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return;

        // The last frame is on the screen by now.
        ShownPicture.ReleaseOld();
        // Many at once would stop the game for a moment. The others wait for the next frame.
        var firstStart = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(firstStart).TotalMilliseconds < QueueMs && _mainThreadActions.TryDequeue(out var action))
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

        RunStep("putting looks on again", ActiveSnapshotManager.RestoreAfterReload);
        RunStep("the automatic backup", ConfigWindow.RunAutomaticBackupIfDue);
        RunStep("the looks for jobs", MainWindow.UpdateJobLook);
        RunStep("saving your own look", MainWindow.UpdateOwnLook);
        RunStep("saving several people", MainWindow.UpdateSavingPeople);
        RunStep("the effect around people who target you", TargeterGlow.Draw);
        // Opened right after Dellow was loaded, a window would stop the game until its code is ready.
        if (!HidesWindows && _codePreparer?.AreWindowsReady != false)
        {
            var start = Stopwatch.GetTimestamp();
            WindowSystem.Draw();
            WarnIfSlow(start, () => $"the windows {string.Join(", ", WindowSystem.Windows.Where(window => window.IsOpen).Select(window => window.WindowName))}");
        }

        RunStep("the photos", SyncedLookPhotographer.Update);
        if (!HidesWindows)
        {
            DellowTheme.Push();
            try
            {
                FileDialogManager.Draw();
            }
            finally
            {
                DellowTheme.Pop();
            }
        }

        RunStep("saving the settings", () => Configuration.SaveIfDue());
    }

    // Something that does not work usually does not work in every frame, and the log should stay readable.
    private readonly Dictionary<string, string> _failedSteps = [];

    /// <summary> An error in one of these must not keep the windows from being shown. </summary>
    private void RunStep(string name, Action run)
    {
        try
        {
            run();
        }
        catch (Exception ex)
        {
            if (_failedSteps.GetValueOrDefault(name) == ex.Message)
                return;

            _failedSteps[name] = ex.Message;
            PluginLog.Error($"Something went wrong with {name}: {ex}");
        }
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
