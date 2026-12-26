using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

/// <summary> Saves the looks of everyone who is here, one after the other. </summary>
public partial class MainWindow
{
    private readonly record struct PersonToSave(nint Address, uint EntityId);

    private readonly Queue<PersonToSave> _peopleToSave = new();
    private int _savedPeopleCount;
    private int _leftPeopleCount;
    private int _failedPeopleCount;
    private bool _isSavingPeople;

    // Asked once when the menu opens, as the sync plugins answer for each person.
    private PersonToSave[] _savablePeople = [];

    private bool CanSave(ICharacter actor)
        => Player.Object != null && actor.Address == Player.Object.Address
           || _ipcManager.IsMarePairedAddress(actor.Address)
           || _dellow.Configuration is { UseLiveSnapshotData: true, IncludeVisibleTempCollectionActors: true }
           && _ipcManager.PenumbraHasTemporaryCollection(actor.ObjectIndex);

    private void FindSavablePeople()
        => _savablePeople = _cachedActorRows.Where(row => row.Actor.IsValid() && CanSave(row.Actor))
            .Select(row => new PersonToSave(row.Actor.Address, row.Actor.EntityId)).ToArray();

    private void DrawSavePeopleMenuItem()
    {
        if (_isSavingPeople)
        {
            DrawPersonMenuItem($"Stop saving the others ({_peopleToSave.Count} left)", null, "The look that is being saved right now is still finished.",
                _peopleToSave.Clear);
            return;
        }

        if (_savablePeople.Length < 2)
            return;

        DrawPersonMenuItem($"Save everyone here ({_savablePeople.Length})",
            _snapshotSaveTask != null ? "A look is already being saved." : PluginUtil.IsInGpose() ? "Looks cannot be saved in GPose." : null,
            "Saves you and everyone who is paired with you, one after the other. You can go on playing.", SavePeople);
    }

    private void SavePeople()
    {
        _peopleToSave.Clear();
        foreach (var person in _savablePeople)
            _peopleToSave.Enqueue(person);
        _savedPeopleCount = _leftPeopleCount = _failedPeopleCount = 0;
        _isSavingPeople = true;
        Notify.Info($"Saving {_savablePeople.Length} looks in the background...");
    }

    /// <summary> Called every frame, also while the window is closed. </summary>
    internal void UpdateSavingPeople()
    {
        // In GPose it waits, because the people of the world are only copies there.
        if (!_isSavingPeople || _snapshotSaveTask != null || PluginUtil.IsInGpose())
            return;

        while (_peopleToSave.TryDequeue(out var next))
        {
            if (FindPerson(next.Address, next.EntityId) is not { } person || !CanSave(person))
            {
                ++_leftPeopleCount;
                continue;
            }

            SaveLookOf(person, true, onSaved: _ => ++_savedPeopleCount, onFailed: () => ++_failedPeopleCount);
            return;
        }

        _isSavingPeople = false;
        var text = _savedPeopleCount == 1 ? "Saved 1 look." : $"Saved {_savedPeopleCount} looks.";
        if (_leftPeopleCount > 0)
            text += $"\n{(_leftPeopleCount == 1 ? "1 person" : $"{_leftPeopleCount} people")} left before it was their turn.";
        if (_failedPeopleCount > 0)
            text += $"\n{_failedPeopleCount} could not be saved.";
        if (_leftPeopleCount + _failedPeopleCount > 0)
            Notify.Warning(text);
        else
            Notify.Success(text);
    }
}
