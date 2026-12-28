using System.Collections.Concurrent;
using Dellow.Services;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Goes back to what a character wore before, after another look was tried on. </summary>
public partial class MainWindow
{
    private sealed record WornLook(string Path, HistoryEntryBase? Entry, SnapshotLoadComponents Components, SnapshotLookPart Part)
    {
        /// <summary> Whether nothing of what was worn before is left. </summary>
        public bool IsWhole
            => Components == SnapshotLoadComponents.All && Part == SnapshotLookPart.All;
    }

    /// <summary> What one character put on, with the newest one last. </summary>
    private sealed class WornLooks
    {
        public List<WornLook> Looks { get; } = [];

        /// <summary> Whether they wore nothing from Dellow before the first one. </summary>
        public bool StartsWithOwnLook { get; init; }

        /// <summary> What the character has since the last one. Something else there means that it was not put on here. </summary>
        public (string?, string?) Active { get; set; }
    }

    private readonly Dictionary<int, WornLooks> _wornLooks = [];
    // What was tried on first and then added to the album. Written by other threads.
    private readonly ConcurrentDictionary<string, string> _keptLooks = new(StringComparer.OrdinalIgnoreCase);

    private static (string?, string?) GetActive(ActiveSnapshot active)
        => (active.GlamourerSnapshotPath, active.GlamourerHistoryTimestamp);

    /// <summary> Has to be called before the look is put on. Only for the main thread. </summary>
    private WornLooks GetWornLooks(ICharacter actor, int index)
    {
        var active = _activeSnapshotManager.GetSnapshotForCharacter(actor);
        if (active != null && _wornLooks.TryGetValue(index, out var worn) && worn.Active == GetActive(active))
            return worn;

        // Taken off in the meantime, or changed by a scene.
        return new WornLooks { StartsWithOwnLook = active == null };
    }

    private void RememberWornLook(ICharacter actor, int index, WornLooks worn)
    {
        // The memory of a character that left may not be read.
        if (Svc.Objects[index]?.Address != actor.Address || _activeSnapshotManager.GetSnapshotForCharacter(actor) is not { } active)
        {
            _wornLooks.Remove(index);
            return;
        }

        worn.Active = GetActive(active);
        _wornLooks[index] = worn;
    }

    /// <summary> What a character wears as a row of a scene, or null if it is nothing that was put on here. </summary>
    internal GroupSceneEntry? GetWornAsSceneEntry(ICharacter actor, int index)
    {
        var worn = GetWornLooks(actor, index);
        // Something from the Mix page that was put on without saving it is gone after the game was closed.
        return WornParts.Combine(worn.Looks.Index()
            .Select(item => (item.Item, item.Index, Name: _dellow.SceneWindow.GetSceneName(item.Item.Path))).Where(item => item.Name != null)
            .Select(item => new WornPart(item.Name!,
                // A version that is saved later would be another look. An outfit has no versions.
                JobLookNames.IsOutfit(item.Name!) ? null : item.Item.Entry?.Timestamp ?? (item.Index == worn.Looks.Count - 1 ? worn.Active.Item2 : null), item.Item.Components, item.Item.Part)));
    }

    /// <summary> Scenes put looks on by themselves. Only for the main thread. </summary>
    internal void RememberSceneLook(ICharacter actor, int index, IReadOnlyList<LoadedPart> parts)
    {
        var worn = new WornLooks();
        worn.Looks.AddRange(parts.Select(part => new WornLook(part.Path, part.Version, part.Part.Components, part.Part.Part)));
        RememberWornLook(actor, index, worn);
    }

    /// <summary> The looks to put on again, or none to take everything off. Null if there is no way back. </summary>
    private WornLook[]? GetPreviousLooks(WornLooks worn)
    {
        if (worn.Looks.Count == 0)
            return null;

        var before = worn.Looks.SkipLast(1).ToList();
        if (before.Count == 0)
            return worn.StartsWithOwnLook ? [] : null;

        // A part of a look depends on what was worn below it.
        var start = before.FindLastIndex(look => look.IsWhole);
        return start < 0 ? null : before.Skip(start).ToArray();
    }

    /// <summary> What the button in the bottom bar does, or null without a way back. </summary>
    private (string Tooltip, Action Run)? GetWayBack()
    {
        if (_isSnapshotLoadInProgress || !_isActorModifiable || _objIdxSelected is not { } index || !TryGetSelectedActor(out var actor))
            return null;

        return GetWayBack(actor, index);
    }

    private (string Tooltip, Action Run)? GetWayBack(ICharacter actor, int index)
    {
        var worn = GetWornLooks(actor, index);
        // A look that was deleted cannot be put on again.
        if (GetPreviousLooks(worn) is not { } looks || looks.Any(look => !KnownFolders.Exists(look.Path)))
            return null;

        var name = GetActorDisplayName(actor);
        return looks.Length == 0
            ? ($"Give {name} their own look back.", () =>
            {
                _wornLooks.Remove(index);
                _activeSnapshotManager.RevertSnapshotForCharacter(actor);
            })
            : ($"Put '{Path.GetFileName(looks[^1].Path)}' on {name} again, as before the last look.", () => GoBack(actor, index, worn, looks));
    }

    /// <summary> Adds what somebody only tried on to the album. Null if it is there already. </summary>
    private (string Tooltip, Action Run)? GetWayToKeep()
        => TryGetSelectedActor(out var actor) ? GetWayToKeep(actor) : null;

    private (string Tooltip, Action Run)? GetWayToKeep(ICharacter actor)
    {
        if (_isCopyingLook || !_dellow.Configuration.HasLookFolder
            || _activeSnapshotManager.GetSnapshotForCharacter(actor)?.GlamourerSnapshotPath is not { } path
            || !_dellow.ModelViewerWindow.IsUnlisted(path) || GetKeptLook(path) != null)
            return null;

        return ($"'{Path.GetFileName(path)}' is not in your album. Adds it as a new look.", () =>
        {
            var name = GetFreeLookName(Path.GetFileName(path));
            MakeCopy(path, name, async progress =>
                _keptLooks[path] = await _snapshotFileService.CopySnapshotAsync(path, name, progress).ConfigureAwait(false));
        });
    }

    /// <summary> The look of the album that was made of something that is only worn, or null. </summary>
    internal string? GetKeptLook(string path)
        => _keptLooks.TryGetValue(path, out var kept) && KnownFolders.Exists(kept) ? kept : null;

    /// <summary> Opens what the chosen character wears in the album. Null if it is not in there. </summary>
    private Action? GetWayToShowWorn()
    {
        if (!TryGetSelectedActor(out var actor) || _activeSnapshotManager.GetSnapshotForCharacter(actor) is not { } active
            || (active.GlamourerSnapshotPath ?? active.CustomizeSnapshotPath) is not { } worn)
            return null;

        var path = GetKeptLook(worn) ?? worn;
        return Array.Find(_snapshotList, item => string.Equals(item.Value.FullName, path, StringComparison.OrdinalIgnoreCase)) is { } look
            ? () => ShowInAlbum(look)
            : null;
    }

    private void GoBack(ICharacter actor, int index, WornLooks worn, WornLook[] looks)
    {
        _isSnapshotLoadInProgress = true;
        _dellow.ExecuteTrackedTask("Loading look", async _ =>
        {
            var isBack = false;
            try
            {
                foreach (var look in looks)
                    if (!await _snapshotApplicationService.LoadSnapshotAsync(actor, index, look.Path, look.Entry as GlamourerHistoryEntry,
                            look.Entry as CustomizeHistoryEntry, look.Components, look.Part, false).ConfigureAwait(false))
                        return;

                isBack = true;
                Notify.Success($"Went back to '{Path.GetFileName(looks[^1].Path)}'.");
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not go back: {ex.Message}");
                PluginLog.Error($"Could not go back to '{looks[^1].Path}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() =>
                {
                    _isSnapshotLoadInProgress = false;
                    if (isBack)
                    {
                        worn.Looks.RemoveAt(worn.Looks.Count - 1);
                        RememberWornLook(actor, index, worn);
                    }
                    else
                    {
                        _wornLooks.Remove(index);
                    }
                });
            }
        });
    }

    private void RenameWornLooks(string oldPath, string newPath)
    {
        foreach (var path in _keptLooks.Where(item => string.Equals(item.Value, oldPath, StringComparison.OrdinalIgnoreCase)).Select(item => item.Key))
            _keptLooks[path] = newPath;
        foreach (var worn in _wornLooks.Values)
        {
            if (string.Equals(worn.Active.Item1, oldPath, StringComparison.OrdinalIgnoreCase))
                worn.Active = (newPath, worn.Active.Item2);
            for (var i = 0; i < worn.Looks.Count; ++i)
                if (string.Equals(worn.Looks[i].Path, oldPath, StringComparison.OrdinalIgnoreCase))
                    worn.Looks[i] = worn.Looks[i] with { Path = newPath };
        }
    }
}
