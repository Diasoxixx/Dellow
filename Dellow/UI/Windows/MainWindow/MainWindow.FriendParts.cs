using Dalamud.Interface.Colors;
using Dellow.Common;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.MaterialFixes;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> The buttons on the Friends page that make a mod out of single parts of a look. </summary>
public partial class MainWindow
{
    private const string FriendPartsPopup = "Export parts##FriendParts";

    /// <summary> What can be exported of a look. </summary>
    private sealed record FriendParts(string Path, SnapshotInfo Info, GlamourerHistoryEntry? Version, SnapshotChangedItemSet Items);

    private readonly HashSet<string> _chosenFriendParts = new(StringComparer.OrdinalIgnoreCase);
    private ItemMove? _friendItemMove;
    private Task<FriendParts>? _friendParts;
    private string? _friendPartsFolder;
    private string _friendPartsSearch = string.Empty;

    private void DrawFriendPartButtons(SyncedLookEntry look, string? problem, Vector2 size)
    {
        using var id = ImRaii.PushId("FriendParts");
        if (AlbumUi.Button("Export parts...", FontAwesomeIcon.BoxOpen,
                problem ?? "Makes a mod for Penumbra with only the parts that you choose, such as the shoes or the hair. The look is not added to your album.",
                size, disabled: problem != null))
        {
            _friendPartsFolder = look.Folder;
            _friendParts = Task.Run(() => ReadFriendPartsAsync(look));
            _friendPartsSearch = string.Empty;
            _chosenFriendParts.Clear();
            ImGui.OpenPopup(FriendPartsPopup);
        }

        DrawFriendPartsPopup(look);
        ImGui.SameLine();

        // Nothing is read before the click. Both ways to the files then use the same copy of the list.
        var path = new Lazy<Task<string>>(() => Task.Run(() => ReadFriendLookForExport(look)));
        _friendItemMove ??= new ItemMove(_dellow);
        const string moveText = "Move to another item...";
        _friendItemMove.Draw("Look", look.Folder, async () => await SnapshotMixer.ReadLookAsync(await path.Value.ConfigureAwait(false)).ConfigureAwait(false),
            () =>
            {
                var (workingDirectory, modDirectory) = (_dellow.Configuration.WorkingDirectory, _dellow.IpcManager.PenumbraGetModDirectory());
                return async changed =>
                {
                    var folder = await path.Value.ConfigureAwait(false);
                    var (looks, shownLook) = await SnapshotModelReader.ReadLooksAsync(folder, null).ConfigureAwait(false);
                    return await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _snapshotChangedItemService, changed, looks, shownLook,
                        new BodyLibrary(folder, workingDirectory, modDirectory)).ConfigureAwait(false);
                };
            }, problem, size: size, saveProblem: "This look is not in your album, so it can get no new version. Save the piece as a mod, or add the look to your album first.",
            text: AlbumUi.GetButtonWidth(moveText, FontAwesomeIcon.ExchangeAlt) <= size.X ? moveText : "Move a piece...");
    }

    private void DrawFriendPartsPopup(SyncedLookEntry look)
    {
        using var popup = ImRaii.Popup(FriendPartsPopup);
        if (!popup)
            return;

        if (_friendPartsFolder != look.Folder || _friendParts == null)
            ImGui.CloseCurrentPopup();
        else if (_friendParts.IsFaulted)
            Im.Text($"The look could not be read.\n{_friendParts.Exception!.InnerException?.Message}");
        else if (!_friendParts.IsCompletedSuccessfully)
            UiHelpers.DrawLoadingText("Reading the look...");
        else
            DrawFriendParts(look, _friendParts.Result);
    }

    private void DrawFriendParts(SyncedLookEntry look, FriendParts parts)
    {
        var width = 420f * ImGuiHelpers.GlobalScale;
        if (parts.Items.AllItems.Count == 0)
        {
            Im.Text("This look has no modded parts."u8);
            return;
        }

        Im.Text("What the mod should have"u8);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##Search", "Search for gear, an emote...", ref _friendPartsSearch, 100);
        var groups = parts.Items.Categories.Select(group => (Name: GetPmpCategoryName(group.Category), Items: group.Items
                .Where(item => LookSearch.HasAllWords($"{item.Name} {item.AdditionalData} {GetPmpCategoryName(group.Category)}", _friendPartsSearch)).ToArray()))
            .Where(group => group.Items.Length > 0).ToArray();

        using (var list = ImRaii.Child("##Parts", new Vector2(width, ImGui.GetFrameHeightWithSpacing() * 11f), true))
        {
            if (list)
            {
                foreach (var (name, items) in groups)
                    DrawFriendPartGroup(name, items);
                if (groups.Length == 0)
                    Im.Text("Nothing is called like that."u8);
            }
        }

        var problem = _pmpExportManager.IsExporting ? "An export is already in progress..."
            : _chosenFriendParts.Count == 0 ? "Choose at least one part first."
            : null;
        var count = _chosenFriendParts.Count;
        if (AlbumUi.Button($"Save {(count == 0 ? "" : count == 1 ? "1 part " : $"{count} parts ")}as a mod (.pmp)...###SaveParts", FontAwesomeIcon.FileExport,
                problem ?? "A mod for Penumbra with only these parts and the files that belong to them.", disabled: problem != null))
        {
            // One part gives the file its name. The name of the friend is never in it.
            var chosen = parts.Items.AllItems.Where(item => _chosenFriendParts.Contains(item.Key)).ToArray();
            ExportPmpItems(parts.Path, chosen.Length == 1 ? PathSanitizer.SanitizeFileSystemName(chosen[0].Name, "Look") : "Look", parts.Info,
                parts.Version?.FileMapId ?? parts.Info.CurrentFileMapId, parts.Version?.GlamourerString, parts.Items,
                new HashSet<string>(_chosenFriendParts, StringComparer.OrdinalIgnoreCase));
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (AlbumUi.Button("More options...", FontAwesomeIcon.SlidersH,
                "Opens this look on the Export page. There you can choose which toggles the mod gets, and export the skin or the whole character.",
                disabled: _isUsingFriendLook))
        {
            ExportFriendLook(look);
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawFriendPartGroup(string name, SnapshotChangedItem[] items)
    {
        using var id = ImRaii.PushId(name);
        var isAll = items.All(item => _chosenFriendParts.Contains(item.Key));
        if (ImGui.Checkbox($"{name} ({items.Length})", ref isAll))
            foreach (var item in items)
                Choose(item, isAll);

        using var indent = ImRaii.PushIndent();
        foreach (var item in items)
        {
            var isChosen = _chosenFriendParts.Contains(item.Key);
            if (ImGui.Checkbox($"{item.Name}##{item.Key}", ref isChosen))
                Choose(item, isChosen);
            if (string.IsNullOrWhiteSpace(item.AdditionalData))
                continue;

            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            Im.Text(item.AdditionalData);
        }

        void Choose(SnapshotChangedItem item, bool isWanted)
        {
            if (isWanted)
                _chosenFriendParts.Add(item.Key);
            else
                _chosenFriendParts.Remove(item.Key);
        }
    }

    private async Task<FriendParts> ReadFriendPartsAsync(SyncedLookEntry entry)
    {
        var path = ReadFriendLookForExport(entry);
        var paths = SnapshotPaths.From(path);
        var info = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false)
                   ?? throw new InvalidDataException("The list of files is missing.");
        var (_, version) = await SnapshotModelReader.ReadLooksAsync(path, null).ConfigureAwait(false);
        var fileMapId = version?.FileMapId ?? info.CurrentFileMapId;
        var files = FileMapUtil.ResolveFileMap(info, fileMapId);
        var swaps = FileMapUtil.ResolveFileSwaps(info, fileMapId);
        MaterialFixStore.Apply(paths, files, swaps);
        var gamePaths = files.Keys.Concat(swaps.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var items = await FindPmpItemsAsync(gamePaths, FileMapUtil.ResolveManipulation(info, fileMapId), files, paths.FilesDirectory,
            version?.GlamourerString).ConfigureAwait(false);
        return new FriendParts(path, info, version, items);
    }

    /// <summary> Lists where the files of a look are, without copying them. Not for the main thread. </summary>
    /// <returns> The look, which stays until the plugin closes, since an export can need it for a while. </returns>
    private string ReadFriendLookForExport(SyncedLookEntry entry)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        lock (_friendExportFolders)
            _friendExportFolders.Add(folder);
        var (look, files) = ReadFriendLook(entry);
        return _snapshotFileService.ReadUnsavedSyncedLook(look, files, folder);
    }
}
