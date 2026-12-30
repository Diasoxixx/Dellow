using Dellow.Services.SnapshotManager;
using Luna;

namespace Dellow.UI.Windows;

/// <summary> Several looks of the album can be chosen with Ctrl or Shift, to do something with all of them. </summary>
public partial class MainWindow
{
    private const string DeleteChosenPopupId = "DeleteChosenLooks";
    private const string HatsAndShoesText = "Hats, shoes...";
    private const int ChosenPhotosPerRow = 3;
    private const float ChosenPhotoHeight = 1.3f;

    private readonly PhotoSelection _chosenLooks = new();

    private bool IsShownAsSelected(string path)
        => _chosenLooks.Count > 0 ? _chosenLooks.Contains(path) : path == _selectedSnapshot?.FullName;

    /// <summary> In the order of the album, without looks that are gone. </summary>
    private Snapshot[] GetChosenLooks()
        => _chosenLooks.Count == 0 ? [] : _snapshotList.Select(item => item.Value).Where(look => _chosenLooks.Contains(look.FullName)).ToArray();

    private void ClickAlbumPhoto(IFileSystemData<Snapshot>[] looks, int index)
    {
        var io = ImGui.GetIO();
        OpenAlbumLook(_chosenLooks.Click(Array.ConvertAll(looks, look => look.Value.FullName), index, _selectedSnapshot?.FullName, io.KeyCtrl,
            io.KeyShift));
    }

    private void OpenAlbumLook(string? path)
    {
        if (path != null && Array.Find(_snapshotList, item => item.Value.FullName == path) is { } look)
            SelectAlbumLook(look);
    }

    private void SelectAlbumLook(IFileSystemData<Snapshot> look)
    {
        _chosenLooks.Open(look.Value.FullName);
        _albumShownPath = look.Value.FullName;
        _snapshotCombo.SetSelection(look);
    }

    /// <summary> The right page while several looks are chosen. </summary>
    private void DrawChosenLooksPage(Snapshot[] looks)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing;
        DellowTheme.DrawTitle($"{looks.Length} looks");
        Im.Tooltip.OnHover(GetSizeText(looks) is { Length: > 0 } size ? $"Together they need {size} on your disk." : "Reading how much space they need...");
        if (looks.Length == 2)
        {
            const string mixText = "Mix them...";
            ImGui.SameLine(ImGui.GetContentRegionMax().X - (ImGui.GetFrameHeight() + spacing.X) * 3f
                           - AlbumUi.GetButtonWidth(mixText, FontAwesomeIcon.Random));
            if (AlbumUi.Button(mixText, FontAwesomeIcon.Random,
                    _mixInProgress ? "Creating the new look..." : "Makes a new look from the outfit of one and the character of the other.",
                    disabled: _mixInProgress))
                _openMixPopup = true;
        }

        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight() * 3f - spacing.X * 2f);
        DrawChosenTags(looks);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Trash, "Move all of them to the recycle bin..."))
            ImGui.OpenPopup(DeleteChosenPopupId);
        DrawDeleteChosenPopup(looks);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Times, "Choose only one look again"))
        {
            _chosenLooks.Clear();
            return;
        }

        var area = ImGui.GetContentRegionAvail();
        var height = 34f * scale;
        using (var child = ImRaii.Child("ChosenLooks", new Vector2(area.X, area.Y - (height + spacing.Y) * 4f - spacing.Y), false))
        {
            if (child)
            {
                DrawChosenPhotos(looks);
                if (looks.Length == 2)
                    DrawLookComparison(looks[0], looks[1]);
            }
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
            _dellow.ModelViewerWindow.TakePhotosOf(Array.ConvertAll(looks, look => look.FullName), true);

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

        var third = new Vector2((area.X - spacing.X * 2f) / 3f, height);
        // The texts matter more in a small window.
        var showsIcons = AlbumUi.GetButtonWidth(HatsAndShoesText, FontAwesomeIcon.HatCowboy) <= third.X;
        if (AlbumUi.Button("Race...", showsIcons ? FontAwesomeIcon.PeopleArrows : null, "Makes a new look of each for another race.", third))
            _page = AlbumPage.Race;
        ImGui.SameLine();
        if (AlbumUi.Button("Body...", showsIcons ? FontAwesomeIcon.Child : null,
                _isChangingLooks ? ChangingLooksText : "Reshapes the gear of all of them for the same body, such as the one of your character.", third,
                disabled: _isChangingLooks))
            OpenFitChosenPopup();
        DrawFitChosenPopup(looks);
        ImGui.SameLine();
        if (AlbumUi.Button("Fix clipping", showsIcons ? FontAwesomeIcon.Magic : null,
                "Shows one look after the other on the 3D page and reshapes the gear where skin comes through it.\nThis can take a minute for each. "
                + "They get a new version, and the old one stays in Versions.", third))
            _dellow.ModelViewerWindow.FixClippingOf(Array.ConvertAll(looks, look => look.FullName));

        if (AlbumUi.Button("Colors...", showsIcons ? FontAwesomeIcon.PaintBrush : null,
                _isChangingLooks ? ChangingLooksText : "Dyes all of them with one of your color sets, or in the colors of a picture.", third, disabled: _isChangingLooks))
            ImGui.OpenPopup(DyeChosenPopupId);
        DrawDyeChosenPopup(looks);
        ImGui.SameLine();
        if (AlbumUi.Button(HatsAndShoesText, showsIcons ? FontAwesomeIcon.HatCowboy : null,
                _isChangingLooks ? ChangingLooksText : "Keeps the hair under the hats and sets the height of the shoes.", third, disabled: _isChangingLooks))
            ImGui.OpenPopup(HatsAndShoesPopupId);
        DrawHatsAndShoesPopup(looks);
        ImGui.SameLine();
        if (AlbumUi.Button("Files...", showsIcons ? FontAwesomeIcon.FileExport : null, _isExportingLooks ? "Looks are being exported..."
                : "Save them as files: one backup of all of them, or a file for each to share.", third, disabled: _isExportingLooks))
            ImGui.OpenPopup(ExportChosenPopupId);
        DrawExportChosenPopup(looks);
    }

    /// <param name="getNote"> A second line for the name of a look, if it needs one. </param>
    private void DrawChosenPhotos(Snapshot[] looks, Func<Snapshot, string?>? getNote = null)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var perRow = Math.Min(looks.Length, ChosenPhotosPerRow);
        var width = MathF.Floor((ImGui.GetContentRegionAvail().X - spacing * (perRow - 1)) / perRow);
        // The comparison below should be seen without scrolling.
        var height = looks.Length == 2 ? MathF.Min(width * ChosenPhotoHeight, ImGui.GetContentRegionAvail().Y * 0.55f) : width * ChosenPhotoHeight;
        foreach (var (index, look) in looks.Index())
        {
            if (index % perRow > 0)
                ImGui.SameLine();
            if (AlbumUi.Photo($"##Chosen{index}", look.Name, _previewCache.GetTurning(look.FullName), new Vector2(width, height), false,
                    IsFavorite(look.Name), getNote?.Invoke(look) ?? string.Empty) && _friendRaceLooks.Length == 0)
                OpenAlbumLook(_chosenLooks.Toggle(look.FullName));
            _previewCache.TurnWhileHovered(look.FullName);
            if (_friendRaceLooks.Length == 0)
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
        DrawUsesOfDeleted(looks);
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
