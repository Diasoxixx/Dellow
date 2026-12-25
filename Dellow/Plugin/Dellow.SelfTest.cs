using System.Threading;
using Dellow.Services.RaceConversion;
using Dellow.Services.SelfTest;

namespace Dellow;

public sealed partial class Dellow
{
    private CancellationTokenSource? _selfTest;

    /// <summary> Only started by its command. It changes no look and nothing on any character. </summary>
    private void StartSelfTest()
    {
        if (_selfTest != null)
        {
            Notify.Info($"The self test is already running. \"{CommandName} selftest stop\" stops it.");
            return;
        }

        var cancel = _selfTest = new CancellationTokenSource();
        var runner = new SelfTestRunner(GameRaceData.FromGame, SnapshotChangedItemService, Configuration.WorkingDirectory,
            CreateSkeletonLibrary, PmpManager, McdfManager, PcpManager, action => OnDrawThreadAsync(action, cancel.Token),
            text => PluginLog.Information($"[Self test] {text}"));
        Notify.Info("The self test started. It takes a few minutes and changes nothing.");
        ExecuteTrackedTask("Self test", async task =>
        {
            var finished = false;
            try
            {
                PluginLog.Information($"[Self test] Dellow {Version}");
                await runner.RunAsync(task.Report, cancel.Token).ConfigureAwait(false);
                finished = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Self test] Stopped by an error: {ex}");
            }

            var (passed, failed) = runner.Result;
            var summary = $"{(finished ? "Finished" : "Stopped early")}: {passed} passed, {failed} failed.";
            PluginLog.Information($"[Self test] {summary}");
            QueueAction(() =>
            {
                _selfTest = null;
                Notify.Info($"Self test: {summary} The details are in the Dalamud log.");
            });
        });
    }

    private void StopSelfTest()
        => _selfTest?.Cancel();

    private Task OnDrawThreadAsync(Action action, CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Nothing runs anymore while the plugin unloads.
        var registration = token.Register(() => done.TrySetCanceled(token));
        QueueAction(() =>
        {
            try
            {
                action();
                done.TrySetResult();
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        });
        return done.Task.ContinueWith(task =>
        {
            registration.Dispose();
            return task;
        }, TaskScheduler.Default).Unwrap();
    }
}
