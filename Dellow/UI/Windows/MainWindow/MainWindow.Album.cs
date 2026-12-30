using Dalamud.Utility;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using Luna;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private enum LookPage
    {
        Overview,
        Mods,
        Card,
        Body,
        Versions
    }

    private const string LookMenuPopupId = "LookMenu";
    private const string NotePopupId = "LookNote";

    private LookPage _lookPage = LookPage.Overview;
    private string _albumFilter = string.Empty;
    private bool _showsOnlyFavorites;
    private int _albumPhotoPage;
    private bool _isCopyingLook;
    private bool _openLookMenu;
    private bool _openNotePopup;
    private string _tempNote = string.Empty;
    // The page of the album turns to a look that was just selected, or made.
    private string? _albumShownPath;
    // A heart or a note can change what fits.
    private const long ShownLooksLifetimeMs = 150;
    private ((IFileSystemData<Snapshot>[] All, string Filter, bool IsFavorite, bool IsDouble, string? Tag, WearFilter Wear) Choice,
        IFileSystemData<Snapshot>[] Looks, long Time) _albumLooks;

    /// <summary> The left page: photos of all looks. </summary>
    private void DrawAlbumPage()
    {
        DrawAlbumHeader();
        DrawRestoreButton();
        // A drive that is not there, or a moved folder. The looks are not lost, so the album must not look new.
        if (_snapshotList.Length == 0 && !_dellow.Configuration.HasLookFolder)
        {
            AlbumUi.DrawMessage($"The folder of your looks cannot be found:\n{_dellow.Configuration.WorkingDirectory}\n"
                                + "Connect its drive and press the button with the two arrows above, or choose another folder with the button at the bottom left.");
            return;
        }

        if (_snapshotList.Length == 0)
        {
            AlbumUi.DrawMessage("Your album is empty. Press \"Save my look\" to add your first look, or import one with the button above.");
            return;
        }

        var filter = _albumFilter.Trim();
        if (filter.Length > 0)
            ReadAlbumForSearch();
        UpdateDoubles();
        UpdateLookSizes();
        var looks = GetAlbumLooks(filter);
        if (looks.Length == 0)
        {
            AlbumUi.DrawMessage((filter.Length > 0 && AlbumSearch.IsReading) || (_showsOnlyDoubles && _isReadingDoubles) ? ReadingMessage
                : _showsOnlyDoubles
                    ? _doubles.Count == 0
                        ? "No look is in your album twice. Press the tag above to show all looks again."
                        : "None of the looks that you have twice fits to your other choices. Press the tag above to change that."
                : _albumWear != WearFilter.Any
                    ? $"No look fits to \"{GetWearText(_albumWear)}\" and your other choices. Press the tag above to change that."
                : filter.Length > 0
                ? _albumTag != null
                    ? $"No look with #{_albumTag} fits. Press the tag above to search all looks."
                : _showsOnlyFavorites
                    ? "None of your favorites fits. Press the heart above to search all looks."
                    : "No look fits to these words."
                : _albumTag != null ? $"None of your favorites has #{_albumTag}."
                : "You have no favorites yet. Press the heart of a look to add it here.");
            return;
        }

        if (_showsOnlyDoubles)
            DrawExtraLooksButton(Array.ConvertAll(looks, item => item.Value));
        AlbumUi.DrawPhotoPages("Looks", looks.Length, ref _albumPhotoPage, 0f, (index, size) =>
        {
            var snapshot = looks[index].Value;
            if (AlbumUi.Photo(snapshot.FullName, snapshot.Name, _previewCache.GetTurning(snapshot.FullName), size, IsShownAsSelected(snapshot.FullName),
                    IsFavorite(snapshot.Name)))
                ClickAlbumPhoto(looks, index);
            _previewCache.TurnWhileHovered(snapshot.FullName);
            // The first click has selected it already.
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !ImGui.GetIO().KeyCtrl && !ImGui.GetIO().KeyShift
                && _selectedSnapshot?.FullName == snapshot.FullName)
                WearSelectedLook();

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                SelectAlbumLook(looks[index]);
                _lookPage = LookPage.Overview;
                _isRenamingSnapshot = false;
                _openLookMenu = true;
            }
        }, GetAlbumJump(looks));
    }

    /// <summary> Where a look is that was selected somewhere else, or -1. </summary>
    private int GetAlbumJump(IFileSystemData<Snapshot>[] looks)
    {
        var path = _selectedSnapshot?.FullName;
        if (path == _albumShownPath)
            return -1;

        _albumShownPath = path;
        _chosenLooks.Clear();
        return Array.FindIndex(looks, item => item.Value.FullName == path);
    }

    private void DrawAlbumHeader()
    {
        DellowTheme.DrawTitle("My looks");
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight() * 6f - spacing * 5f);
        var problem = GetWearProblem();
        if (AlbumUi.IconButton(FontAwesomeIcon.Dice, problem ?? $"Put a random look on {GetSelectedActorName()}, out of those that are shown below",
                disabled: problem != null || _snapshotList.Length == 0))
            WearRandomShownLook();
        ImGui.SameLine();
        DrawTagFilter();
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Heart, _showsOnlyFavorites ? "Show all looks" : "Show only your favorites",
                _showsOnlyFavorites ? AlbumButton.Primary : AlbumButton.Normal))
        {
            _showsOnlyFavorites ^= true;
            _albumPhotoPage = 0;
        }

        ImGui.SameLine();
        var sortMode = UiHelpers.GetActiveSortMode(SnapshotSortModes, _dellow.Configuration.SnapshotSortMode);
        if (AlbumUi.IconButton(sortMode.Icon, $"Sort looks\nNow: {sortMode.Label}"))
            ImGui.OpenPopup("SnapshotSortPopup");
        if (UiHelpers.DrawSortPopup("SnapshotSortPopup", SnapshotSortModes, _dellow.Configuration.SnapshotSortMode, out var newMode))
            SetSnapshotSortMode(newMode);

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Sync, "Read the folder with your looks again"))
            _dellow.InvokeSnapshotsUpdated();

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.FileImport,
                "Import Mare Chara Files (.mcdf) or Penumbra Character Packages (.pcp), each as a new look"))
            OpenImportDialog();

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (Im.Input.Text("##AlbumFilter", ref _albumFilter, $"Search {_snapshotList.Length} looks by name, clothes or mod..."))
            _albumPhotoPage = 0;
        Im.Tooltip.OnHover(AlbumSearchTooltip);
        ImGui.Spacing();
    }

    /// <summary> Shows what fits to these words, no matter what was chosen above the album before. </summary>
    private void SearchWholeAlbum(string words)
    {
        _albumFilter = words;
        _showsOnlyFavorites = _showsOnlyDoubles = false;
        _albumTag = null;
        _albumWear = WearFilter.Any;
        _albumPhotoPage = 0;
    }

    /// <summary> Opens a look, no matter which page and which looks are shown now. </summary>
    private void ShowInAlbum(IFileSystemData<Snapshot> look)
    {
        if (!IsShownInAlbum(look, _albumFilter.Trim()))
            SearchWholeAlbum(string.Empty);
        SelectAlbumLook(look);
        // The album turns to its page.
        _albumShownPath = null;
        _isRenamingSnapshot = false;
        (_page, _lookPage) = (AlbumPage.Album, LookPage.Overview);
    }

    /// <summary> The looks that fit to what was typed and chosen. Going through a large album in every frame would take too long. </summary>
    private IFileSystemData<Snapshot>[] GetAlbumLooks(string filter)
    {
        var now = Environment.TickCount64;
        var choice = (_snapshotList, filter, _showsOnlyFavorites, _showsOnlyDoubles, _albumTag, _albumWear);
        if (_albumLooks.Choice == choice && now - _albumLooks.Time < ShownLooksLifetimeMs)
            return _albumLooks.Looks;

        var looks = _snapshotList.Where(item => IsShownInAlbum(item, filter)).ToArray();
        // The same ones are next to each other, in the order of the album.
        if (_showsOnlyDoubles)
            looks = [.. looks.OrderBy(item => _doubles[item.Value.FullName])];
        _albumLooks = (choice, looks, now);
        return looks;
    }

    private bool IsShownInAlbum(IFileSystemData<Snapshot> item, string filter)
        => (!_showsOnlyFavorites || IsFavorite(item.Value.Name)) && HasAlbumTag(item.Value) && HasAlbumWear(item.Value) && IsShownAsDouble(item.Value)
           && (filter.Length == 0 || AlbumSearch.IsMatch(filter, item.Value.FullName, $"{item.Value.Name} {item.Value.Note}"));

    internal bool IsFavorite(string name)
        => _dellow.Configuration.FavoriteSnapshots.Contains(name);

    private void SetFavorite(string name, bool isFavorite)
    {
        if (isFavorite)
            _dellow.Configuration.FavoriteSnapshots.Add(name);
        else
            _dellow.Configuration.FavoriteSnapshots.Remove(name);
        _dellow.Configuration.Save();
    }

    /// <summary> The right page: everything about the selected look. </summary>
    private void DrawLookPage()
    {
        if (GetChosenLooks() is { Length: > 1 } chosen)
        {
            DrawChosenLooksPage(chosen);
            return;
        }

        if (_selectedSnapshot is not { } snapshot)
        {
            if (_snapshotList.Length > 0)
                AlbumUi.DrawMessage("Click a photo to see what you can do with this look. Hold Ctrl or Shift to choose several.");
            return;
        }

        if (_lookPage == LookPage.Overview)
            DrawLookOverview(snapshot);
        else
            DrawLookSubPage(snapshot);
    }

    private void DrawLookSubPage(Snapshot snapshot)
    {
        switch (_lookPage)
        {
            case LookPage.Mods:
                DrawLookPageHeader("Mods used");
                DrawModsTab();
                break;
            case LookPage.Card:
                DrawLookPageHeader("Look card");
                DrawLookCard(snapshot);
                break;
            case LookPage.Body:
                DrawLookPageHeader("Body match");
                DrawBodyPage(snapshot);
                break;
            case LookPage.Versions:
                DrawLookPageHeader("Saved versions");
                DrawHistoryTabs();
                break;
        }
    }

    private void DrawLookPageHeader(string title)
    {
        var start = ImGui.GetCursorPos();
        if (AlbumUi.IconButton(FontAwesomeIcon.ArrowLeft, "Back"))
            _lookPage = LookPage.Overview;
        // Large and small letters next to the button would not be in the middle of it.
        var titleSize = DellowTheme.GetTitleSize(title);
        var height = ImGui.GetFrameHeight();
        var x = start.X + height + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetCursorPos(new Vector2(x, start.Y + (height - titleSize.Y) / 2f));
        DellowTheme.DrawTitle(title);
        ImGui.SetCursorPos(new Vector2(x + titleSize.X + ImGui.GetStyle().ItemSpacing.X,
            start.Y + (height - ImGui.GetTextLineHeight()) / 2f));
        ImGui.TextDisabled(AlbumUi.Shorten(_selectedSnapshot!.Name, ImGui.GetContentRegionAvail().X));
        ImGui.SetCursorPos(start + new Vector2(0f, height + ImGui.GetStyle().ItemSpacing.Y));
    }

    private void DrawLookOverview(Snapshot snapshot)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing;
        var inGpose = PluginUtil.IsInGpose();
        var bigHeight = 42f * scale;
        var height = 34f * scale;
        var titleHeight = Math.Max(DellowTheme.GetTitleSize("A").Y, ImGui.GetFrameHeight()) + ImGui.GetTextLineHeight();
        var buttons = titleHeight + bigHeight + height * (inGpose ? 3f : 2f) + spacing.Y * (inGpose ? 7f : 6f);
        var area = ImGui.GetContentRegionAvail();
        DrawLookPicture(snapshot, new Vector2(area.X, Math.Clamp(area.Y - buttons, 90f * scale, area.X)));

        DrawLookTitle(snapshot);
        ImGui.Spacing();

        var problem = GetWearProblem();
        var newest = _glamourerHistory.Entries.LastOrDefault();
        if (AlbumUi.Button("Wear this look", FontAwesomeIcon.Download, problem ?? $"Put the newest version of this look on {GetSelectedActorName()}.\nA double click on its photo in the album does the same.",
                new Vector2(area.X, bigHeight), AlbumButton.Primary, problem != null))
            WearSelectedLook();

        var half = new Vector2((area.X - spacing.X) / 2f, height);
        var partProblem = problem ?? (newest == null ? "This look has no saved version." : null);
        if (AlbumUi.Button("Only outfit", FontAwesomeIcon.Tshirt,
                partProblem ?? "Gear, accessories and weapons with their mods.\nKeeps the current face, hair, body and Customize+.",
                half, disabled: partProblem != null))
            LoadLookOntoSelectedActor(newest, SnapshotLoadComponents.Files | SnapshotLoadComponents.Glamourer, SnapshotLookPart.Outfit);
        ImGui.SameLine();
        if (AlbumUi.Button("Only character", FontAwesomeIcon.User,
                partProblem ?? "Face, hair, body and Customize+ with their mods.\nKeeps the current outfit and weapons.",
                half, disabled: partProblem != null))
            LoadLookOntoSelectedActor(newest, SnapshotLoadComponents.All, SnapshotLookPart.Character);

        DrawLookPageButtons(area.X, height);
        if (inGpose)
            DrawSpawnButton(snapshot, new Vector2(area.X, height));
    }

    private void DrawLookPageButtons(float width, float height)
        => DrawButtonRow(width, height,
        [
            ("3D", FontAwesomeIcon.Cube, "Look at it from all sides without wearing it.", () => _page = AlbumPage.Viewer),
            ("Mods", FontAwesomeIcon.PuzzlePiece, "See which of your installed mods this look uses.", () => _lookPage = LookPage.Mods),
            ("Body", FontAwesomeIcon.Child, "See which body mod the gear is made for, and whether it fits your body.", OpenBodyPage),
            ("Card", FontAwesomeIcon.IdCard, "Make a picture with the photo, gear, dyes, mods and creators, to post or send.",
                () => _lookPage = LookPage.Card),
            ("Versions", FontAwesomeIcon.History, "Wear, rename or delete older versions of this look.", () => _lookPage = LookPage.Versions)
        ]);

    /// <param name="problem"> Why none of them works now, or null. </param>
    private static void DrawButtonRow(float width, float height, (string Text, FontAwesomeIcon Icon, string Tooltip, Action Open)[] buttons,
        string? problem = null)
    {
        // Each one gets the same room around its text, since the texts are not equally long.
        var space = width - ImGui.GetStyle().ItemSpacing.X * (buttons.Length - 1);
        var showsIcons = buttons.Sum(button => AlbumUi.GetButtonWidth(button.Text, button.Icon)) <= space;
        var widths = Array.ConvertAll(buttons, button => AlbumUi.GetButtonWidth(button.Text, showsIcons ? button.Icon : null));
        var extra = (space - widths.Sum()) / buttons.Length;
        foreach (var (index, (text, icon, tooltip, open)) in buttons.Index())
        {
            if (index > 0)
                ImGui.SameLine();
            if (AlbumUi.Button(text, showsIcons ? icon : null, problem ?? tooltip, new Vector2(widths[index] + extra, height), disabled: problem != null))
                open();
        }
    }

    private void DrawLookPicture(Snapshot snapshot, Vector2 size)
    {
        var hasPicture = _previewCache.Get(snapshot.FullName) != null;
        if ((_lookPhotoView ??= new LookPhotoView(_previewCache)).Draw(snapshot.FullName, size,
                _previewSaveInProgress ? "Saving the picture..."
                    : _dellow.SyncedLookPhotographer.IsWaiting(snapshot.FullName) ? "The photos are being taken..." : "Click to add a picture",
                _previewSaveInProgress ? "Saving the picture..." : hasPicture ? "Click to change or remove the picture." : "Click to add a picture.")
            && !_previewSaveInProgress)
            ImGui.OpenPopup(PreviewPopupId);
        // Every version is tried once, so that one that does not work is not read again and again.
        if (_dellow.Configuration.TakesSidesOfAlbum() && _glamourerHistory.Entries.LastOrDefault() is { } newest
            && _albumSidesTried.Add((snapshot.FullName, newest.Timestamp)))
            _dellow.SyncedLookPhotographer.AddOfAlbum(snapshot.FullName);
        DrawSnapshotPreviewPopup(snapshot, hasPicture);
    }

    private void DrawLookTitle(Snapshot snapshot)
    {
        if (_isRenamingSnapshot)
        {
            UiHelpers.DrawInlineRename("SnapshotRename", ref _tempSnapshotName, HandleSnapshotRename,
                () => _isRenamingSnapshot = false);
        }
        else
        {
            var spacing = 4f * ImGuiHelpers.GlobalScale;
            var buttonsWidth = ImGui.GetFrameHeight() * 4f + spacing * 4f;
            var width = ImGui.GetContentRegionAvail().X;
            var name = snapshot.Name;
            var titleWidth = DellowTheme.GetTitleSize(name).X;
            // The large letters need more room than the width of the normal ones says.
            if (titleWidth > width - buttonsWidth)
                name = AlbumUi.Shorten(name, (width - buttonsWidth) * ImGui.CalcTextSize(name).X / titleWidth);
            DellowTheme.DrawTitle(name);
            if (name != snapshot.Name)
                Im.Tooltip.OnHover(snapshot.Name);

            ImGui.SameLine(ImGui.GetContentRegionMax().X - buttonsWidth + spacing);
            var isFavorite = IsFavorite(snapshot.Name);
            using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.Accent, isFavorite))
                if (AlbumUi.IconButton(FontAwesomeIcon.Heart, isFavorite ? "Remove from your favorites" : "Add to your favorites",
                        AlbumButton.Plain))
                    SetFavorite(snapshot.Name, !isFavorite);

            ImGui.SameLine(0f, spacing);
            if (AlbumUi.IconButton(FontAwesomeIcon.Pen, "Rename", AlbumButton.Plain))
            {
                _isRenamingSnapshot = true;
                _tempSnapshotName = snapshot.Name;
            }

            ImGui.SameLine(0f, spacing);
            if (AlbumUi.IconButton(FontAwesomeIcon.Trash, "Delete", AlbumButton.Plain))
                _openDeleteSnapshotPopup = true;

            ImGui.SameLine(0f, spacing);
            if (AlbumUi.IconButton(FontAwesomeIcon.EllipsisH, "More\nYou can also click on a photo of the album with the right mouse button.", AlbumButton.Plain)
                || _openLookMenu)
                ImGui.OpenPopup(LookMenuPopupId);
            _openLookMenu = false;
            DrawLookMenu(snapshot);
        }

        var versions = _glamourerHistory.Entries.Count;
        var worn = LookWearTimes.Describe(LookWearTimes.Get(snapshot), DateTime.UtcNow);
        var size = GetSizeText(snapshot);
        ImGui.TextDisabled($"Saved {snapshot.ModifiedUtc.ToLocalTime():d}"
                           + (versions > 0 ? $", {versions} {(versions == 1 ? "version" : "versions")}" : string.Empty)
                           + (worn.Length > 0 ? $", {worn}" : string.Empty)
                           + (size.Length > 0 ? $", {size}" : string.Empty));
        Im.Tooltip.OnHover("The size is what this look needs on your disk, with all of its versions and photos.");
        if (snapshot.Note.Length > 0)
        {
            ImGui.SameLine();
            var note = AlbumUi.Shorten(snapshot.Note, ImGui.GetContentRegionAvail().X);
            Im.Text(note);
            if (ImGui.IsItemClicked())
                _openNotePopup = true;
            Im.Tooltip.OnHover(note == snapshot.Note ? "Click to change this note." : $"{snapshot.Note}\nClick to change this note.");
        }

        DrawNotePopup(snapshot);
        DrawJobPopup(snapshot);
    }

    private void DrawNotePopup(Snapshot snapshot)
    {
        if (_openNotePopup)
        {
            _openNotePopup = false;
            _tempNote = snapshot.Note;
            ImGui.OpenPopup(NotePopupId);
        }

        using var popup = ImRaii.Popup(NotePopupId);
        if (!popup)
            return;

        Im.Text($"Note for '{snapshot.Name}'");
        ImGui.SetNextItemWidth(360f * ImGuiHelpers.GlobalScale);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var isSaved = ImGui.InputTextWithHint("##LookNote", "Such as: #raid #summer, needs another hat", ref _tempNote, LookNotes.MaximumLength,
            ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.TextDisabled("The search of the album finds the words in it.\nWords with # are tags. The button with the tag above the album shows their looks.");
        DrawNoteTags(360f * ImGuiHelpers.GlobalScale);
        isSaved |= Im.Button("Save");
        ImGui.SameLine();
        if (Im.Button("Cancel"))
            ImGui.CloseCurrentPopup();
        if (!isSaved)
            return;

        ImGui.CloseCurrentPopup();
        try
        {
            LookNotes.Write(snapshot.FullName, _tempNote);
            _dellow.InvokeSnapshotsUpdated();
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not save the note of '{snapshot.FullName}': {ex}");
            Notify.Error($"Could not save the note.\n{ex.Message}");
        }
    }

    private void DrawLookMenu(Snapshot snapshot)
    {
        using var popup = ImRaii.Popup(LookMenuPopupId);
        if (!popup)
            return;

        var isFavorite = IsFavorite(snapshot.Name);
        if (ImGui.Selectable(isFavorite ? "Remove from your favorites" : "Add to your favorites"))
            SetFavorite(snapshot.Name, !isFavorite);
        if (ImGui.Selectable("Open its folder"))
            Util.OpenLink(snapshot.FullName);
        if (ImGui.Selectable(snapshot.Note.Length > 0 ? "Change the note..." : "Add a note..."))
            _openNotePopup = true;
        if (ImGui.Selectable("Wear it with a job or at a place..."))
            _openJobPopup = true;
        Im.Tooltip.OnHover("Puts this look on by itself when you change to a job or come to a place such as a city or your house, also outside of GPose.");
        if (ImGui.Selectable("Change whose look it is...", false,
                _selectedSnapshotInfo == null ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
            _openRenameActorPopup = true;
        Im.Tooltip.OnHover(
            $"Saving this character again adds a version to this look.\nNow: {_selectedSnapshotInfo?.SourceActor ?? "Unknown"}");
        if (ImGui.Selectable("Export..."))
            _page = AlbumPage.Export;
        if (ImGui.Selectable("Make a copy", false, _isCopyingLook ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
            CopyLook(snapshot);
        Im.Tooltip.OnHover("Try something out without changing this look. The copy has all versions. Both looks share their mod files if the disk allows it, so it needs little space.\n"
                           + "Saving this character again does not change the copy.");
    }

    private void CopyLook(Snapshot snapshot)
    {
        var (path, name) = (snapshot.FullName, GetFreeLookName($"{snapshot.Name} (copy)"));
        MakeCopy(path, name, progress => _snapshotFileService.CopySnapshotAsync(path, name, progress));
    }

    /// <summary> Only the files of this version are copied, so the new look can be a lot smaller. </summary>
    private void SplitOffVersion(Snapshot snapshot, GlamourerHistoryEntry version)
    {
        var label = DateTime.TryParse(version.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToLocalTime().ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture)
            : "version";
        var (path, name) = (snapshot.FullName, GetFreeLookName($"{snapshot.Name} {label}"));
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        MakeCopy(path, name, async progress =>
        {
            using (_snapshotFileService.BlockChanges())
            {
                var result = await SnapshotMixer.SplitOffAsync(workingDirectory, path, version, name, progress).ConfigureAwait(false);
                if (result.MissingFileCount > 0)
                    Notify.Warning($"{result.MissingFileCount} mod file(s) of this version were already missing.");
                LookVersionPhotos.TryCopy(path, version, result.SnapshotPath);
                return result.SnapshotPath;
            }
        });
    }

    private void MakeCopy(string path, string name, Func<Action<float>, Task<string>> copyLook)
    {
        _isCopyingLook = true;
        _dellow.ExecuteTrackedTask("Copying look", async task =>
        {
            try
            {
                var copy = await copyLook(task.Report).ConfigureAwait(false);
                Notify.Success($"Made '{name}'.");
                _dellow.QueueAction(() =>
                {
                    ClearSnapshotSelection();
                    _pathToSelect = copy;
                    _dellow.InvokeSnapshotsUpdated();
                });
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not copy the look.\n{ex.Message}");
                PluginLog.Error($"Could not copy '{path}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _isCopyingLook = false);
            }
        });
    }

    /// <param name="others"> Names that looks are about to get, too. </param>
    internal string GetFreeLookName(string name, IReadOnlySet<string>? others = null)
    {
        name = ShortenLookName(name);
        var free = name;
        for (var number = 2; IsSnapshotNameTaken(free) || others?.Contains(free) == true; ++number)
            free = $"{name} {number}";
        return free;
    }

    private string GetSelectedActorName()
        => TryGetSelectedActor(out var actor) ? GetActorDisplayName(actor) : "nobody";

    private string? GetWearProblem()
        => _isSnapshotLoadInProgress ? "Another look is being loaded..."
            : !TryGetSelectedActor(out _) ? "Choose who wears it on the left first."
            : !_isActorModifiable ? "Enter GPose to wear looks. Settings has an option to allow it on your character outside of GPose."
            : null;

    /// <summary> Says what is wrong if that is not possible. </summary>
    private void WearSelectedLook()
    {
        if (GetWearProblem() is { } problem)
            Notify.Info(problem);
        else
            LoadLookOntoSelectedActor(null, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    private void WearRandomShownLook()
    {
        if (!TryGetSelectedActor(out var actor))
            return;

        // Not the one that is worn already, as nothing would seem to happen.
        var worn = _activeSnapshotManager.GetSnapshotForCharacter(actor)?.GlamourerSnapshotPath;
        var filter = _albumFilter.Trim();
        var looks = Array.FindAll(_snapshotList, item => IsShownInAlbum(item, filter)
                                                         && !string.Equals(item.Value.FullName, worn, StringComparison.OrdinalIgnoreCase));
        if (looks.Length == 0)
        {
            Notify.Info("There is no other look to put on.");
            return;
        }

        var chosen = LookWearTimes.PickRandom(Array.ConvertAll(looks, item => item.Value), Random.Shared);
        SelectAlbumLook(looks.First(item => item.Value == chosen));
        // The album turns to its page.
        _albumShownPath = null;
        WearSelectedLook();
    }

    private void LoadLookOntoSelectedActor(HistoryEntryBase? entry, SnapshotLoadComponents components, SnapshotLookPart part)
    {
        if (TryGetSelectedActor(out var actor) && _objIdxSelected is { } index && _selectedSnapshot is { } snapshot)
            LoadSnapshotOnto(actor, index, snapshot.FullName, entry, components, part);
    }
}
