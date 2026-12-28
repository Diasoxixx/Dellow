using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Saves what someone wears as a look of its own, with a name, a note and a heart. </summary>
public partial class MainWindow
{
    private const string SaveAsNewPopupId = "SaveAsNewLook";

    private const string SaveAsNewTooltip =
        "Save this as a new look with its own name and note, instead of as a new version of the look that you already have of them.";

    private readonly LateLookFiles _lateLookFiles;

    private bool _openSaveAsNewPopup;
    private nint _saveAsNewAddress;
    private uint _saveAsNewEntityId;
    private string _saveAsNewPerson = string.Empty;
    private string _saveAsNewName = string.Empty;
    private string _saveAsNewNote = string.Empty;
    private bool _saveAsNewIsFavorite;

    private void OpenSaveAsNew(ICharacter person)
    {
        _saveAsNewAddress = person.Address;
        _saveAsNewEntityId = person.EntityId;
        _saveAsNewPerson = GetActorDisplayName(person);
        _saveAsNewName = GetFreeLookName(PathSanitizer.SanitizeFileSystemName(_saveAsNewPerson, "Look"));
        _saveAsNewNote = string.Empty;
        _saveAsNewIsFavorite = false;
        _openSaveAsNewPopup = true;
    }

    private void DrawSaveAsNewPopup()
    {
        if (_openSaveAsNewPopup)
        {
            _openSaveAsNewPopup = false;
            ImGui.OpenPopup(SaveAsNewPopupId);
        }

        using var popup = ImRaii.Popup(SaveAsNewPopupId);
        if (!popup)
            return;

        var width = 360f * ImGuiHelpers.GlobalScale;
        Im.Text($"Save the look of {_saveAsNewPerson} as a new one");
        ImGui.SetNextItemWidth(width);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var isSaved = ImGui.InputTextWithHint("##NewLookName", "Name", ref _saveAsNewName, MaximumLookNameLength,
            ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        ImGui.SetNextItemWidth(width);
        isSaved |= ImGui.InputTextWithHint("##NewLookNote", "Note, such as: #raid #summer (optional)", ref _saveAsNewNote, LookNotes.MaximumLength,
            ImGuiInputTextFlags.EnterReturnsTrue);
        Im.Checkbox("Favorite", ref _saveAsNewIsFavorite);
        ImGui.TextDisabled("The look that you already have of them stays as it is.\nMod files that other looks have too need no more disk space.");

        var name = _saveAsNewName.Trim();
        var person = FindPerson(_saveAsNewAddress, _saveAsNewEntityId);
        var problem = name.Length == 0 ? "Enter a name first."
            : PathSanitizer.SanitizeFileSystemName(name, "Look") != name ? "A name cannot end with a dot or have any of these: \\ / : * ? \" < > |"
            : IsListedOrFound(name, KnownFolders.Exists(GetNewLookPath(name), false)) ? "You already have a look with this name."
            : person == null ? $"{_saveAsNewPerson} is not here anymore."
            : PluginUtil.IsInGpose() ? "Looks cannot be saved in GPose."
            : _snapshotSaveTask != null ? "Another look is being saved."
            : null;
        if (problem != null)
            ImGui.TextDisabled(problem);
        isSaved |= AlbumUi.Button("Save##NewLook", FontAwesomeIcon.Camera, kind: AlbumButton.Primary, disabled: problem != null);
        ImGui.SameLine();
        if (AlbumUi.Button("Cancel##NewLook", null))
            ImGui.CloseCurrentPopup();
        if (!isSaved || problem != null)
            return;

        ImGui.CloseCurrentPopup();
        var (note, isFavorite) = (_saveAsNewNote, _saveAsNewIsFavorite);
        SaveLookOf(person!, request: new LookSaveRequest { NewName = name }, onSaved: path =>
        {
            if (isFavorite)
                SetFavorite(Path.GetFileName(path), true);
            _pathToSelect = path;
        }, note: note);
    }

    /// <summary> Finds someone again. The game gives the place of a person who left to the next one who comes close. </summary>
    private static ICharacter? FindPerson(nint address, uint entityId)
        => Svc.Objects.FirstOrDefault(person => person.Address == address) is ICharacter character && character.IsValid() && character.EntityId == entityId
            ? character
            : null;
}
