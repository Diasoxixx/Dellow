namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawSpawnButton(Snapshot snapshot)
    {
        var problem = !_ipcManager.CanSpawnBrioActors()
            ? "Brio is not loaded, or it is too old to spawn actors for Dellow."
            : _isSnapshotLoadInProgress
                ? "Another snapshot is being loaded..."
                : null;
        if (UiHelpers.DrawStretchedIconButtonWithText(FontAwesomeIcon.UserPlus, "Spawn in GPose",
                problem ?? $"Spawn a new actor with Brio and load the newest state of '{snapshot.Name}' onto it.",
                problem != null))
            SpawnSnapshot(snapshot.FullName);
    }

    internal bool IsLoadingSnapshot
        => _isSnapshotLoadInProgress;

    /// <param name="snapshotPath"> Does not have to be one of the list. </param>
    internal void SpawnSnapshot(string snapshotPath)
    {
        _isSnapshotLoadInProgress = true;
        _dellow.ExecuteTrackedTask("Spawning snapshot", async _ =>
        {
            try
            {
                await _dellow.GroupSceneService.SpawnSnapshotAsync(snapshotPath, actor =>
                {
                    var address = actor.Character.Address;
                    // Selected, so that other looks can be loaded onto the new actor right away.
                    _dellow.QueueAction(() =>
                    {
                        _objIdxSelected = actor.ObjectIndex;
                        _selectedActorAddress = address;
                        _actorCacheDirty = true;
                        UpdateSelectedActorStateIfNeeded(true);
                    });
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not spawn the snapshot: {ex.Message}");
                PluginLog.Error($"Failed to spawn snapshot '{snapshotPath}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _isSnapshotLoadInProgress = false);
            }
        });
    }
}
