using Dalamud.Interface.Colors;
using Dellow.Common;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.MaterialFixes;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Dellow.UI.Windows;

namespace Dellow.UI;

/// <summary> The button and window that make a mod out of single parts of a look, for the Friends page and the 3D viewer. </summary>
internal sealed class PartsExport(Dellow dellow, MainWindow window)
{
    public const string ButtonText = "Export parts...";

    private const string PopupId = "Export parts##PartsExport";

    /// <summary> What can be exported of a look. </summary>
    internal sealed record State(string Path, SnapshotInfo Info, GlamourerHistoryEntry? Version, SnapshotChangedItemSet Items);

    private readonly HashSet<string> _chosen = new(StringComparer.OrdinalIgnoreCase);
    private Task<State>? _reading;
    private string _readKey = string.Empty;
    private string _search = string.Empty;
    private string _modName = string.Empty;
    // Set after the window for the folder, which closes the popup.
    private bool _opensAgain;

    private Configuration Configuration
        => dellow.Configuration;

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
            _reading = Task.Run(() => ReadAsync(window, findPath(), version));
            (_search, _modName) = (string.Empty, string.Empty);
            _chosen.Clear();
            ImGui.OpenPopup(PopupId);
        }

        if (_opensAgain)
            ImGui.OpenPopup(PopupId);
        _opensAgain = false;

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
        var foldSize = ImGui.GetFrameHeight();
        ImGui.SetNextItemWidth(width - foldSize - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##Search", "Search for gear, an emote...", ref _search, 100);
        ImGui.SameLine();
        DrawFoldAll(state);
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

        var chosen = state.Items.AllItems.Where(item => _chosen.Contains(item.Key)).ToArray();
        var usualName = GetUsualName(name, chosen);
        dellow.ModExport.DrawOption();
        dellow.ModExport.DrawName(ref _modName, usualName, width);
        // The same settings as on the Export page, for everyone who does not want to go there.
        if (ImGui.TreeNodeEx("Toggles and versions"))
        {
            window.DrawPmpToggleOptions();
            ImGui.TreePop();
        }

        var problem = window.IsExportingPmp ? "An export is already in progress..."
            : _chosen.Count == 0 ? "Choose at least one part first."
            : null;
        var count = _chosen.Count;
        var countText = count == 0 ? string.Empty : count == 1 ? "1 part " : $"{count} parts ";
        var isWanted = AlbumUi.Button(dellow.ModExport.IsDirect ? $"Add {countText}to Penumbra###SaveParts" : $"Save {countText}as a mod (.pmp)...###SaveParts", FontAwesomeIcon.FileExport,
            problem ?? "A mod for Penumbra with only these parts and the files that belong to them.", disabled: problem != null);
        ImGui.SameLine();
        var toFolder = dellow.ModExport.DrawFolderButton("Saves a mod (.pmp) with only these parts, without asking where.", problem,
            onFolderClosed: () => _opensAgain = true);
        if (isWanted || toFolder)
        {
            window.ExportPmpItems(state.Path, ModExport.GetName(_modName, usualName), state.Info,
                state.Version?.FileMapId ?? state.Info.CurrentFileMapId, state.Version?.GlamourerString, state.Items,
                new HashSet<string>(_chosen, StringComparer.OrdinalIgnoreCase), toFolder);
            ImGui.CloseCurrentPopup();
        }

        if (openPage == null)
            return;

        if (AlbumUi.Button("More options...", FontAwesomeIcon.SlidersH,
                "Opens this look on the Export page. There you can choose which toggles the mod gets, and export the skin or the whole character.",
                disabled: isPageBusy))
        {
            openPage();
            ImGui.CloseCurrentPopup();
        }
    }

    private static string GetUsualName(string name, SnapshotChangedItem[] chosen)
        => chosen.Length switch
        {
            1 => chosen[0].Name,
            // Several mods with that name could not be told apart.
            > 1 when name == MainWindow.UnnamedLook => $"{chosen[0].Name} and {chosen.Length - 1} more",
            _ => name
        };

    /// <summary> The button that folds up all kinds of parts, or opens them again. </summary>
    private void DrawFoldAll(State state)
    {
        var names = state.Items.Categories.Select(group => MainWindow.GetPmpCategoryName(group.Category)).ToArray();
        var isAnyOpen = names.Any(name => !Configuration.FoldedPartGroups.Contains(name));
        if (!AlbumUi.IconButton(isAnyOpen ? FontAwesomeIcon.AngleDoubleUp : FontAwesomeIcon.AngleDoubleDown,
                isAnyOpen ? "Fold everything up" : "Open everything", disabled: _search.Length > 0))
            return;

        if (isAnyOpen)
            Configuration.FoldedPartGroups.UnionWith(names);
        else
            Configuration.FoldedPartGroups.ExceptWith(names);
        Configuration.Save();
    }

    /// <returns> Whether the parts of this kind are shown. </returns>
    private bool DrawFold(string name)
    {
        // What the search finds is always shown.
        var isSearching = _search.Length > 0;
        var isOpen = isSearching || !Configuration.FoldedPartGroups.Contains(name);
        if (AlbumUi.IconButton(isOpen ? FontAwesomeIcon.AngleDown : FontAwesomeIcon.AngleRight, isOpen ? $"Fold up {name}" : $"Open {name}",
                AlbumButton.Plain, isSearching))
        {
            if (isOpen)
                Configuration.FoldedPartGroups.Add(name);
            else
                Configuration.FoldedPartGroups.Remove(name);
            Configuration.Save();
        }

        return isOpen;
    }

    private void DrawGroup(string name, SnapshotChangedItem[] items)
    {
        const int allChosen = 0b11;
        const int someChosen = 0b01;

        using var id = ImRaii.PushId(name);
        var isOpen = DrawFold(name);
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        var count = items.Count(item => _chosen.Contains(item.Key));
        var state = count == 0 ? 0 : count == items.Length ? allChosen : someChosen;
        if (ImGui.CheckboxFlags($"{name} ({(count == 0 ? string.Empty : $"{count} of ")}{items.Length})###All", ref state, allChosen))
            foreach (var item in items)
                Choose(item, state == allChosen);
        if (!isOpen)
            return;

        // Below the box of the whole kind.
        using var indent = ImRaii.PushIndent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X, false);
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

    /// <summary> Reads what can be exported. Not for the main thread. </summary>
    /// <param name="wanted"> The version of the look, or null for the newest one. </param>
    internal static async Task<State> ReadAsync(MainWindow window, string path, GlamourerHistoryEntry? wanted)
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
