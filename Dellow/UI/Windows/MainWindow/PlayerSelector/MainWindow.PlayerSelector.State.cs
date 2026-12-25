using Dalamud.Game.ClientState.Objects.SubKinds;
using Dellow.Services;
using ECommons.ExcelServices;
using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    /// <param name="ObjectIndex"> Kept, since the memory of an actor that left in the meantime may not be read. </param>
    private readonly record struct ActorRow(
        ICharacter Actor,
        int ObjectIndex,
        string Label,
        bool IsSnowcloak,
        bool IsLightless,
        bool IsPlayerSync,
        bool IsLaci);

    private const int ActorCacheRefreshIntervalMs = 250;
    private const int SelectedActorStateRefreshIntervalMs = 250;
    private readonly List<ActorRow> _cachedActorRows = new();
    private readonly List<ActorRow> _filteredActorRows = new();
    private bool _useFilteredActorRows;
    private bool _actorFilterDirty = true;
    private long _nextActorCacheRefreshTick;
    private bool _actorCacheDirty = true;
    private long _nextSelectedActorRefreshTick;
    private bool _selectedActorStateDirty = true;

    private bool _isActorLockedByDellow;
    private bool _isActorModifiable;
    private bool _isActorSnapshottable;
    private RunningTask? _snapshotSaveTask;
    private bool _snapshotExistsForActor;
    private int? _objIdxSelected;
    private nint? _selectedActorAddress;
    // The game gives the place of someone who left to the next person who comes close.
    private uint? _selectedActorEntityId;

    private string _playerFilter = string.Empty;
    private string _playerFilterLower = string.Empty;

    private bool TryGetSelectedActor(out ICharacter actor)
    {
        actor = null!;
        if (_objIdxSelected == null && _selectedActorAddress == null)
            return false;

        if (_selectedActorAddress != null)
        {
            // This is asked several times per frame, and nearly always finds the same place in the list again.
            var byAddress = _objIdxSelected is { } index && Svc.Objects[index] is { } last && last.Address == _selectedActorAddress
                ? last
                : Svc.Objects.FirstOrDefault(obj => obj.Address == _selectedActorAddress.Value);
            if (byAddress is ICharacter addressCharacter && addressCharacter.IsValid() && IsSelectedPerson(addressCharacter))
            {
                SelectActor(addressCharacter.ObjectIndex, addressCharacter.Address, addressCharacter.EntityId);
                actor = addressCharacter;
                return true;
            }
        }

        if (_objIdxSelected != null)
        {
            var byIndex = Svc.Objects[_objIdxSelected.Value];
            if (byIndex is ICharacter indexCharacter && indexCharacter.IsValid() && IsSelectedPerson(indexCharacter))
            {
                SelectActor(indexCharacter.ObjectIndex, indexCharacter.Address, indexCharacter.EntityId);
                actor = indexCharacter;
                return true;
            }
        }

        return false;
    }

    /// <param name="entityId"> Who that is, or null to find out with the next look at the actor. </param>
    private void SelectActor(int objIdx, nint address, uint? entityId = null)
    {
        _objIdxSelected = objIdx;
        _selectedActorAddress = address;
        _selectedActorEntityId = entityId;
    }

    /// <summary> The actors in GPose are copies that do not have a number of their own. </summary>
    private bool IsSelectedPerson(ICharacter actor)
        => _selectedActorEntityId is not { } id || id == actor.EntityId || PluginUtil.IsInGpose();

    private void ClearSelectedActorState()
    {
        _objIdxSelected = null;
        _selectedActorAddress = null;
        _selectedActorEntityId = null;

        _isActorSnapshottable = false;
        _snapshotExistsForActor = false;
        _isActorModifiable = false;
        _isActorLockedByDellow = false;
        _selectedActorStateDirty = false;
    }

    private void RefreshSelectableActorsCacheIfNeeded(bool force = false)
    {
        if (!IsOpen)
            return;

        var now = Environment.TickCount64;
        if (!force && !_actorCacheDirty && now < _nextActorCacheRefreshTick)
            return;

        _actorCacheDirty = false;
        _nextActorCacheRefreshTick = now + ActorCacheRefreshIntervalMs;

        _cachedActorRows.Clear();
        _actorFilterDirty = true;
        var selectableActors = _actorService.GetSelectableActors();
        if (selectableActors.Count == 0)
            return;

        var inGpose = PluginUtil.IsInGpose();
        var showTempCollections = _dellow.Configuration.UseLiveSnapshotData
                                  && _dellow.Configuration.IncludeVisibleTempCollectionActors;
        var nameCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var actor in selectableActors)
        {
            if (!actor.IsValid())
                continue;

            var baseName = GetActorDisplayName(actor);
            if (!string.IsNullOrEmpty(baseName))
                nameCount[baseName] = nameCount.GetValueOrDefault(baseName, 0) + 1;
        }

        foreach (var actor in selectableActors)
        {
            if (!actor.IsValid())
                continue;

            var baseName = GetActorDisplayName(actor);
            if (string.IsNullOrEmpty(baseName))
                continue;

            var isLocalPlayer = Player.Object != null && actor.Address == Player.Object.Address;
            var youSuffix = isLocalPlayer ? " (You)" : string.Empty;

            string displayName;
            if (nameCount.GetValueOrDefault(baseName) > 1)
            {
                if (inGpose)
                {
                    displayName = $"{baseName} (GPose {actor.ObjectIndex}){youSuffix}";
                }
                else
                {
                    var nameWithWorld = GetActorDisplayNameWithWorld(actor);
                    displayName = nameWithWorld != baseName
                        ? $"{nameWithWorld}{youSuffix}"
                        : $"{baseName} ({actor.ObjectIndex}){youSuffix}";
                }
            }
            else
            {
                displayName = inGpose ? $"{baseName} (GPose){youSuffix}" : $"{baseName}{youSuffix}";
            }

            var isSnowcloak = _ipcManager.IsSnowcloakAddress(actor.Address);
            var isLightless = !isSnowcloak && _ipcManager.IsLightlessAddress(actor.Address);
            var isPlayerSync = !isSnowcloak && !isLightless && _ipcManager.IsPlayerSyncAddress(actor.Address);
            var isLaci = !isSnowcloak && !isLightless && !isPlayerSync && _ipcManager.IsLaciAddress(actor.Address);
            var syncSource = GetSyncSourceLabel(isSnowcloak, isLightless, isPlayerSync, isLaci);
            if (syncSource != null)
                displayName = $"{displayName} ({syncSource})";

            if (showTempCollections)
            {
                var collectionName = _ipcManager.PenumbraGetTemporaryCollectionName(actor.ObjectIndex);
                if (!string.IsNullOrEmpty(collectionName))
                    displayName = $"{displayName} {{{collectionName}}}";
            }

            _cachedActorRows.Add(new ActorRow(actor, actor.ObjectIndex, displayName, isSnowcloak, isLightless,
                isPlayerSync, isLaci));
        }
    }

    private static string? GetSyncSourceLabel(bool isSnowcloak, bool isLightless, bool isPlayerSync, bool isLaci)
    {
        if (isSnowcloak)
            return "Snowcloak";
        if (isLightless)
            return "Lightless";
        if (isPlayerSync)
            return "Player Sync";
        if (isLaci)
            return "Laci";

        return null;
    }

    private void RebuildFilteredActorRowsIfNeeded()
    {
        if (!_actorFilterDirty)
            return;

        _actorFilterDirty = false;
        if (string.IsNullOrEmpty(_playerFilterLower))
        {
            _useFilteredActorRows = false;
            _filteredActorRows.Clear();
            return;
        }

        _useFilteredActorRows = true;
        _filteredActorRows.Clear();
        foreach (var row in _cachedActorRows)
        {
            if (row.Label.Contains(_playerFilterLower, StringComparison.OrdinalIgnoreCase))
                _filteredActorRows.Add(row);
        }
    }

    private IReadOnlyList<ActorRow> GetVisibleActorRows()
        => _useFilteredActorRows ? _filteredActorRows : _cachedActorRows;

    private void UpdateSelectedActorStateIfNeeded(bool force = false)
    {
        if (_objIdxSelected == null && _selectedActorAddress == null)
            return;

        var now = Environment.TickCount64;
        if (!force && !_selectedActorStateDirty && now < _nextSelectedActorRefreshTick)
            return;

        _selectedActorStateDirty = false;
        _nextSelectedActorRefreshTick = now + SelectedActorStateRefreshIntervalMs;
        UpdateSelectedActorState();
    }

    private void UpdateSelectedActorState()
    {
        if (!TryGetSelectedActor(out var actor))
        {
            ClearSelectedActorState();
            return;
        }

        // Don't clear state if actor becomes temporarily invalid - this can happen during transitions
        if (!actor.IsValid()) return;

        // --- Update modifiable state ---
        var inGpose = PluginUtil.IsInGpose();
        if (inGpose)
        {
            _isActorModifiable = true;
        }
        else
        {
            var isLocalPlayer = actor.ObjectIndex == Player.Object?.ObjectIndex;
            var allowOutside = _dellow.Configuration.AllowOutsideGpose;
            _isActorModifiable =
                _dellow.Configuration.DisableAutomaticRevert
                && isLocalPlayer
                && allowOutside;
        }

        // --- Update snapshottable state ---
        _snapshotExistsForActor =
            _snapshotIndexService.FindSnapshotPathForActor(actor) != null;

        if (inGpose)
        {
            _isActorSnapshottable = false;
        }
        else
        {
            var isSelf = Player.Object != null && actor.Address == Player.Object.Address;
            var isMarePaired = _ipcManager.IsMarePairedAddress(actor.Address);
            var includeTempActors = _dellow.Configuration.UseLiveSnapshotData
                                    && _dellow.Configuration.IncludeVisibleTempCollectionActors;
            var hasTempCollection = includeTempActors &&
                                    _ipcManager.PenumbraHasTemporaryCollection(actor.ObjectIndex);

            _isActorSnapshottable = isSelf || isMarePaired || hasTempCollection;
        }

        // --- Update lock state ---
        _isActorLockedByDellow = _activeSnapshotManager.IsActorLockedByDellow(actor);
    }

    private string GetActorDisplayName(ICharacter actor)
        => _actorService.GetDisplayName(actor);

    private string GetActorDisplayNameWithWorld(ICharacter actor)
    {
        var baseName = GetActorDisplayName(actor);

        try
        {
            if (actor is IPlayerCharacter playerCharacter)
            {
                var homeWorldId = playerCharacter.HomeWorld.RowId;
                if (homeWorldId > 0)
                {
                    var worldName = ExcelWorldHelper.GetName(homeWorldId);
                    if (!string.IsNullOrWhiteSpace(worldName))
                        return $"{baseName}@{worldName}";
                }
            }
        }
        catch (Exception ex)
        {
            PluginLog.Verbose(
                $"Failed to resolve HomeWorld for '{baseName}' (index {actor.ObjectIndex}): {ex.Message}");
        }

        return baseName;
    }

    private (string Text, string Tooltip, bool IsDisabled) GetSnapshotButtonState()
    {
        if (_snapshotSaveTask != null)
            return ($"Saving {_snapshotSaveTask.Status}", "A look is already being saved.", true);

        if (!TryGetSelectedActor(out var actor))
            return ("Save look", "Choose whose look to save first.", true);

        var displayName = GetActorDisplayName(actor);
        var saveText = Player.Object?.Address == actor.Address ? "Save my look" : "Save their look";

        if (PluginUtil.IsInGpose())
            return (saveText, "Looks cannot be saved in GPose.", true);

        if (!_isActorSnapshottable)
        {
            var restriction = _dellow.Configuration.UseLiveSnapshotData
                ? _dellow.Configuration.IncludeVisibleTempCollectionActors
                    ? "Looks can only be saved of yourself, players paired with you in a supported Mare fork, and players with a temporary Penumbra collection."
                    : "Looks can only be saved of yourself and of players paired with you in a supported Mare fork."
                : "Looks can only be saved of yourself and of players paired with you in a supported Mare fork.\nSettings > Integrations shows which forks are loaded.";

            return (saveText, restriction, true);
        }

        if (_snapshotExistsForActor)
            return (
                saveText,
                $"Add a new version to the look that you already saved of {displayName}.",
                false
            );

        return (saveText, $"Add the look of {displayName} to your album.", false);
    }

    private (FontAwesomeIcon Icon, string Tooltip, bool IsDisabled) GetLockButtonState()
    {
        if (!TryGetSelectedActor(out var actor) || _objIdxSelected == null)
            return (FontAwesomeIcon.Lock, "Choose someone first.", true);

        if (!_isActorLockedByDellow)
            return (FontAwesomeIcon.Unlock,
                $"{GetActorDisplayName(actor)} does not wear one of your looks. Only such a look can be locked.", true);

        var isLocked = _activeSnapshotManager.IsActorGlamourerLocked(actor);
        if (isLocked)
            return (FontAwesomeIcon.Lock,
                $"Let Glamourer change {GetActorDisplayName(actor)} again. They keep wearing the look.", false);
        return (FontAwesomeIcon.Unlock,
            $"Lock {GetActorDisplayName(actor)} in Glamourer, so that the look is not changed by accident.", false);
    }
}
