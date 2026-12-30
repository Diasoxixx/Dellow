using System.Collections.Concurrent;
using Dellow.Common;
using Dellow.Services;
using Dellow.Services.LookCards;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary>
/// Everything that the album can do also works with the look of a friend. It gets a copy for that, which is not in the album and is
/// removed when the plugin closes.
/// </summary>
public partial class MainWindow
{
    /// <param name="MissingCount"> How many files were not there when it was made. </param>
    /// <param name="SavedTimes"> When its versions were written. </param>
    private sealed record FriendCopy(SyncedLookEntry Entry, string Path, int MissingCount, (DateTime, DateTime) SavedTimes)
    {
        /// <summary> Whether it is known that it got another version. </summary>
        public bool IsChanged { get; set; }

        /// <summary> Reads the disk, so not for the main thread. </summary>
        public bool HasChanged()
            => GetSavedTimes(Path) != SavedTimes;

        public static (DateTime, DateTime) GetSavedTimes(string path)
        {
            var paths = SnapshotPaths.From(path);
            return (File.GetLastWriteTimeUtc(paths.GlamourerHistoryFile), File.GetLastWriteTimeUtc(paths.CustomizeHistoryFile));
        }
    }

    // By the folder of the remembered look. Exports read it in the background.
    private readonly ConcurrentDictionary<string, FriendCopy> _friendCopies = new(StringComparer.OrdinalIgnoreCase);
    // Several looks of friends on the Race page. Empty if it shows the album.
    private Snapshot[] _friendRaceLooks = [];
    private (object? List, int CopyCount, Snapshot[] Looks) _mixableLooks = (null, 0, []);
    private int _friendCopyCount;

    /// <summary> The looks of the album, and those of friends that were opened. Another list whenever one of them changes. </summary>
    internal IReadOnlyList<Snapshot> MixableLooks
    {
        get
        {
            if (!ReferenceEquals(_mixableLooks.List, _snapshotList) || _mixableLooks.CopyCount != _friendCopyCount)
                _mixableLooks = (_snapshotList, _friendCopyCount,
                    [.. _snapshotList.Select(item => item.Value), .. _friendCopies.Values.Select(copy => new Snapshot(copy.Path))]);
            return _mixableLooks.Looks;
        }
    }

    private SyncedLookEntry? GetFriendLook(string? folder)
        => folder == null ? null : _dellow.SyncedLooks.Entries.FirstOrDefault(entry => entry.Folder == folder);

    /// <summary> Makes the copies that are not there yet. </summary>
    /// <param name="use"> Gets at least one copy. </param>
    private void WithFriendCopies(IReadOnlyList<SyncedLookEntry> entries, Action<FriendCopy[]> use)
    {
        if (_isUsingFriendLook)
            return;

        // The settings can change while the looks are copied.
        var looks = entries.Select(entry => (Entry: entry, Name: GetOwnName(entry) ?? $"Look of {entry.FullName}",
            Known: _friendCopies.GetValueOrDefault(entry.Folder), MissingCount: GetFriendFiles(entry)?.MissingCount)).ToArray();
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        _isUsingFriendLook = true;
        _dellow.ExecuteTrackedTask(looks.Length == 1 ? "Reading look" : $"Reading {looks.Length} looks", async task =>
        {
            var copies = new List<FriendCopy>();
            var failed = new List<string>();
            foreach (var (index, (entry, name, known, missingCount)) in looks.Index())
                try
                {
                    if (known != null && Directory.Exists(known.Path))
                    {
                        known.IsChanged = known.HasChanged();
                        // Files can be found later, but what was changed must not get lost.
                        if (known.IsChanged || missingCount == null || missingCount >= known.MissingCount)
                        {
                            copies.Add(known);
                            continue;
                        }
                    }

                    copies.Add(await CopyFriendLookAsync(entry, workingDirectory, name, progress => task.Report((index + progress) / looks.Length))
                        .ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"Could not copy the look in '{entry.Folder}': {ex}");
                    failed.Add($"{entry.FullName}: {ex.Message}");
                }

            if (failed.Count > 0)
                Notify.Error($"Could not read {(failed.Count == 1 ? "a look" : $"{failed.Count} looks")}.\n{string.Join('\n', failed.Take(MaximumListedFriendLooks))}");
            _dellow.QueueAction(() =>
            {
                _isUsingFriendLook = false;
                foreach (var copy in copies)
                {
                    if (_friendCopies.GetValueOrDefault(copy.Entry.Folder) == copy)
                        continue;

                    _friendCopies[copy.Entry.Folder] = copy;
                    ++_friendCopyCount;
                }

                if (copies.Count > 0)
                    use([.. copies]);
            });
        });
    }

    private async Task<FriendCopy> CopyFriendLookAsync(SyncedLookEntry entry, string workingDirectory, string name, Action<float> progress)
    {
        var (look, files) = ReadFriendLook(entry);
        var path = await _snapshotFileService.SaveSyncedLookAsync(look, files, progress,
                unlistedPath: _dellow.ModelViewerWindow.GetUnlistedPath(workingDirectory, name)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The look was not saved.");
        UnsavedLookFiles.HideName(path);
        TryCopyFriendPhotos(entry.Folder, path);
        return new FriendCopy(entry, path, Math.Max(0, entry.FileCount - files.Count), FriendCopy.GetSavedTimes(path));
    }

    private static void TryCopyFriendPhotos(string folder, string path)
    {
        try
        {
            var picture = SnapshotPaths.From(folder).PreviewFile;
            var target = SnapshotPaths.From(path).PreviewFile;
            if (File.Exists(picture) && !File.Exists(target))
                File.Copy(picture, target);
            LookSidePhotos.TryCopy(folder, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"Could not copy the photo in '{folder}': {ex.Message}");
        }
    }

    /// <summary> Opens the look on a page that otherwise shows the one that is chosen in the album. </summary>
    /// <param name="onOpened"> Gets the folder of the copy right after it is chosen. </param>
    private void OpenFriendCopy(SyncedLookEntry entry, AlbumPage page, LookPage lookPage = LookPage.Overview, Action<string>? onOpened = null)
        => WithFriendCopies([entry], copies =>
        {
            var previous = SelectedAlbumLook;
            ClearSnapshotSelection();
            _friendExport = new FriendExport(previous, copies[0]);
            _selectedSnapshot = new Snapshot(copies[0].Path);
            BeginLoadHistoryForSelectedSnapshot();
            _friendLookFolder = entry.Folder;
            _chosenFriendLooks.Clear();
            _showsFriendSettings = false;
            (_page, _lookPage) = (page, lookPage);
            if (lookPage == LookPage.Body)
                ReadOwnBody();
            onOpened?.Invoke(copies[0].Path);
        });

    private void OpenFriendMix(SyncedLookEntry entry)
        => OpenFriendCopy(entry, AlbumPage.Mix, onOpened: _ =>
        {
            if (!_dellow.ModelViewerWindow.LeaveEmptyOutfit())
                Notify.Info("The outfit that you started is still open. The look of your friend is at the end of the list, for its pieces and under \"Worn by\".");
        });

    /// <summary> The album has its own look. On the Friends page, the copy is only open while one of its pages is shown. </summary>
    private bool KeepsFriendLook(FriendExport export)
        => export.Copy is not { } copy
            ? _page == AlbumPage.Export
            : _page switch
            {
                AlbumPage.Album => false,
                AlbumPage.Friends => IsFriendCopyPageOpen(copy),
                _ => true
            };

    private bool IsFriendCopyPageOpen(FriendCopy copy)
        => _lookPage != LookPage.Overview && !_showsFriendSettings && _chosenFriendLooks.Count < 2 && _friendLookFolder == copy.Entry.Folder;

    /// <summary> Says above the pages of the album whose look they show. </summary>
    private void DrawFriendCopyBar()
    {
        if (_friendExport?.Copy is not { } copy || _page is AlbumPage.Friends or AlbumPage.Scenes or AlbumPage.Weather)
            return;

        if (AlbumUi.Button("Back to Friends", FontAwesomeIcon.ArrowLeft))
            (_page, _lookPage) = (AlbumPage.Friends, LookPage.Overview);
        ImGui.SameLine();
        var problem = _isUsingFriendLook ? "The look is being read..." : null;
        if (AlbumUi.Button("Add to my album", FontAwesomeIcon.Download, problem ?? "Keeps this look, with everything that you changed.", disabled: problem != null))
            AddFriendLooks([copy.Entry]);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        var text = copy.IsChanged || _glamourerHistory.Entries.Count > 1
            ? "Your changes are in a copy. It is gone when the plugin closes, unless you add it."
            : "This look of a friend is not in your album.";
        ImGui.TextDisabled(AlbumUi.Shorten(text, ImGui.GetContentRegionAvail().X));
        Im.Tooltip.OnHover(text);
    }

    /// <summary> The look of a friend that the 3D page shows without a copy, or null. </summary>
    private SyncedLookEntry? LightlyShownFriendLook
        => _unsavedLookFolder == null ? null : GetFriendLook(_unsavedLookPhotoFolder);

    internal bool IsShowingFriendLook
        => LightlyShownFriendLook != null;

    internal string? GetFriendCopyProblem()
        => _isUsingFriendLook ? "The look is being read..."
            : !_dellow.Configuration.HasLookFolder ? "Choose a folder for your looks in the settings first."
            : null;

    /// <param name="onOpened"> Gets the folder of the copy before it is shown. </param>
    internal void ChangeShownFriendLook(Action<string> onOpened)
    {
        if (LightlyShownFriendLook is { } entry)
            OpenFriendCopy(entry, AlbumPage.Viewer, onOpened: onOpened);
    }

    /// <summary> The copy if something was changed in it. Otherwise, the files of the look are enough. </summary>
    private FriendCopy? GetChangedCopy(SyncedLookEntry entry)
        => _friendCopies.GetValueOrDefault(entry.Folder) is { IsChanged: true } copy ? copy : null;

    private FriendCopy? FindFriendCopy(string path)
        => _friendCopies.Values.FirstOrDefault(copy => string.Equals(copy.Path, path, StringComparison.OrdinalIgnoreCase));

    private void OpenFriendRace(IReadOnlyList<SyncedLookEntry> entries)
        => WithFriendCopies(entries, copies =>
        {
            if (copies.Length == 1)
            {
                OpenFriendCopy(copies[0].Entry, AlbumPage.Race);
                return;
            }

            _friendRaceLooks = Array.ConvertAll(copies, copy => new Snapshot(copy.Path));
            _page = AlbumPage.Race;
        });

    private const string FriendFilesPopupId = "FriendFiles";

    private void DrawFriendFilesPopup(SyncedLookEntry[] looks)
    {
        using var popup = ImRaii.Popup(FriendFilesPopupId);
        if (!popup)
            return;

        var flags = _isExportingLooks ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None;
        if (ImGui.Selectable("A character file for each look (.mcdf)", false, flags))
            AskWhereToExport(looks, ".mcdf", (path, file, progress) => _mcdfManager.WriteMcdfAsync(path, file, null, null, progress));
        Im.Tooltip.OnHover("For example for Brio or a sync plugin.");
        if (ImGui.Selectable("A Penumbra character pack for each look (.pcp)", false, flags))
            AskWhereToExport(looks, ".pcp", _pcpManager.WritePcpAsync);
        Im.Tooltip.OnHover("To import in Penumbra.");
        var isDirect = _dellow.ModExport.IsDirect;
        if (ImGui.Selectable(isDirect ? "Add a mod for each look to Penumbra" : "A mod for each look (.pmp)", false,
                IsExportingPmp ? ImGuiSelectableFlags.Disabled : flags))
        {
            if (isDirect)
                AddToPenumbra(looks);
            else
                AskWhereToExport(looks, ModTarget.Extension, _pmpExportManager.WritePmpAsync);
        }

        Im.Tooltip.OnHover("With the toggles that are chosen on the Export page.\n"
                           + (isDirect ? "To save files instead, turn off \"Straight into Penumbra\" there."
                               : "They can also go straight into Penumbra if you turn that on there."));
        ImGui.TextDisabled("The names of your friends are left out.");
    }

    /// <summary> What the file of a look is called. Only names that the user gave it are used. </summary>
    private string GetFriendFileName(SyncedLookEntry look)
        => GetOwnName(look) is { } name && !NamesPlayer(name, look.FullName) ? name
            : string.Create(CultureInfo.InvariantCulture, $"{UnnamedLook} {look.FirstSeenUtc.ToLocalTime():yyyy-MM-dd HH.mm.ss}");

    private void AskWhereToExport(SyncedLookEntry[] looks, string extension, Func<string, string, Action<float>, Task<string?>> write)
        => _dellow.FileDialogManager.OpenFolderDialog($"Where do you want to save the {looks.Length} files?", (isChosen, folder) =>
        {
            if (!isChosen || string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return;

            var named = Array.ConvertAll(looks, look => (Look: look, Name: GetFriendFileName(look)));
            ExportLooks(named, item => item.Name,
                (item, progress) => write(ReadFriendLookForExport(item.Look), ModTarget.GetFreeFile(folder, item.Name, extension), progress),
                count => $"Saved {count} of {looks.Length} looks in {folder}.");
        }, extension == ModTarget.Extension && _dellow.Configuration.ModFolder is { Length: > 0 } modFolder ? modFolder : null);

    private void AddToPenumbra(SyncedLookEntry[] looks)
        => ExportLooks(Array.ConvertAll(looks, look => (Look: look, Name: GetFriendFileName(look))), item => item.Name,
            (item, progress) => AddToPenumbraAsync(ReadFriendLookForExport(item.Look), item.Name, progress),
            count => $"Penumbra is adding {count} of {looks.Length} looks to your mods.");
}
