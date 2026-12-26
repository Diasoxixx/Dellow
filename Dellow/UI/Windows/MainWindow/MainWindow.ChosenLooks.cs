using Dellow.Services.SnapshotManager;
using Luna;

namespace Dellow.UI.Windows;

/// <summary> Several looks of the album can be chosen with Ctrl or Shift, to do something with all of them. </summary>
public partial class MainWindow
{
    private const string DeleteChosenPopupId = "DeleteChosenLooks";
    private const int ChosenPhotosPerRow = 3;

    // Empty as long as there is only the selected look.
    private readonly HashSet<string> _chosenLookPaths = new(StringComparer.OrdinalIgnoreCase);
    // Where a row of looks starts that is chosen with Shift.
    private string? _firstChosenPath;

    private bool IsShownAsSelected(string path)
        => _chosenLookPaths.Count > 0 ? _chosenLookPaths.Contains(path) : path == _selectedSnapshot?.FullName;

    /// <summary> In the order of the album, without looks that are gone. </summary>
    private Snapshot[] GetChosenLooks()
        => _chosenLookPaths.Count == 0 ? [] : _snapshotList.Select(item => item.Value).Where(look => _chosenLookPaths.Contains(look.FullName)).ToArray();

    private void ClickAlbumPhoto(IFileSystemData<Snapshot>[] looks, int index)
    {
        var path = looks[index].Value.FullName;
        var io = ImGui.GetIO();
        var first = _firstChosenPath ?? _selectedSnapshot?.FullName;
        if (io.KeyShift && Array.FindIndex(looks, item => item.Value.FullName == first) is >= 0 and var start)
        {
            if (!io.KeyCtrl)
                _chosenLookPaths.Clear();
            _firstChosenPath = first;
            foreach (var item in looks[Math.Min(start, index)..(Math.Max(start, index) + 1)])
                _chosenLookPaths.Add(item.Value.FullName);
        }
        else if (io.KeyCtrl)
        {
            // The look that is open already is the first one.
            if (_chosenLookPaths.Count == 0 && _selectedSnapshot is { } selected)
                _chosenLookPaths.Add(selected.FullName);
            _firstChosenPath = path;
            ToggleChosenLook(path);
            return;
        }
        else
        {
            SelectAlbumLook(looks[index]);
            return;
        }

        KeepOnlySeveral();
    }

    private void SelectAlbumLook(IFileSystemData<Snapshot> look)
    {
        ForgetChosenLooks();
        _firstChosenPath = _albumShownPath = look.Value.FullName;
        _snapshotCombo.SetSelection(look);
    }

    private void ToggleChosenLook(string path)
    {
        if (!_chosenLookPaths.Remove(path))
            _chosenLookPaths.Add(path);
        KeepOnlySeveral();
    }

    /// <summary> A single one is opened like any other look. </summary>
    private void KeepOnlySeveral()
    {
        if (GetChosenLooks() is not { Length: < 2 } looks)
            return;

        _chosenLookPaths.Clear();
        if (looks.Length == 1 && _snapshotList.FirstOrDefault(item => item.Value.FullName == looks[0].FullName) is { } last)
            SelectAlbumLook(last);
    }

    private void ForgetChosenLooks()
    {
        _chosenLookPaths.Clear();
        _firstChosenPath = null;
    }

    /// <summary> The right page while several looks are chosen. </summary>
    private void DrawChosenLooksPage(Snapshot[] looks)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing;
        DellowTheme.DrawTitle($"{looks.Length} looks");
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight());
        if (AlbumUi.IconButton(FontAwesomeIcon.Times, "Choose only one look again"))
        {
            ForgetChosenLooks();
            return;
        }

        var area = ImGui.GetContentRegionAvail();
        var height = 34f * scale;
        using (var child = ImRaii.Child("ChosenLooks", new Vector2(area.X, area.Y - (height + spacing.Y) * 3f - spacing.Y), false))
        {
            if (child)
                DrawChosenPhotos(looks);
        }

        ImGui.Spacing();
        var half = new Vector2((area.X - spacing.X) / 2f, height);
        var names = Array.ConvertAll(looks, look => look.Name);
        var allHaveHearts = names.All(IsFavorite);
        if (AlbumUi.Button(allHaveHearts ? "Remove hearts" : "Give hearts", FontAwesomeIcon.Heart,
                allHaveHearts ? "Removes all of them from your favorites." : "Adds all of them to your favorites.", half))
            foreach (var name in names)
                SetFavorite(name, !allHaveHearts);
        ImGui.SameLine();
        if (AlbumUi.Button("Take 3D photos", FontAwesomeIcon.Camera,
                "Shows one look after the other on the 3D page and takes new photos of them.\nThe photos that they have now are replaced.", half))
            _dellow.ModelViewerWindow.TakePhotosOf(Array.ConvertAll(looks, look => look.FullName));

        var scenes = _dellow.SceneWindow;
        var sceneProblem = scenes.IsEditing ? "Finish the scene that you are working on first." : null;
        if (AlbumUi.Button("Make a scene", FontAwesomeIcon.Users, sceneProblem ?? "Starts a new group scene with these looks.", half,
                disabled: sceneProblem != null))
        {
            scenes.StartScene(names);
            _page = AlbumPage.Scenes;
        }

        ImGui.SameLine();
        var spawnProblem = scenes.GetSpawnProblem();
        if (AlbumUi.Button("Spawn all", FontAwesomeIcon.UserPlus,
                spawnProblem ?? "Spawns a new actor for each of them with Brio, next to each other.", half, disabled: spawnProblem != null))
            scenes.SpawnLooks(names);

        if (AlbumUi.Button("Back up...", FontAwesomeIcon.Save, "Puts them into one zip file, for example to move them to another computer.", half))
            _dellow.ConfigWindow.AskWhereToBackUp(names.ToHashSet(StringComparer.OrdinalIgnoreCase));
        ImGui.SameLine();
        if (AlbumUi.Button("Delete...", FontAwesomeIcon.Trash, "Moves all of them to the recycle bin.", half))
            ImGui.OpenPopup(DeleteChosenPopupId);
        DrawDeleteChosenPopup(looks);
    }

    private void DrawChosenPhotos(Snapshot[] looks)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = MathF.Floor((ImGui.GetContentRegionAvail().X - spacing * (ChosenPhotosPerRow - 1)) / ChosenPhotosPerRow);
        foreach (var (index, look) in looks.Index())
        {
            if (index % ChosenPhotosPerRow > 0)
                ImGui.SameLine();
            if (AlbumUi.Photo($"##Chosen{index}", look.Name, _previewCache.Get(look.FullName), new Vector2(width, width * 1.3f), false,
                    IsFavorite(look.Name)))
                ToggleChosenLook(look.FullName);
            Im.Tooltip.OnHover("Click to take it out.");
        }
    }

    private void DrawDeleteChosenPopup(Snapshot[] looks)
    {
        using var popup = ImRaii.Popup(DeleteChosenPopupId);
        if (!popup)
            return;

        Im.Text($"Move these {looks.Length} looks to the recycle bin?\n"
                + $"You can restore them for {SnapshotRecycleBin.RetentionDays} days in Settings > Storage.");
        if (Im.Button("Move to Recycle Bin"))
        {
            MoveToRecycleBin(looks);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (Im.Button("Cancel"))
            ImGui.CloseCurrentPopup();
    }
}
