using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.Services.SnapshotManager;

public class ActiveSnapshotManager : IActiveSnapshotManager
{
    private readonly List<ActiveSnapshot> _activeSnapshots = [];
    private readonly Configuration _configuration;
    private readonly IIpcManager _ipcManager;
    // A copy, so that it can be read while looks are changed on the main thread.
    private volatile string[] _filesInUse = [];

    public ActiveSnapshotManager(IIpcManager ipcManager, Configuration configuration)
    {
        _ipcManager = ipcManager;
        _configuration = configuration;
    }

    public bool IsClosing { get; set; }

    public bool HasActiveSnapshots => _activeSnapshots.Any();

    public void AddSnapshot(ActiveSnapshot snapshot)
    {
        _activeSnapshots.Add(snapshot);
        UpdateFilesInUse();
    }

    public IReadOnlyCollection<string> GetFilesInUse()
        => _filesInUse;

    private void UpdateFilesInUse()
        => _filesInUse = [.. _activeSnapshots.SelectMany(snapshot => snapshot.ModdedPaths.Values)];

    public ActiveSnapshot? GetSnapshotForCharacter(ICharacter character)
    {
        return _activeSnapshots.FirstOrDefault(s => IsSnapshotForCharacter(s, character));
    }

    public void RemoveAllSnapshotsForCharacter(ICharacter character)
    {
        _activeSnapshots.RemoveAll(s => IsSnapshotForCharacter(s, character));
        UpdateFilesInUse();
    }

    public void RevertAllSnapshots(bool notify = true)
    {
        PluginLog.Debug(notify
            ? "Manual 'Revert All' triggered. Reverting all snapshots regardless of config."
            : "Silent revert-all (plugin unload/cleanup). Reverting all snapshots.");
        var revertedCount = RevertInternal(false);
        if (!notify)
            return;

        if (revertedCount > 0)
            Notify.Success($"Reverted {revertedCount} active look(s).");
        if (HasActiveSnapshots)
            Notify.Error("Some looks could not be reverted. Please try again.");
        else if (revertedCount == 0)
            Notify.Info("No active looks to revert.");
    }

    public void RevertAllSnapshotsOnGposeExit()
    {
        RevertInternal(true);
    }

    public void RevertSnapshotForCharacter(ICharacter character)
    {
        var snapshotsToRevert = _activeSnapshots.Where(s => IsSnapshotForCharacter(s, character)).ToList();
        if (!snapshotsToRevert.Any()) return;

        PluginLog.Information(
            $"Reverting {snapshotsToRevert.Count} snapshots for character {character.Name.TextValue}.");

        var indicesToRedraw = new HashSet<int>();
        var localPlayer = Player.Object;

        foreach (var snapshot in snapshotsToRevert)
        {
            if (!RevertSnapshot(snapshot, localPlayer, logOnRetarget: false, out var redrawIndex))
                continue;
            _activeSnapshots.Remove(snapshot);
            if (redrawIndex.HasValue)
                AddRedraw(indicesToRedraw, snapshot, redrawIndex.Value, localPlayer);
        }

        UpdateFilesInUse();

        foreach (var index in indicesToRedraw)
            if (Svc.Objects[index] != null)
            {
                PluginLog.Debug($"Requesting redraw for reverted actor at index {index}.");
                _ipcManager.PenumbraRedraw(index);
            }

        if (snapshotsToRevert.Any(s => _activeSnapshots.Contains(s)))
            Notify.Error($"Could not fully revert look for {character.Name.TextValue}. Please try again.");
        else
            Notify.Success($"Reverted look for {character.Name.TextValue}.");
    }

    public bool IsActorLockedByDellow(ICharacter character)
    {
        return _activeSnapshots.Any(s => IsSnapshotForCharacter(s, character));
    }

    public bool IsActorGlamourerLocked(ICharacter character)
    {
        var snapshot = _activeSnapshots.FirstOrDefault(s => IsSnapshotForCharacter(s, character));
        return snapshot?.IsGlamourerLocked ?? false;
    }

    public void LockActorGlamourer(ICharacter character)
    {
        var snapshot = _activeSnapshots.FirstOrDefault(s => IsSnapshotForCharacter(s, character));
        if (snapshot == null)
        {
            PluginLog.Debug($"No active snapshot found for character {character.Name.TextValue} to lock.");
            return;
        }

        PluginLog.Information(
            $"Locking Glamourer state for actor '{character.Name.TextValue}' at index {character.ObjectIndex}.");

        var currentState = _ipcManager.GetGlamourerState(character);
        if (!_ipcManager.ApplyGlamourerState(currentState, character))
        {
            Notify.Error($"Glamourer could not lock {character.Name.TextValue}.");
            return;
        }

        var updatedSnapshot = snapshot with { IsGlamourerLocked = true, HasGlamourerState = true, GlamourerState = currentState };
        var index = _activeSnapshots.IndexOf(snapshot);
        _activeSnapshots[index] = updatedSnapshot;

        Notify.Success($"Locked {character.Name.TextValue}.");
        PluginLog.Debug(
            $"Actor {character.Name.TextValue} at index {character.ObjectIndex} Glamourer state has been locked.");
    }

    public void UnlockActorGlamourer(ICharacter character)
    {
        var snapshot = _activeSnapshots.FirstOrDefault(s => IsSnapshotForCharacter(s, character));
        if (snapshot == null)
        {
            PluginLog.Debug($"No active snapshot found for character {character.Name.TextValue} to unlock.");
            return;
        }

        PluginLog.Information(
            $"Unlocking Glamourer state for actor '{character.Name.TextValue}' at index {character.ObjectIndex}.");

        _ipcManager.UnlockGlamourerState(character);

        var updatedSnapshot = snapshot with { IsGlamourerLocked = false };
        var index = _activeSnapshots.IndexOf(snapshot);
        _activeSnapshots[index] = updatedSnapshot;

        Notify.Success($"Unlocked {character.Name.TextValue}.");
        PluginLog.Debug(
            $"Actor {character.Name.TextValue} at index {character.ObjectIndex} Glamourer state has been unlocked.");
    }

    public void RestoreAfterReload()
    {
        // Both have to be asked, as each of them only says it once.
        var (needsMods, needsGlamourer) = (_ipcManager.TakePenumbraReload(), _ipcManager.TakeGlamourerReload());
        if ((!needsMods && !needsGlamourer) || !HasActiveSnapshots)
            return;

        var localPlayer = Player.Object;
        var restored = new List<string>();
        for (var i = 0; i < _activeSnapshots.Count; ++i)
        {
            var snapshot = _activeSnapshots[i];
            if (ResolveSnapshotTarget(snapshot, localPlayer, logOnRetarget: false) is not ICharacter target)
                continue;

            var isRestored = false;
            if (needsMods && snapshot.PenumbraCollectionId is { } oldId && _ipcManager.PenumbraRemoveTemporaryCollection(oldId))
            {
                isRestored = _ipcManager.PenumbraSetTempMods(target, target.ObjectIndex,
                    new Dictionary<string, string>(snapshot.ModdedPaths, StringComparer.OrdinalIgnoreCase), snapshot.Manipulations, out var newId);
                _activeSnapshots[i] = snapshot with { PenumbraCollectionId = isRestored ? newId : null };
            }

            // Without the lock, the look belongs to the user, who can have changed it since then.
            if (needsGlamourer && snapshot is { IsGlamourerLocked: true, GlamourerState.Length: > 0 })
                isRestored |= _ipcManager.ApplyGlamourerState(snapshot.GlamourerState, target);
            if (!isRestored)
                continue;

            _ipcManager.PenumbraRedraw(target.ObjectIndex);
            restored.Add(snapshot.CharacterName);
        }

        if (restored.Count > 0)
            Notify.Info($"{(needsMods ? needsGlamourer ? "Penumbra and Glamourer were" : "Penumbra was" : "Glamourer was")} loaded again, so Dellow put the looks on again: {string.Join(", ", restored)}.");
    }

    public void OnSnapshotMoved(string oldPath, string newPath)
    {
        oldPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldPath));
        newPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newPath));
        var oldFolder = oldPath + Path.DirectorySeparatorChar;
        for (var i = 0; i < _activeSnapshots.Count; i++)
        {
            var snapshot = _activeSnapshots[i];
            snapshot = snapshot with
            {
                GlamourerSnapshotPath = Move(snapshot.GlamourerSnapshotPath),
                CustomizeSnapshotPath = Move(snapshot.CustomizeSnapshotPath)
            };

            // Otherwise the files would be gone the next time the character is drawn.
            if (snapshot.PenumbraCollectionId is { } collectionId
                && snapshot.ModdedPaths.Values.Any(file => file.StartsWith(oldFolder, StringComparison.OrdinalIgnoreCase)))
            {
                var moddedPaths = snapshot.ModdedPaths.ToDictionary(file => file.Key,
                    file => file.Value.StartsWith(oldFolder, StringComparison.OrdinalIgnoreCase)
                        ? Path.Combine(newPath, file.Value[oldFolder.Length..])
                        : file.Value, StringComparer.OrdinalIgnoreCase);
                if (_ipcManager.PenumbraReplaceTempMods(collectionId, moddedPaths, snapshot.Manipulations))
                    snapshot = snapshot with { ModdedPaths = moddedPaths };
                else
                    Notify.Warning($"Put the look on {snapshot.CharacterName} again, because its files were moved.");
            }

            _activeSnapshots[i] = snapshot;
        }

        UpdateFilesInUse();

        string? Move(string? path)
            => string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase) ? newPath : path;
    }

    public void OnGPoseEntered()
    {
        var localPlayerSnapshot = _activeSnapshots.FirstOrDefault(s => s.IsOnLocalPlayer);
        if (localPlayerSnapshot != null)
        {
            _activeSnapshots.Remove(localPlayerSnapshot);

            var gposeSnapshot = localPlayerSnapshot with { ObjectIndex = ObjectIndex.GPosePlayer.Index };
            _activeSnapshots.Add(gposeSnapshot);

            PluginLog.Debug(
                $"Updated local player snapshot tracking from index {localPlayerSnapshot.ObjectIndex} to GPose index {ObjectIndex.GPosePlayer.Index}");
        }
    }

    public void OnGPoseExited()
    {
        var gposeSnapshot =
            _activeSnapshots.FirstOrDefault(s => s.ObjectIndex == ObjectIndex.GPosePlayer.Index && s.IsOnLocalPlayer);
        var localPlayer = Player.Object;
        if (gposeSnapshot != null && localPlayer != null)
        {
            _activeSnapshots.Remove(gposeSnapshot);

            var regularSnapshot = gposeSnapshot with { ObjectIndex = localPlayer.ObjectIndex };
            _activeSnapshots.Add(regularSnapshot);

            PluginLog.Debug(
                $"Updated GPose snapshot tracking from index {ObjectIndex.GPosePlayer.Index} to regular player index {localPlayer.ObjectIndex}");
        }
    }

    private bool IsSnapshotForCharacter(ActiveSnapshot snapshot, ICharacter character)
    {
        if (!character.IsValid())
            return false;

        return IsMatchingObjectIndex(snapshot, character)
               || IsMatchingLocalPlayer(snapshot, character)
               || IsMatchingByName(snapshot, character);
    }

    private static bool IsMatchingObjectIndex(ActiveSnapshot snapshot, ICharacter character)
    {
        return snapshot.ObjectIndex == character.ObjectIndex
               && IsMatchingName(snapshot, character);
    }

    private static bool IsMatchingLocalPlayer(ActiveSnapshot snapshot, ICharacter character)
    {
        if (!snapshot.IsOnLocalPlayer || !Player.Available)
            return false;

        var localPlayer = Player.Object;
        if (localPlayer == null)
            return false;

        if (snapshot.ObjectIndex == ObjectIndex.GPosePlayer.Index && character.Address == localPlayer.Address)
            return true;

        if (!PluginUtil.IsInGpose() && character.Address == localPlayer.Address)
            return true;

        return false;
    }

    private static bool IsMatchingByName(ActiveSnapshot snapshot, ICharacter character)
    {
        if (string.IsNullOrEmpty(snapshot.CharacterName) || !IsMatchingName(snapshot, character))
            return false;

        // Several characters in GPose can share a name. The snapshot stays with its own one while that is still there.
        var owner = Svc.Objects[snapshot.ObjectIndex];
        return owner == null || owner.Address == character.Address || !IsMatchingName(snapshot, owner);
    }

    private static bool IsMatchingName(ActiveSnapshot snapshot, IGameObject character)
        => string.IsNullOrEmpty(snapshot.CharacterName)
           || string.Equals(snapshot.CharacterName, character.Name.TextValue, StringComparison.Ordinal);

    private int RevertInternal(bool respectConfig)
    {
        if (!_activeSnapshots.Any())
            return 0;

        var snapshotsToKeep = new List<ActiveSnapshot>();
        var snapshotsToRevert = new List<ActiveSnapshot>();

        foreach (var snapshot in _activeSnapshots)
            if (respectConfig && _configuration.DisableAutomaticRevert && snapshot.IsOnLocalPlayer)
                snapshotsToKeep.Add(snapshot);
            else
                snapshotsToRevert.Add(snapshot);

        if (!snapshotsToRevert.Any())
            return 0;

        PluginLog.Information(
            $"Reverting {snapshotsToRevert.Count} snapshots. Keeping {snapshotsToKeep.Count} snapshots active.");

        var indicesToRedraw = new HashSet<int>();
        var localPlayer = Player.Object;
        var revertedCount = 0;

        foreach (var snapshot in snapshotsToRevert)
        {
            if (!RevertSnapshot(snapshot, localPlayer, logOnRetarget: true, out var redrawIndex))
            {
                snapshotsToKeep.Add(snapshot);
                continue;
            }
            revertedCount++;
            // When GPose closes, only looks are taken back that the real character never had.
            if (redrawIndex.HasValue)
                AddRedraw(indicesToRedraw, snapshot, redrawIndex.Value, respectConfig ? null : localPlayer);
        }

        _activeSnapshots.Clear();
        _activeSnapshots.AddRange(snapshotsToKeep);
        UpdateFilesInUse();

        foreach (var index in indicesToRedraw)
            if (Svc.Objects[index] != null)
            {
                PluginLog.Debug($"Requesting redraw for reverted actor at index {index}.");
                _ipcManager.PenumbraRedraw(index);
            }

        return revertedCount;
    }

    private bool RevertSnapshot(ActiveSnapshot snapshot, IGameObject? localPlayer, bool logOnRetarget,
        out int? redrawIndex)
    {
        redrawIndex = null;
        if (snapshot.PenumbraCollectionId.HasValue &&
            !_ipcManager.PenumbraRemoveTemporaryCollection(snapshot.PenumbraCollectionId.Value))
        {
            PluginLog.Warning($"Could not delete snapshot collection {snapshot.PenumbraCollectionId}. Keeping it tracked for retry.");
            return false;
        }

        var target = ResolveSnapshotTarget(snapshot, localPlayer, logOnRetarget);

        if (target != null)
        {
            PluginLog.Information(
                $"Reverting state for actor '{target.Name}' at index {target.ObjectIndex} (original index: {snapshot.ObjectIndex}).");

            if (snapshot.CustomizePlusProfileId.HasValue)
                _ipcManager.RevertCustomizePlusScale(snapshot.CustomizePlusProfileId.Value);

            if (snapshot.HasGlamourerState)
            {
                _ipcManager.UnlockGlamourerState(target);
                _ipcManager.RevertGlamourerToAutomation(target);
            }

            redrawIndex = target.ObjectIndex;
            return true;
        }

        PluginLog.Warning(
            $"Could not find a live actor at index {snapshot.ObjectIndex} to revert. Attempting to clear resources regardless.");
        if (snapshot.CustomizePlusProfileId.HasValue)
            _ipcManager.RevertCustomizePlusScale(snapshot.CustomizePlusProfileId.Value);

        // Characters with the same name can share their state, so one that is still there keeps it. A look on the own
        // character that stays after GPose still has the number that it had in there.
        if (snapshot.HasGlamourerState && !_activeSnapshots.Any(other => other != snapshot && other.HasGlamourerState
                && other.CharacterName == snapshot.CharacterName
                && ResolveSnapshotTarget(other, localPlayer, logOnRetarget: false) is { } owner
                && IsMatchingName(other, owner)))
            _ipcManager.RevertMissingGlamourerState(snapshot.CharacterName);

        return true;
    }

    /// <summary>
    /// The own character in GPose is a copy. A look that was put on before stays on the real one until that is redrawn as
    /// well, which Penumbra does as soon as GPose is over.
    /// </summary>
    private static void AddRedraw(HashSet<int> indices, ActiveSnapshot snapshot, int index, IGameObject? localPlayer)
    {
        indices.Add(index);
        if (snapshot.IsOnLocalPlayer && index == ObjectIndex.GPosePlayer.Index && localPlayer != null)
            indices.Add(localPlayer.ObjectIndex);
    }

    private static IGameObject? ResolveSnapshotTarget(ActiveSnapshot snapshot, IGameObject? localPlayer,
        bool logOnRetarget)
    {
        var target = Svc.Objects[snapshot.ObjectIndex];
        if (target != null && !IsMatchingName(snapshot, target))
        {
            if (logOnRetarget)
                PluginLog.Warning(
                    $"Actor index {snapshot.ObjectIndex} is now occupied by '{target.Name}', not '{snapshot.CharacterName}'.");
            target = null;
        }

        if (target == null && snapshot.IsOnLocalPlayer)
        {
            if (logOnRetarget)
                PluginLog.Information(
                    $"Stale snapshot for local player (original index {snapshot.ObjectIndex}) detected. Retargeting to current player character.");
            target = localPlayer;
        }

        return target;
    }
}

public record ActiveSnapshot(
    int ObjectIndex,
    Guid? CustomizePlusProfileId,
    bool IsOnLocalPlayer,
    string CharacterName,
    bool IsGlamourerLocked,
    Guid? PenumbraCollectionId,
    bool HasGlamourerState
)
{
    /// <summary> Whether the worn outfit may be copied to other actors. </summary>
    public bool IsOutfitReadable { get; init; }

    /// <summary> What the temporary collection has in it. </summary>
    public IReadOnlyDictionary<string, string> ModdedPaths { get; init; } = new Dictionary<string, string>();
    public string Manipulations { get; init; } = string.Empty;

    /// <summary> What Glamourer was told to put on. </summary>
    public string GlamourerState { get; init; } = string.Empty;

    public string? GlamourerSnapshotPath { get; init; }
    public string? GlamourerHistoryTimestamp { get; init; }
    public string? CustomizeSnapshotPath { get; init; }
    public string? CustomizeHistoryTimestamp { get; init; }
}
