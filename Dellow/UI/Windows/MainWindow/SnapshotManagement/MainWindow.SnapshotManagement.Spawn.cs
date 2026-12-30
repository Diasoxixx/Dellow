namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawSpawnButton(Snapshot snapshot, Vector2 size)
    {
        var problem = GetSpawnProblem();
        if (AlbumUi.Button("Spawn in GPose", FontAwesomeIcon.UserPlus,
                problem ?? $"Spawn a new actor with Brio and load the newest version of '{snapshot.Name}' onto it.",
                size, disabled: problem != null))
            SpawnSnapshot(snapshot.FullName);
    }

    private string? GetSpawnProblem()
        => !_ipcManager.CanSpawnBrioActors() ? "Brio is not loaded, or it is too old to spawn actors for Dellow."
            : _isSnapshotLoadInProgress ? "Another look is being loaded..."
            : null;

    internal bool IsLoadingSnapshot
        => _isSnapshotLoadInProgress;

    /// <param name="snapshotPath"> Does not have to be one of the list. </param>
    internal void SpawnSnapshot(string snapshotPath)
        => SpawnSnapshots([snapshotPath]);

    /// <summary> Spawns one after the other. </summary>
    private void SpawnSnapshots(IReadOnlyList<string> snapshotPaths)
    {
        _isSnapshotLoadInProgress = true;
        _dellow.ExecuteTrackedTask(snapshotPaths.Count == 1 ? "Spawning look" : $"Spawning {snapshotPaths.Count} looks", async task =>
        {
            try
            {
                foreach (var (index, snapshotPath) in snapshotPaths.Index())
                {
                    await _dellow.GroupSceneService.SpawnSnapshotAsync(snapshotPath, actor =>
                    {
                        var address = actor.Character.Address;
                        // Selected, so that other looks can be loaded onto the new actor right away.
                        _dellow.QueueAction(() =>
                        {
                            SelectActor(actor.ObjectIndex, address);
                            _actorCacheDirty = true;
                            UpdateSelectedActorStateIfNeeded(true);
                        });
                    }).ConfigureAwait(false);
                    task.Report((index + 1f) / snapshotPaths.Count);
                }
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not spawn the look: {ex.Message}");
                PluginLog.Error($"Failed to spawn '{string.Join("', '", snapshotPaths)}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _isSnapshotLoadInProgress = false);
            }
        });
    }
}
