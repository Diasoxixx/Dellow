using Dellow.Services.LookCards;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> Several looks of friends can be chosen like in the album. </summary>
public partial class MainWindow
{
    private const int MaximumListedFriendLooks = 5;

    private readonly PhotoSelection _chosenFriendLooks = new();

    private SyncedLookEntry[] GetChosenFriendLooks()
        => _chosenFriendLooks.Count == 0 ? [] : _dellow.SyncedLooks.Entries.Where(look => _chosenFriendLooks.Contains(look.Folder)).ToArray();

    private void ClickFriendPhoto(SyncedLookEntry[] looks, int index)
    {
        var io = ImGui.GetIO();
        _showsFriendSettings = false;
        _friendLookFolder = _chosenFriendLooks.Click(Array.ConvertAll(looks, look => look.Folder), index, _friendLookFolder, io.KeyCtrl, io.KeyShift)
                            ?? _friendLookFolder;
    }

    /// <summary> The right page while several looks are chosen. </summary>
    private void DrawChosenFriendLooksPage(SyncedLookEntry[] looks)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing;
        DellowTheme.DrawTitle($"{looks.Length} looks");
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight() * 2f - spacing.X);
        if (AlbumUi.IconButton(FontAwesomeIcon.Camera, "Take new photos of all of them in 3D. This replaces the photos that they have."))
            foreach (var look in looks)
                _dellow.SyncedLookPhotographer.Replace(look.Folder);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Times, "Choose only one look again"))
        {
            _chosenFriendLooks.Clear();
            return;
        }

        var bigHeight = 42f * scale;
        var height = 34f * scale;
        var area = ImGui.GetContentRegionAvail();
        var missing = looks.Count(look => GetFriendFiles(look) is { MissingWornCount: > 0 });
        var noteHeight = missing > 0 ? ImGui.GetTextLineHeightWithSpacing() : 0f;
        using (var child = ImRaii.Child("ChosenFriendLooks", new Vector2(area.X, area.Y - bigHeight - height * 2f - noteHeight - spacing.Y * 4f), false))
        {
            if (child)
                DrawChosenFriendPhotos(looks);
        }

        if (missing > 0)
        {
            ImGui.TextDisabled(missing == 1 ? "Files of one look are missing." : $"Files of {missing} looks are missing.");
            Im.Tooltip.OnHover("The photos say how many. These looks are added without them. A look without any files is not added.");
        }

        // Without any files, there would be nothing to see of the mods.
        var usable = Array.FindAll(looks, look => GetFriendFiles(look) is not { FileCount: > 0 } files || files.MissingCount < files.FileCount);
        var problem = _isUsingFriendLook ? "The looks are being read..."
            : !_dellow.Configuration.HasLookFolder ? "Choose a folder for your looks in the settings first."
            : usable.Length == 0 ? "None of the files are there anymore."
            : null;
        if (AlbumUi.Button("Add all to my album", FontAwesomeIcon.Download,
                problem ?? "Copies the files of these looks, so that you can wear, mix and export them. Each becomes a look of its own.",
                new Vector2(area.X, bigHeight), AlbumButton.Primary, problem != null))
            AddFriendLooks(usable);

        DrawButtonRow(area.X, height,
        [
            ("Files...", FontAwesomeIcon.FileExport, "Save a file for each to share, or add a mod of each to Penumbra. They do not get into your album.",
                () => ImGui.OpenPopup(FriendFilesPopupId)),
            ("Race...", FontAwesomeIcon.PeopleArrows, "Makes a new look of each for another race.", () => OpenFriendRace(usable)),
            ("Spawn all", FontAwesomeIcon.UserPlus, GetFriendSpawnProblem() ?? "Spawns a new actor for each of them with Brio, one after the other.", () =>
            {
                if (GetFriendSpawnProblem() is { } spawnProblem)
                    Notify.Info(spawnProblem);
                else
                    WithFriendCopies(usable, copies => SpawnSnapshots(Array.ConvertAll(copies, copy => copy.Path)));
            })
        ], problem ?? (_isExportingLooks ? "Looks are being exported..." : null));
        DrawFriendFilesPopup(usable);

        var third = new Vector2((area.X - spacing.X * 2f) / 3f, height);
        var allHaveHearts = looks.All(IsFavorite);
        if (AlbumUi.Button(allHaveHearts ? "Remove hearts" : "Give hearts", FontAwesomeIcon.Heart,
                allHaveHearts ? "Removes the hearts of all of them." : "Gives all of them a heart.", third))
        {
            foreach (var look in looks)
                if (allHaveHearts)
                    _dellow.Configuration.FavoriteSyncedLooks.Remove(GetFriendLookKey(look));
                else
                    _dellow.Configuration.FavoriteSyncedLooks.Add(GetFriendLookKey(look));
            _dellow.Configuration.Save();
        }

        ImGui.SameLine();
        var hasTooMany = looks.Length > LookSheet.MaximumPhotos;
        if (AlbumUi.Button("Picture", FontAwesomeIcon.Image, hasTooMany ? $"Choose up to {LookSheet.MaximumPhotos} looks for this."
                    : "Puts their photos next to each other, copies the picture, and saves it with your other photos.\n"
                      + "The names of your friends are left out. Only names that you gave the looks are there.",
                third, disabled: hasTooMany || _isMakingSheet))
            MakeSheet(string.Empty, "Looks of friends", Array.ConvertAll(looks, look => (look.Folder,
                GetOwnName(look) is { } name && !NamesPlayer(name, look.FullName) ? name : string.Empty)), (_, name) => Task.FromResult(name));

        ImGui.SameLine();
        if (AlbumUi.Button("Forget all", FontAwesomeIcon.Trash,
                "Hold Ctrl to remove these looks from the list. The files in the sync folder and your album stay as they are.", third,
                disabled: _isUsingFriendLook || !ImGui.GetIO().KeyCtrl))
        {
            ForgetFriendLooks(looks);
            _chosenFriendLooks.Clear();
        }
    }

    private string? GetFriendSpawnProblem()
        => PluginUtil.IsInGpose() ? GetSpawnProblem() : "Enter GPose first.";

    private void DrawChosenFriendPhotos(SyncedLookEntry[] looks)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = MathF.Floor((ImGui.GetContentRegionAvail().X - spacing * (ChosenPhotosPerRow - 1)) / ChosenPhotosPerRow);
        foreach (var (index, look) in looks.Index())
        {
            if (index % ChosenPhotosPerRow > 0)
                ImGui.SameLine();
            if (AlbumUi.Photo($"##ChosenFriend{index}", GetOwnName(look) ?? look.FullName.Split('@')[0], _previewCache.GetTurning(look.Folder),
                    new Vector2(width, width * ChosenPhotoHeight), false, IsFavorite(look),
                    GetFilesNote(GetFriendFiles(look), look) ?? GetFriendLookName(look)))
                _friendLookFolder = _chosenFriendLooks.Toggle(look.Folder) ?? _friendLookFolder;
            _previewCache.TurnWhileHovered(look.Folder);
            Im.Tooltip.OnHover("Click to take it out.");
        }
    }
}
