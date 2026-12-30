using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> What can be done with one person of the list, from every page. </summary>
public partial class MainWindow
{
    private const string PersonMenuPopupId = "PersonMenu";

    private bool _openPersonMenu;
    private nint _personMenuAddress;

    private void OpenPersonMenu(ICharacter person, int index)
    {
        if (_selectedActorAddress != person.Address)
        {
            SelectActor(index, person.Address);
            UpdateSelectedActorStateIfNeeded(true);
        }

        _personMenuAddress = person.Address;
        _openPersonMenu = true;
        FindSavablePeople();
    }

    private void DrawPersonMenu()
    {
        if (_openPersonMenu)
        {
            _openPersonMenu = false;
            ImGui.OpenPopup(PersonMenuPopupId);
        }

        using var popup = ImRaii.Popup(PersonMenuPopupId);
        if (!popup)
            return;

        // Someone else is selected when that person leaves. The menu must not change the wrong one.
        if (!TryGetSelectedActor(out var person) || person.Address != _personMenuAddress)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        var name = GetActorDisplayName(person);
        ImGui.TextDisabled(GetWearingText() is { Length: > 0 } wearing ? wearing : name);
        ImGui.Separator();

        if (_friendExport is not { Copy: null } && _selectedSnapshot is { } look)
            DrawPersonMenuItem($"Wear '{look.Name}'", GetWearProblem(), $"Put the look that is open on {name}.", WearSelectedLook);
        if (GetWayBack() is { } back)
            DrawPersonMenuItem("Go back to the look before", null, back.Tooltip, back.Run);
        if (GetWayToShowWorn() is { } show)
            DrawPersonMenuItem("Show the worn look in the album", null, null, show);
        if (GetWayToKeep(person) is { } keep)
            DrawPersonMenuItem("Keep the worn look", null, keep.Tooltip, keep.Run);
        if (_activeSnapshotManager.IsActorLockedByDellow(person))
            DrawPersonMenuItem("Take the look off", _isSnapshotLoadInProgress ? "Another look is being loaded." : null,
                $"Give only {name} their own look back.", () => TakeOff(person));

        ImGui.Separator();
        var (saveText, saveTooltip, cannotSave) = GetSnapshotButtonState();
        DrawPersonMenuItem(saveText, cannotSave ? saveTooltip : null, saveTooltip, () => SaveLookOf(person));
        DrawPersonMenuItem("Save as a new look...", cannotSave ? saveTooltip : null, SaveAsNewTooltip, () => OpenSaveAsNew(person));
        DrawSavePeopleMenuItem();
        DrawPersonMenuItem("See in 3D", GetViewPersonProblem(), "Shows how they look right now, without saving anything to your album.", () => ViewPerson(person));

        var fullName = GetActorDisplayNameWithWorld(person);
        var count = _dellow.SyncedLooks.Entries.Count(entry => string.Equals(entry.FullName, fullName, StringComparison.OrdinalIgnoreCase));
        if (count > 0)
            DrawPersonMenuItem($"Show {(count == 1 ? "the look" : $"all {count} looks")} of this friend", null,
                "Opens the Friends page with what Dellow remembers of them.", () => ShowLooksOfFriend(fullName));
    }

    private void TakeOff(ICharacter person)
    {
        _wornLooks.Remove(person.ObjectIndex);
        _activeSnapshotManager.RevertSnapshotForCharacter(person);
    }

    /// <param name="problem"> Why it is not possible now, or null. </param>
    private static void DrawPersonMenuItem(string text, string? problem, string? tooltip, Action run)
    {
        if (ImGui.Selectable(text, false, problem == null ? ImGuiSelectableFlags.None : ImGuiSelectableFlags.Disabled))
            run();
        if ((problem ?? tooltip) is { } shown && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(shown);
    }
}
