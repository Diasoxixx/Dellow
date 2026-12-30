using Dellow.Common;
using Dellow.Services.LookCards;
using Dellow.Services.SnapshotManager;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    /// <param name="MissingCount"> How many files are not there anymore. </param>
    /// <param name="ReducedCount"> How many files are only there in a smaller version that the sync plugin made. </param>
    /// <param name="MissingWornCount"> How many of the missing ones can be seen, unlike sounds, animations and effects. </param>
    private sealed record FriendLookFiles(int FileCount, int MissingCount, int MissingWornCount, int ReducedCount = 0);

    // Files can be deleted or downloaded at any time.
    private const long FriendFilesLifetimeMs = 60_000;

    private string _friendFilter = string.Empty;
    private int _friendPhotoPage;
    private string? _friendLookFolder;
    private bool _showsFriendSettings;
    private bool _isUsingFriendLook;
    private bool _showsOnlyFriendFavorites;
    private string? _friendLookToRename;
    private string _friendLookName = string.Empty;

    private readonly Dictionary<string, (long Time, DateTime Changed, FriendLookFiles Files)> _friendFiles = new(StringComparer.OrdinalIgnoreCase);
    private string? _checkedFriendFolder;

    private string? _friendGearFolder;
    private IReadOnlyList<LookCardPiece>? _friendGear;

    private ((IReadOnlyList<SyncedLookEntry> All, string Filter, bool IsFavorite) Choice, SyncedLookEntry[] Looks, long Time) _shownFriendLooks;

    /// <summary> The looks that fit to what was typed and chosen. </summary>
    private SyncedLookEntry[] GetShownFriendLooks(IReadOnlyList<SyncedLookEntry> entries, string filter)
    {
        var now = Environment.TickCount64;
        var choice = (entries, filter, _showsOnlyFriendFavorites);
        if (_shownFriendLooks.Choice == choice && now - _shownFriendLooks.Time < ShownLooksLifetimeMs)
            return _shownFriendLooks.Looks;

        if (filter.Length > 0)
            FriendSearch.Read(entries, entry => (entry.Folder, entry.LastSeenUtc), entry => Task.FromResult<string?>(entry.Glamourer));
        var looks = entries.Where(entry => (!_showsOnlyFriendFavorites || IsFavorite(entry))
                                           && (filter.Length == 0 || FriendSearch.IsMatch(filter, entry.Folder, $"{entry.FullName} {GetOwnName(entry)}"))).ToArray();
        _shownFriendLooks = (choice, looks, now);
        return looks;
    }

    /// <summary> The left page: photos of all friends or of all their looks, with the last one first. </summary>
    private void DrawFriendsPage()
    {
        DellowTheme.DrawTitle("Friends");
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight() * 3f - ImGui.GetStyle().ItemSpacing.X * 2f);
        var isSeparate = _dellow.Configuration.SeparatesFriendLooks;
        if (AlbumUi.IconButton(FontAwesomeIcon.LayerGroup, isSeparate ? "Put the looks of each friend together" : "Show every look on its own",
                isSeparate ? AlbumButton.Normal : AlbumButton.Primary))
        {
            _dellow.Configuration.SeparatesFriendLooks = !isSeparate;
            _dellow.Configuration.Save();
            _friendPhotoPage = 0;
        }

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Heart, _showsOnlyFriendFavorites ? "Show all looks" : "Show only the looks with a heart",
                _showsOnlyFriendFavorites ? AlbumButton.Primary : AlbumButton.Normal))
        {
            _showsOnlyFriendFavorites ^= true;
            _friendPhotoPage = 0;
        }

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Cog, "Sync folders, automatic photos and who is remembered",
                _showsFriendSettings ? AlbumButton.Primary : AlbumButton.Normal))
            _showsFriendSettings ^= true;

        DrawRememberSwitch();
        var entries = _dellow.SyncedLooks.Entries;
        if (entries.Count == 0)
        {
            AlbumUi.DrawMessage(_dellow.Configuration.RememberSyncedLooks
                ? "Nothing here yet. Their look is added as soon as you see a synced friend."
                : "Turn this on, and Dellow writes down which files your synced friends wear. "
                  + "The files stay in the folder of your sync plugin. Nothing is copied until you add a look to your album.");
            return;
        }

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (Im.Input.Text("##FriendFilter", ref _friendFilter, $"Search {entries.Count} looks by friend or clothes..."))
            _friendPhotoPage = 0;
        Im.Tooltip.OnHover(SearchTooltip);
        ImGui.Spacing();

        var filter = _friendFilter.Trim();
        var looks = GetShownFriendLooks(entries, filter);
        if (looks.Length == 0)
        {
            AlbumUi.DrawMessage(filter.Length > 0 && FriendSearch.IsReading ? ReadingMessage
                : _showsOnlyFriendFavorites ? filter.Length > 0
                    ? "None of the looks with a heart fits. Press the heart above to search all looks."
                    : "No look has a heart yet. Open a look and press its heart to add it here."
                : "No friend has this name or wore this.");
            return;
        }

        var slots = GetFriendSlots(looks);
        AlbumUi.DrawPhotoPages("FriendLooks", slots.Length, ref _friendPhotoPage, ImGui.GetTextLineHeight(),
            (index, size) => DrawFriendSlot(slots, index, size));
    }

    private void DrawRememberSwitch()
    {
        var isOn = _dellow.Configuration.RememberSyncedLooks;
        if (Im.Checkbox("Remember what my synced friends wear", ref isOn))
        {
            _dellow.Configuration.RememberSyncedLooks = isOn;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Everyone near you that your sync plugins show counts, also people from syncshells.\n"
                           + "Only turn this on if they are fine with it. The gear button above leaves out single people.");
        if (isOn && _dellow.SyncedLookRecorder.Unreadable is { } person)
            AlbumUi.DrawMessage($"The sync plugin does not tell Dellow yet what {person} wears.");
        ImGui.Spacing();
    }

    /// <summary> The right page: the selected look, or the settings. </summary>
    private void DrawFriendLookPage()
    {
        if (_showsFriendSettings)
        {
            DrawFriendSettings();
            return;
        }

        if (GetChosenFriendLooks() is { Length: > 1 } chosen)
        {
            DrawChosenFriendLooksPage(chosen);
            return;
        }

        var look = _dellow.SyncedLooks.Entries.FirstOrDefault(entry => entry.Folder == _friendLookFolder);
        if (look == null)
        {
            if (_dellow.SyncedLooks.Entries.Count > 0)
                AlbumUi.DrawMessage("Click a photo to see the clothes of a look and what you can do with it. Hold Ctrl or Shift to choose several looks.");
            return;
        }

        // The pages of the album that have no page of their own in the book.
        if (_friendExport?.Copy is { } copy && IsFriendCopyPageOpen(copy) && _selectedSnapshot is { } snapshot)
        {
            DrawLookSubPage(snapshot);
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing;
        var bigHeight = 42f * scale;
        var height = 34f * scale;
        var area = ImGui.GetContentRegionAvail();
        var inGpose = PluginUtil.IsInGpose();
        var rows = inGpose ? 4f : 3f;
        var buttons = bigHeight + height * rows + spacing.Y * (rows + 2f);

        using (var child = ImRaii.Child("FriendLook", new Vector2(area.X, area.Y - buttons), false))
        {
            if (child)
                DrawFriendLookDetails(look);
        }

        var problem = GetFriendLookProblem(look);
        if (AlbumUi.Button("Add to my album", FontAwesomeIcon.Download,
                problem ?? "Copies the files of this look, so that you keep it. It becomes a look of its own in your album, next to the others of this friend.",
                new Vector2(area.X, bigHeight), AlbumButton.Primary, problem != null || !_dellow.Configuration.HasLookFolder))
            AddFriendLooks([look]);

        var tryOnProblem = problem ?? GetTryOnProblem();
        var wearer = GetWearerName();
        DrawButtonRow(area.X, height,
        [
            ("Wear it", FontAwesomeIcon.Tshirt, $"Puts it on {wearer} without adding it to your album. Its files are copied for that, and removed when the plugin closes.\n"
                                                + "A double click on its photo does the same.", () => TryOnFriendLook(look)),
            ("Only outfit", FontAwesomeIcon.HatCowboy, "Gear, accessories and weapons with their mods.\nKeeps the current face, hair, body and Customize+.",
                () => TryOnFriendLook(look, SnapshotLoadComponents.Files | SnapshotLoadComponents.Glamourer, SnapshotLookPart.Outfit)),
            ("Only character", FontAwesomeIcon.User, "Face, hair, body and Customize+ with their mods.\nKeeps the current outfit and weapons.",
                () => TryOnFriendLook(look, SnapshotLoadComponents.All, SnapshotLookPart.Character))
        ], tryOnProblem);
        DrawFriendPageButtons(look, problem, area.X, height);
        DrawFriendPartButtons(look, problem, area.X, height);
        if (inGpose)
            DrawFriendSpawnButton(look, problem, new Vector2(area.X, height));
    }

    private void DrawFriendPageButtons(SyncedLookEntry look, string? problem, float width, float height)
    {
        // Seeing it needs no copy. Changes from before are only in the copy.
        var isChanged = GetChangedCopy(look) != null;
        var buttons = new List<(string, FontAwesomeIcon, string, Action)>
        {
            ("3D", FontAwesomeIcon.Cube, isChanged ? "Look at it from all sides, with what you changed."
                    : "Look at it from all sides without copying anything. A photo that you take there can become its photo here.",
                () =>
                {
                    if (isChanged)
                        OpenFriendCopy(look, AlbumPage.Viewer);
                    else
                        ViewFriendLook(look);
                }),
            ("Mods", FontAwesomeIcon.PuzzlePiece, "See which of your installed mods this look uses.", () => OpenFriendCopy(look, AlbumPage.Friends, LookPage.Mods)),
            ("Body", FontAwesomeIcon.Child, "See which body mod the gear is made for, and whether it fits your body.",
                () => OpenFriendCopy(look, AlbumPage.Friends, LookPage.Body)),
            ("Card", FontAwesomeIcon.IdCard, "Make a picture with the photo, gear, dyes, mods and creators, to post or send.",
                () => OpenFriendCopy(look, AlbumPage.Friends, LookPage.Card)),
            ("Race", FontAwesomeIcon.PeopleArrows, "Make it fit another race.", () => OpenFriendCopy(look, AlbumPage.Race)),
            ("Mix", FontAwesomeIcon.Random, "Mix it with pieces of your own looks.", () => OpenFriendMix(look))
        };
        if (isChanged)
            buttons.Add(("Versions", FontAwesomeIcon.History, "Wear, rename or delete the versions that you made of this look.",
                () => OpenFriendCopy(look, AlbumPage.Friends, LookPage.Versions)));
        DrawButtonRow(width, height, [.. buttons], problem ?? GetFriendCopyProblem());
    }

    private void DrawFriendSpawnButton(SyncedLookEntry look, string? problem, Vector2 size)
    {
        problem ??= GetFriendCopyProblem() ?? GetSpawnProblem();
        if (AlbumUi.Button("Spawn in GPose", FontAwesomeIcon.UserPlus, problem ?? "Spawn a new actor with Brio and load this look onto it.", size,
                disabled: problem != null))
            WithFriendCopies([look], copies => SpawnSnapshot(copies[0].Path));
    }

    /// <summary> Why nothing can be done with the files of a look now, or null. </summary>
    private string? GetFriendLookProblem(SyncedLookEntry look)
        => _isUsingFriendLook ? "The look is being read..."
            : GetFriendFiles(look) is not { } files ? "Dellow is looking for the files..."
            : files.FileCount > 0 && files.MissingCount == files.FileCount ? "None of the files are there anymore."
            : null;

    private string? GetTryOnProblem()
        => !_dellow.Configuration.HasLookFolder ? "Choose a folder for your looks in the settings first."
            : _isSnapshotLoadInProgress ? "Another look is being loaded..."
            : GetWearerName() == null ? "Enter GPose to wear looks. Settings has an option to allow it on your character outside of GPose."
            : null;

    /// <summary> Puts a look on without adding it to the album. </summary>
    private void TryOnFriendLook(SyncedLookEntry entry, SnapshotLoadComponents components = SnapshotLoadComponents.All,
        SnapshotLookPart part = SnapshotLookPart.All)
        => WithFriendCopies([entry], copies => WearUnsavedLook(copies[0].Path, components, part));

    private void DrawFriendLookDetails(SyncedLookEntry look)
    {
        DrawFriendLookTitle(look);
        DrawOtherLooksOfFriend(look);
        if (GetChangedCopy(look) != null)
            AlbumUi.DrawMessage("You changed a copy of this look. It is gone when the plugin closes, unless you add it to your album.");
        ImGui.TextDisabled($"Last worn {look.LastSeenUtc.ToLocalTime():g}, first seen {look.FirstSeenUtc.ToLocalTime():g}");
        var width = ImGui.GetContentRegionAvail().X;
        var size = new Vector2(width, Math.Min(width, 260f * ImGuiHelpers.GlobalScale));
        DrawFriendPhoto(look, size);
        ImGui.Spacing();

        var files = GetFriendFiles(look);
        if (files is { MissingCount: > 0, MissingWornCount: 0 })
        {
            ImGui.TextWrapped("Everything that you can see is there.");
            AlbumUi.DrawMessage($"{files.MissingCount} of {files.FileCount} files are missing, but only for sounds, animations or effects. "
                                + "Sync plugins often load those later. Dellow looks for them again while this friend is near.");
        }
        else if (files is { MissingCount: > 0 })
        {
            ImGui.TextWrapped($"{files.MissingCount} of {files.FileCount} files are not in your sync folders.");
            AlbumUi.DrawMessage("The sync plugin may have deleted them to save space, or never downloaded them, like paused sounds and animations. "
                                + "Dellow looks for them again while this friend is near and wears the look. More storage in the settings of the sync plugin keeps files longer.");
        }
        else if (files != null)
        {
            ImGui.TextWrapped(files.FileCount == 0 ? "This look has no mods." : $"All {files.FileCount} files are there.");
        }

        if (GetForgetTime(look) is { } time)
            AlbumUi.DrawMessage(time);
        if (files is { ReducedCount: > 0 })
            AlbumUi.DrawMessage($"{files.ReducedCount} of them are only there in a smaller version that the sync plugin made, so they can look simpler.");

        ImGui.Spacing();
        ReadFriendGear(look);
        if (_friendGear == null)
            return;

        foreach (var piece in _friendGear)
        {
            ImGui.TextDisabled(piece.Slot);
            ImGui.SameLine(80f * ImGuiHelpers.GlobalScale);
            ImGui.TextWrapped(piece.Dyes.Count == 0 ? piece.Name : $"{piece.Name} ({string.Join(", ", piece.Dyes.Select(dye => dye.Name))})");
        }

        AlbumUi.DrawMessage("These are the items of the game. Mods can make them look different.");
    }

    private void DrawFriendLookTitle(SyncedLookEntry look)
    {
        if (_friendLookToRename == look.Folder)
        {
            UiHelpers.DrawInlineRename("FriendLookName", ref _friendLookName, () => SetOwnName(look, _friendLookName), () => _friendLookToRename = null);
            ImGui.TextDisabled(look.FullName);
            return;
        }

        var ownName = GetOwnName(look);
        var title = ownName ?? look.FullName;
        var spacing = 4f * ImGuiHelpers.GlobalScale;
        var buttonsWidth = (ImGui.GetFrameHeight() + spacing) * 5f;
        var width = ImGui.GetContentRegionAvail().X - buttonsWidth;
        var titleWidth = DellowTheme.GetTitleSize(title).X;
        // The large letters need more room than the width of the normal ones says.
        var shown = titleWidth > width ? AlbumUi.Shorten(title, width * ImGui.CalcTextSize(title).X / titleWidth) : title;
        DellowTheme.DrawTitle(shown);
        if (shown != title)
            Im.Tooltip.OnHover(title);

        ImGui.SameLine(ImGui.GetContentRegionMax().X - buttonsWidth + spacing);
        var isFavorite = IsFavorite(look);
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.Accent, isFavorite))
            if (AlbumUi.IconButton(FontAwesomeIcon.Heart, isFavorite ? "Remove the heart" : "Give this look a heart", AlbumButton.Plain))
            {
                if (isFavorite)
                    _dellow.Configuration.FavoriteSyncedLooks.Remove(GetFriendLookKey(look));
                else
                    _dellow.Configuration.FavoriteSyncedLooks.Add(GetFriendLookKey(look));
                _dellow.Configuration.Save();
            }

        ImGui.SameLine(0f, spacing);
        if (AlbumUi.IconButton(FontAwesomeIcon.Pen, "Give this look a name of your own. Leave it empty to show the friend again.", AlbumButton.Plain))
            (_friendLookToRename, _friendLookName) = (look.Folder, ownName ?? string.Empty);

        ImGui.SameLine(0f, spacing);
        var isWaiting = _dellow.SyncedLookPhotographer.IsWaiting(look.Folder);
        using (ImRaii.Disabled(isWaiting))
            if (AlbumUi.IconButton(FontAwesomeIcon.Camera, "Take new photos of this look in 3D, from all sides. The friend does not have to be near.", AlbumButton.Plain))
                _dellow.SyncedLookPhotographer.Replace(look.Folder);
        if (isWaiting)
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, "The photo is being taken...");

        ImGui.SameLine(0f, spacing);
        if (AlbumUi.IconButton(FontAwesomeIcon.SlidersH, "Choose where the camera is for these photos, and how many there are.", AlbumButton.Plain))
            _showsFriendSettings = true;

        ImGui.SameLine(0f, spacing);
        if (AlbumUi.IconButton(FontAwesomeIcon.Trash, "Hold Ctrl to remove this look from the list. The files in the sync folder and your album stay as they are.",
                AlbumButton.Plain, _isUsingFriendLook || !ImGui.GetIO().KeyCtrl))
        {
            _friendLookFolder = GetLooksOfFriend(look.FullName).FirstOrDefault(other => other.Folder != look.Folder)?.Folder;
            ForgetFriendLooks([look]);
        }

        if (ownName != null)
            ImGui.TextDisabled(look.FullName);
    }

    private void SetOwnName(SyncedLookEntry look, string name)
    {
        _friendLookToRename = null;
        name = name.Trim();
        if (name.Length > 0)
            _dellow.Configuration.SyncedLookNames[GetFriendLookKey(look)] = name;
        else
            _dellow.Configuration.SyncedLookNames.Remove(GetFriendLookKey(look));
        _dellow.Configuration.Save();
    }

    private bool IsFavorite(SyncedLookEntry look)
        => _dellow.Configuration.FavoriteSyncedLooks.Contains(GetFriendLookKey(look));

    private string? GetOwnName(SyncedLookEntry look)
        => _dellow.Configuration.SyncedLookNames.GetValueOrDefault(GetFriendLookKey(look));

    private static string GetFriendLookKey(SyncedLookEntry look)
        => look.Key;

    private void DrawFriendSettings()
    {
        DrawFriendPhotoSwitch(_dellow);
        ImGui.Spacing();
        // Without looks, the folders are what someone needs first.
        if (_dellow.SyncedLooks.Entries.Count > 0)
        {
            DrawPhotoViewSettings();
            ImGui.Spacing();
            ImGui.Spacing();
        }

        DellowTheme.DrawTitle("Sync folders");
        AlbumUi.DrawMessage("Dellow asks the sync plugins that are running where their files are. Add the folders here too, one for each sync plugin, "
                            + "so that looks are also found when one of them is turned off. Dellow only reads these folders.");
        var folders = _dellow.Configuration.SyncFolders;
        for (var i = 0; i < folders.Count; ++i)
        {
            using var id = ImRaii.PushId(i);
            if (AlbumUi.IconButton(FontAwesomeIcon.Times, "Do not look in this folder anymore. Nothing in it is changed."))
            {
                folders.RemoveAt(i);
                OnSyncFoldersChanged();
                break;
            }

            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextWrapped(folders[i]);
        }

        if (AlbumUi.Button("Add a folder...", FontAwesomeIcon.FolderPlus, "Choose the storage folder that is set in the sync plugin."))
            _dellow.FileDialogManager.OpenFolderDialog("Where does the sync plugin keep its files?", (isChosen, path) =>
            {
                if (!isChosen || string.IsNullOrEmpty(path) || !Directory.Exists(path)
                    || folders.Contains(path, StringComparer.OrdinalIgnoreCase))
                    return;

                folders.Add(path);
                OnSyncFoldersChanged();
            });

        ImGui.Spacing();
        ImGui.Spacing();
        DrawForgetSettings();
        ImGui.Spacing();
        ImGui.Spacing();
        DellowTheme.DrawTitle("Who is remembered");
        var skipped = _dellow.Configuration.SyncedPeopleToSkip;
        var people = _dellow.SyncedLooks.Entries.Select(entry => entry.FullName)
            .Concat(_cachedActorRows.Where(row => row.IsLightless || row.IsSnowcloak || row.IsPlayerSync || row.IsLaci)
                .Where(row => row.Actor.IsValid()).Select(row => GetActorDisplayNameWithWorld(row.Actor)))
            .Concat(skipped).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (people.Length == 0)
            AlbumUi.DrawMessage("Synced people show up here when they are near you.");
        foreach (var person in people)
        {
            var isRemembered = !skipped.Contains(person);
            if (!Im.Checkbox(person, ref isRemembered))
                continue;

            if (isRemembered)
                skipped.Remove(person);
            else
                skipped.Add(person);
            _dellow.Configuration.Save();
        }
    }

    private void OnSyncFoldersChanged()
    {
        _dellow.Configuration.Save();
        _dellow.SyncedFiles.Refresh();
        _friendFiles.Clear();
    }

    private static string GetFriendLookName(SyncedLookEntry look)
    {
        var time = look.LastSeenUtc.ToLocalTime();
        return (DateTime.Today - time.Date).Days switch
        {
            0 => $"Today {time:t}",
            1 => $"Yesterday {time:t}",
            _ => time.ToString("d")
        };
    }

    /// <summary> What is wrong with the files of a look, or null. </summary>
    private string? GetFilesNote(FriendLookFiles? files, SyncedLookEntry look)
        => files is null or { MissingWornCount: 0 } ? null
            : GetForgetEnd(look) is { } end ? $"{files.MissingWornCount} missing, {FormatTimeLeft(end)} left"
            : files.MissingCount == files.FileCount ? "Files are gone"
            : $"{files.MissingWornCount} files missing";

    /// <summary> What is still there of a look. Null until that was found out. Only one look is checked at a time. </summary>
    private FriendLookFiles? GetFriendFiles(SyncedLookEntry look)
    {
        var now = Environment.TickCount64;
        var isKnown = _friendFiles.TryGetValue(look.Folder, out var known);
        if ((isKnown && known.Changed == look.LastSeenUtc && now - known.Time < FriendFilesLifetimeMs) || _checkedFriendFolder != null)
            return isKnown ? known.Files : null;

        _checkedFriendFolder = look.Folder;
        _dellow.ExecuteBackgroundTask(() =>
        {
            var files = new FriendLookFiles(look.FileCount, look.FileCount, look.FileCount);
            try
            {
                var list = _dellow.SyncedLooks.Read(look.Folder);
                var found = _dellow.SyncedFiles.Find(list, false);
                files = files with
                {
                    MissingCount = look.FileCount - found.Count,
                    MissingWornCount = list.GetMissingWornFiles(found).Count,
                    ReducedCount = found.Values.Count(file => file.IsReduced)
                };
                _dellow.SyncedLooks.SaveFiles(look.Folder, found);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not check the files of the look in '{look.Folder}': {ex.Message}");
            }

            _dellow.QueueAction(() =>
            {
                _friendFiles[look.Folder] = (Environment.TickCount64, look.LastSeenUtc, files);
                _checkedFriendFolder = null;
            });
            return Task.CompletedTask;
        });
        return isKnown ? known.Files : null;
    }

    private void ReadFriendGear(SyncedLookEntry look)
    {
        if (_friendGearFolder == look.Folder)
            return;

        _friendGearFolder = look.Folder;
        _friendGear = null;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            if (!GlamourerDesignUtil.TryDecodeDesignJson(look.Glamourer, out var design) || design == null)
                return;

            var worn = await _snapshotChangedItemService.GetWornItemsAsync(look.Glamourer).ConfigureAwait(false);
            var gear = LookCardReader.GetPieces(design, worn, FindDye);
            _dellow.QueueAction(() =>
            {
                if (_friendGearFolder == look.Folder)
                    _friendGear = gear;
            });
        });
    }

    /// <summary> Deletes them in the background, because there can be hundreds. </summary>
    private void ForgetFriendLooks(IReadOnlyList<SyncedLookEntry> looks)
        => _dellow.ExecuteBackgroundTask(() =>
        {
            var forgotten = new List<SyncedLookEntry>();
            var problems = new List<string>();
            foreach (var look in looks)
                try
                {
                    _dellow.SyncedLooks.Delete(look.Folder);
                    forgotten.Add(look);
                }
                catch (Exception ex)
                {
                    problems.Add(ex.Message);
                    PluginLog.Error($"Could not forget the look in '{look.Folder}': {ex}");
                }

            if (problems.Count > 0)
                Notify.Error($"Could not remove {(problems.Count == 1 ? "a look" : $"{problems.Count} looks")} from the list.\n{problems[0]}");
            _dellow.QueueAction(() => OnFriendLooksRemoved(forgotten));
            return Task.CompletedTask;
        });

    private void OnFriendLooksRemoved(IReadOnlyList<SyncedLookEntry> looks)
    {
        var isChanged = false;
        foreach (var look in looks)
        {
            ForgetPhotos(look.Folder);
            _friendFiles.Remove(look.Folder);
            // One that is open can still be added to the album.
            if (_friendExport?.Copy?.Entry.Folder != look.Folder && _friendCopies.TryRemove(look.Folder, out _))
                ++_friendCopyCount;
            isChanged |= _dellow.Configuration.FavoriteSyncedLooks.Remove(GetFriendLookKey(look))
                         | _dellow.Configuration.SyncedLookNames.Remove(GetFriendLookKey(look));
        }

        if (isChanged)
            _dellow.Configuration.Save();
    }

    private (SyncedLook Look, Dictionary<string, SyncedFile> Files) ReadFriendLook(SyncedLookEntry entry)
    {
        var look = _dellow.SyncedLooks.Read(entry.Folder);
        return (look, _dellow.SyncedFiles.Find(look, true, true));
    }

    private void AddFriendLooks(IReadOnlyList<SyncedLookEntry> entries)
    {
        // The settings can change while the looks are copied.
        var looks = entries.Select(entry => (Entry: entry, OwnName: GetOwnName(entry), Copy: _friendCopies.GetValueOrDefault(entry.Folder))).ToArray();
        _isUsingFriendLook = true;
        _dellow.ExecuteTrackedTask(looks.Length == 1 ? "Adding look" : $"Adding {looks.Length} looks", async task =>
        {
            string? added = null;
            var failed = new List<string>();
            foreach (var (index, (entry, ownName, copy)) in looks.Index())
                try
                {
                    // What was changed is only in the copy.
                    if (copy != null && Directory.Exists(copy.Path) && (copy.HasChanged() || !Directory.Exists(entry.Folder)))
                    {
                        added = await _snapshotFileService.CopySnapshotAsync(copy.Path, GetFreeFriendName(entry, ownName),
                            progress => task.Report((index + progress) / looks.Length)).ConfigureAwait(false);
                        continue;
                    }

                    var (look, files) = ReadFriendLook(entry);
                    var path = await _snapshotFileService.SaveSyncedLookAsync(look, files, progress => task.Report((index + progress) / looks.Length),
                        ownName).ConfigureAwait(false) ?? throw new InvalidOperationException("The look was not saved.");
                    added = path;
                    TryCopyFriendPhotos(entry.Folder, path);
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"Could not add the look in '{entry.Folder}': {ex}");
                    failed.Add($"{ownName ?? entry.FullName}: {ex.Message}");
                }

            if (failed.Count > 0)
                Notify.Error($"Could not add {(failed.Count == 1 ? "this look" : $"{failed.Count} looks")} to your album.\n{string.Join('\n', failed.Take(MaximumListedFriendLooks))}");
            _dellow.QueueAction(() =>
            {
                _isUsingFriendLook = false;
                if (added == null)
                    return;

                _chosenFriendLooks.Clear();
                ClearSnapshotSelection();
                _pathToSelect = added;
                _page = AlbumPage.Album;
                _dellow.InvokeSnapshotsUpdated();
            });
        });
    }

    private string GetFreeFriendName(SyncedLookEntry entry, string? ownName)
    {
        var name = SnapshotFileService.GetSyncedLookName(entry.FullName, entry.FirstSeenUtc, ownName);
        var free = name;
        for (var number = 2; Directory.Exists(Path.Combine(_dellow.Configuration.WorkingDirectory, free)); ++number)
            free = $"{name} ({number})";
        return free;
    }

    private void ViewFriendLook(SyncedLookEntry entry)
        => ReadUnsavedFriendLook(entry, "show the look of {0} in 3D", (path, folder) => ShowUnsavedLook(path, folder, entry.Folder));

    /// <summary> Makes a look that only lists where the files are, so that nothing is copied. </summary>
    /// <param name="purpose"> What could not be done if it fails, with a place for the name of the friend. </param>
    /// <param name="use"> Gets the look, or null if it could not be read, and the temporary folder that it is in. </param>
    private void ReadUnsavedFriendLook(SyncedLookEntry entry, string purpose, Action<string?, string> use)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        _isUsingFriendLook = true;
        _dellow.ExecuteTrackedTask("Reading look", _ =>
        {
            string? path = null;
            try
            {
                var (look, files) = ReadFriendLook(entry);
                path = _snapshotFileService.ReadUnsavedSyncedLook(look, files, folder);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not read the look in '{entry.Folder}': {ex}");
                Notify.Error($"Could not {string.Format(CultureInfo.InvariantCulture, purpose, entry.FullName)}.\n{ex.Message}");
            }

            _dellow.QueueAction(() =>
            {
                _isUsingFriendLook = false;
                use(path, folder);
            });
            return Task.CompletedTask;
        });
    }
}
