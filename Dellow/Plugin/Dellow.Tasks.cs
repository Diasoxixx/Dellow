using System.Threading;
using Dellow.Services;

namespace Dellow;

public sealed partial class Dellow
{
    private readonly object _runningTasksLock = new();
    private volatile RunningTask[] _runningTasks = [];

    public event Action? SnapshotsUpdated;

    /// <summary> Everything that is shown with a loading circle, oldest first. </summary>
    public IReadOnlyList<RunningTask> RunningTasks
        => _runningTasks;

    public void QueueAction(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _mainThreadActions.Enqueue(action);
    }

    public void ExecuteBackgroundTask(Func<Task> task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            try
            {
                await task().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"A background task failed: {ex}");
            }
        });
    }

    /// <summary> Asks the main window about looks of friends. The disk is read before that, so that the game does not wait for it. </summary>
    private Task<T> AskAboutFriendLooks<T>(Func<T> ask)
        => Task.Run(() =>
        {
            foreach (var folder in Configuration.SyncFolders.ToArray())
                KnownFolders.Read(folder);
            return Svc.Framework.RunOnFrameworkThread(ask);
        });

    /// <summary> Like <see cref="ExecuteBackgroundTask"/>, but shows a loading circle until the task is finished. </summary>
    public RunningTask ExecuteTrackedTask(string label, Func<RunningTask, Task> task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var runningTask = new RunningTask(label);
        lock (_runningTasksLock)
            _runningTasks = [.. _runningTasks, runningTask];

        ExecuteBackgroundTask(async () =>
        {
            try
            {
                await task(runningTask).ConfigureAwait(false);
            }
            finally
            {
                lock (_runningTasksLock)
                    _runningTasks = _runningTasks.Where(other => other != runningTask).ToArray();
            }
        });
        return runningTask;
    }

    public void InvokeSnapshotsUpdated()
    {
        ExecuteTrackedTask("Reading your looks", async _ =>
        {
            await _snapshotRefreshGate.WaitAsync();
            try
            {
                SnapshotIndexService.RefreshSnapshotIndex();
            }
            finally
            {
                _snapshotRefreshGate.Release();
            }

            QueueAction(() => SnapshotsUpdated?.Invoke());
        });
    }
}
