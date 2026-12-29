using Dalamud.Interface.Colors;
using Dellow.Common;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.MaterialFixes;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Dellow.UI.Windows;

namespace Dellow.UI;

/// <summary> The button and window that make a mod out of single parts of a look, for the Friends page and the 3D viewer. </summary>
internal sealed class PartsExport(MainWindow window)
{
    public const string ButtonText = "Export parts...";

    private const string PopupId = "Export parts##PartsExport";

    /// <summary> What can be exported of a look. </summary>
    private sealed record State(string Path, SnapshotInfo Info, GlamourerHistoryEntry? Version, SnapshotChangedItemSet Items);

    private readonly HashSet<string> _chosen = new(StringComparer.OrdinalIgnoreCase);
    private Task<State>? _reading;
    private string _readKey = string.Empty;
    private string _search = string.Empty;

    /// <param name="name"> What the file is called at first if it has several parts. One part gives the file its own name. </param>
    /// <param name="key"> Changes when another look or version is shown. </param>
    /// <param name="findPath"> Gives the folder of the look. Is called in the background after the click. </param>
    /// <param name="version"> The version of the look, or null for the newest one. </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    /// <param name="openPage"> Opens the look on the Export page, or null if there is no button for that. </param>
    public void Draw(string name, string key, Func<string> findPath, GlamourerHistoryEntry? version, string? problem = null, Vector2 size = default,
        Action? openPage = null, bool isPageBusy = false)
    {
        using var id = ImRaii.PushId("PartsExport");
        if (AlbumUi.Button(ButtonText, FontAwesomeIcon.BoxOpen,
                problem ?? "Makes a mod for Penumbra with only the parts that you choose, such as the shoes or the hair. The look stays as it is.",
                size, disabled: problem != null))
        {
            _readKey = key;
            _reading = Task.Run(() => ReadAsync(findPath(), version));
            _search = string.Empty;
            _chosen.Clear();
            ImGui.OpenPopup(PopupId);
        }

        using var popup = ImRaii.Popup(PopupId);
        if (!popup)
            return;

        if (_readKey != key || _reading == null)
            ImGui.CloseCurrentPopup();
        else if (_reading.IsFaulted)
            Im.Text($"The look could not be read.\n{_reading.Exception!.InnerException?.Message}");
        else if (!_reading.IsCompletedSuccessfully)
            UiHelpers.DrawLoadingText("Reading the look...");
        else
            DrawChoices(name, _reading.Result, openPage, isPageBusy);
    }

    private void DrawChoices(string name, State state, Action? openPage, bool isPageBusy)
    {
        var width = 420f * ImGuiHelpers.GlobalScale;
        if (state.Items.AllItems.Count == 0)
        {
            Im.Text("This look has no modded parts."u8);
            return;
        }

        Im.Text("What the mod should have"u8);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##Search", "Search for gear, an emote...", ref _search, 100);
        var groups = state.Items.Categories.Select(group => (Name: MainWindow.GetPmpCategoryName(group.Category), Items: group.Items
                .Where(item => LookSearch.HasAllWords($"{item.Name} {item.AdditionalData} {MainWindow.GetPmpCategoryName(group.Category)}", _search)).ToArray()))
            .Where(group => group.Items.Length > 0).ToArray();

        using (var list = ImRaii.Child("##Parts", new Vector2(width, ImGui.GetFrameHeightWithSpacing() * 11f), true))
        {
            if (list)
            {
                foreach (var (group, items) in groups)
                    DrawGroup(group, items);
                if (groups.Length == 0)
                    Im.Text("Nothing is called like that."u8);
            }
        }

        var problem = window.IsExportingPmp ? "An export is already in progress..."
            : _chosen.Count == 0 ? "Choose at least one part first."
            : null;
        var count = _chosen.Count;
        if (AlbumUi.Button($"Save {(count == 0 ? "" : count == 1 ? "1 part " : $"{count} parts ")}as a mod (.pmp)...###SaveParts", FontAwesomeIcon.FileExport,
                problem ?? "A mod for Penumbra with only these parts and the files that belong to them.", disabled: problem != null))
        {
            var chosen = state.Items.AllItems.Where(item => _chosen.Contains(item.Key)).ToArray();
            window.ExportPmpItems(state.Path, PathSanitizer.SanitizeFileSystemName(chosen.Length == 1 ? chosen[0].Name : name, "Look"), state.Info,
                state.Version?.FileMapId ?? state.Info.CurrentFileMapId, state.Version?.GlamourerString, state.Items,
                new HashSet<string>(_chosen, StringComparer.OrdinalIgnoreCase));
            ImGui.CloseCurrentPopup();
        }

        if (openPage == null)
            return;

        ImGui.SameLine();
        if (AlbumUi.Button("More options...", FontAwesomeIcon.SlidersH,
                "Opens this look on the Export page. There you can choose which toggles the mod gets, and export the skin or the whole character.",
                disabled: isPageBusy))
        {
            openPage();
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawGroup(string name, SnapshotChangedItem[] items)
    {
        using var id = ImRaii.PushId(name);
        var isAll = items.All(item => _chosen.Contains(item.Key));
        if (ImGui.Checkbox($"{name} ({items.Length})", ref isAll))
            foreach (var item in items)
                Choose(item, isAll);

        using var indent = ImRaii.PushIndent();
        foreach (var item in items)
        {
            var isChosen = _chosen.Contains(item.Key);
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
                _chosen.Add(item.Key);
            else
                _chosen.Remove(item.Key);
        }
    }

    private async Task<State> ReadAsync(string path, GlamourerHistoryEntry? wanted)
    {
        var paths = SnapshotPaths.From(path);
        var info = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false)
                   ?? throw new InvalidDataException("The list of files is missing.");
        var (_, version) = await SnapshotModelReader.ReadLooksAsync(path, wanted).ConfigureAwait(false);
        var fileMapId = version?.FileMapId ?? info.CurrentFileMapId;
        var files = FileMapUtil.ResolveFileMap(info, fileMapId);
        var swaps = FileMapUtil.ResolveFileSwaps(info, fileMapId);
        MaterialFixStore.Apply(paths, files, swaps);
        var gamePaths = files.Keys.Concat(swaps.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var items = await window.FindPmpItemsAsync(gamePaths, FileMapUtil.ResolveManipulation(info, fileMapId), files, paths.FilesDirectory,
            version?.GlamourerString).ConfigureAwait(false);
        return new State(path, info, version, items);
    }
}
