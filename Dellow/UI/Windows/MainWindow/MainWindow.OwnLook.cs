using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dellow.Common;
using Dellow.Services;
using Dellow.Services.SyncedLooks;
using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

/// <summary> Saves what the own character wears without a click. </summary>
public partial class MainWindow
{
    // Asking Glamourer in every frame would be too much.
    private const long OwnLookCheckMs = 3_000;
    // Glamourer is off or busy, which goes into the log each time.
    private const long OwnLookRetryMs = 60_000;

    private readonly OwnLookWatch _ownLookWatch = new();
    private long _nextOwnLookCheck;
    // The last answer of Glamourer, and what is lasting about it. It is mostly the same, and reading it takes a moment.
    private (string Glamourer, string Lasting) _lastOwnLook = (string.Empty, string.Empty);

    /// <summary> Called every frame, also while the window is closed. </summary>
    internal void UpdateOwnLook()
    {
        var now = Environment.TickCount64;
        if (!_dellow.Configuration.SaveOwnLooks || now < _nextOwnLookCheck)
            return;

        _nextOwnLookCheck = now + OwnLookCheckMs;
        if (!_dellow.Configuration.HasLookFolder || PluginUtil.IsInGpose() || Svc.Condition[ConditionFlag.BetweenAreas]
            || Svc.Condition[ConditionFlag.BetweenAreas51] || Player.Object is not IPlayerCharacter own || !own.IsValid())
            return;

        var isReady = _snapshotSaveTask == null && !_isSavingPeople && !_isSnapshotLoadInProgress && !Svc.Condition[ConditionFlag.InCombat]
                      && !Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] && !Svc.Condition[ConditionFlag.WatchingCutscene];
        // The looks of Dellow are in the album already.
        var glamourer = _activeSnapshotManager.GetSnapshotForCharacter(own) == null ? _ipcManager.GetGlamourerState(own) : null;
        if (glamourer?.Length == 0)
            _nextOwnLookCheck = now + OwnLookRetryMs;
        if (!string.IsNullOrEmpty(glamourer) && glamourer != _lastOwnLook.Glamourer)
            _lastOwnLook = (glamourer, SyncedLookDesign.GetLasting(glamourer));
        var worn = string.IsNullOrEmpty(glamourer) ? null : _lastOwnLook.Lasting;
        // Another character can wear the same.
        var name = GetActorDisplayNameWithWorld(own);
        if (_ownLookWatch.Update(worn == null ? null : $"{name}\n{worn}", isReady, now) == null)
            return;

        var path = _snapshotIndexService.FindSnapshotPathForActor(own);
        _dellow.ExecuteBackgroundTask(async () =>
        {
            if (path != null && await IsSavedAsync(path, worn!).ConfigureAwait(false))
                return;

            _dellow.QueueAction(() =>
            {
                // It can have changed in the meantime, and is noticed again then.
                if (_snapshotSaveTask == null && !PluginUtil.IsInGpose() && Player.Object is IPlayerCharacter current && current.IsValid()
                    && GetActorDisplayNameWithWorld(current) == name && _activeSnapshotManager.GetSnapshotForCharacter(current) == null)
                    SaveLookOf(current, true);
            });
        });
    }

    /// <summary> Whether one of the versions of a look has the same clothes and the same character. </summary>
    internal static async Task<bool> IsSavedAsync(string snapshotPath, string worn)
    {
        var history = await JsonUtil.DeserializeAsync<GlamourerHistory>(SnapshotPaths.From(snapshotPath).GlamourerHistoryFile).ConfigureAwait(false);
        return history?.Entries.Any(entry => !string.IsNullOrEmpty(entry.GlamourerString)
                                             && SyncedLookDesign.GetLasting(entry.GlamourerString) == worn) == true;
    }
}
