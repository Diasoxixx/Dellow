using Dellow.Common;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.MaterialFixes;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private SkinExport? _skinExport;
    private ItemMove? _itemMove;
    // Empty for the name of the look.
    private string _pmpModName = string.Empty;
    private string _pmpModNameLook = string.Empty;
    // Of the chosen version of the look.
    private SkinModParts _exportableSkin;

    private void DrawSkinExportButton()
    {
        if (_selectedSnapshot is not { } snapshot || _selectedSnapshotInfo == null || _pmpChangedItems == null)
            return;

        var entry = _pmpHistoryCombo.Selection;
        _skinExport ??= new SkinExport(_dellow);
        _skinExport.Draw(GetExportName(snapshot), $"{snapshot.FullName}|{entry?.Timestamp}|{entry?.FileMapId}", _exportableSkin, () => () => SnapshotMixer.ReadLookAsync(snapshot.FullName, entry),
            size: new Vector2(0f, UiHelpers.GetLabeledIconButtonHeight()));
    }

    private void DrawItemMoveButton()
    {
        if (_selectedSnapshot is not { } snapshot || _selectedSnapshotInfo == null || _pmpChangedItems == null)
            return;

        var entry = _pmpHistoryCombo.Selection;
        _itemMove ??= new ItemMove(_dellow);
        _itemMove.Draw(GetExportName(snapshot), $"{snapshot.FullName}|{entry?.Timestamp}|{entry?.FileMapId}",
            () => SnapshotMixer.ReadLookAsync(snapshot.FullName, entry), () =>
            {
                var bodies = new BodyLibrary(snapshot.FullName, _dellow.Configuration.WorkingDirectory,
                    _dellow.IpcManager.PenumbraGetModDirectory());
                return async changed =>
                {
                    var (looks, shownLook) = await SnapshotModelReader.ReadLooksAsync(snapshot.FullName, entry).ConfigureAwait(false);
                    return await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _snapshotChangedItemService, changed, looks,
                        shownLook, bodies).ConfigureAwait(false);
                };
            },
            size: new Vector2(0f, UiHelpers.GetLabeledIconButtonHeight()),
            saveProblem: _friendExport is not { Copy: null } ? null
                : "This look is not in your album, so it can get no new version. Save the piece as a mod, or add the look on the Friends page first.");
    }

    internal bool IsExportingPmp
        => _pmpExportManager.IsExporting;

    private void DrawPmpExportButton()
    {
        if (_selectedSnapshot == null || _selectedSnapshotInfo == null || _pmpChangedItems == null)
            return;

        var selectedKeys = GetSelectedPmpItemKeys();
        var exportDisabled = selectedKeys.Count == 0 || _pmpExportManager.IsExporting;
        var problem = _pmpExportManager.IsExporting
            ? "An export is already in progress..."
            : selectedKeys.Count == 0 ? "Select at least one item first." : null;
        var tooltip = problem ?? (_dellow.ModExport.IsDirect
            ? "Adds a mod with only the selected items to your mods in Penumbra."
            : "Export a PMP containing only the selected items.");

        // It fills the rest of the line, which reads better than a short centered button in a wide panel.
        var height = UiHelpers.GetLabeledIconButtonHeight();
        var width = ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X - ModExport.GetFolderButtonWidth(height);
        var isWanted = UiHelpers.DrawStretchedIconButtonWithText(FontAwesomeIcon.BoxOpen, PmpExportText,
            tooltip, exportDisabled, width);
        ImGui.SameLine();
        var toFolder = _dellow.ModExport.DrawFolderButton("Saves a mod (.pmp) with only the selected items, without asking where.", problem, height);
        if (isWanted || toFolder)
        {
            ExportPmpItems(_selectedSnapshot.FullName, ModExport.GetName(_pmpModName, GetExportName(_selectedSnapshot)), _selectedSnapshotInfo,
                PmpSelectedFileMapId ?? _selectedSnapshotInfo.CurrentFileMapId, PmpSelectedGlamourerBase64, _pmpChangedItems, selectedKeys, toFolder);
        }
    }

    /// <summary> Asks for a place if there is none, and makes a mod there out of the chosen items of a look. </summary>
    /// <param name="snapshotName"> What the mod is called, or the file at first. </param>
    /// <param name="toFolder"> Whether it goes into the folder for mods, without asking. </param>
    /// <param name="onCancelled"> Is called if the user closes the window for the place. </param>
    internal void ExportPmpItems(string snapshotPath, string snapshotName, SnapshotInfo info, string? fileMapId, string? glamourer,
        SnapshotChangedItemSet items, HashSet<string> selectedKeys, bool toFolder = false, Action? onCancelled = null)
    {
        _dellow.ModExport.Choose("Export PMP", snapshotName,
            target =>
            {
                Notify.Info($"Starting PMP export for '{snapshotName}'...");
                _dellow.ExecuteTrackedTask("Exporting PMP", async task =>
                {
                    using var file = target;
                    try
                    {
                        var paths = SnapshotPaths.From(snapshotPath);
                        var resolvedFileMap = FileMapUtil.ResolveFileMap(info, fileMapId);
                        var resolvedFileSwaps = FileMapUtil.ResolveFileSwaps(info, fileMapId);
                        MaterialFixStore.Apply(paths, resolvedFileMap, resolvedFileSwaps);
                        var selectedPaths = BuildSelectedPmpGamePaths(items, selectedKeys);
                        var manipBase = FileMapUtil.ResolveManipulation(info, fileMapId);
                        var filteredManip = await _snapshotChangedItemService
                            .FilterManipulationsAsync(manipBase, selectedKeys);
                        if (PenumbraMetaCodec.TryParse(manipBase, out var changes) && changes != null)
                            filteredManip = PmpExportDependencyResolver.AddModelParts(changes, filteredManip, selectedPaths, resolvedFileMap,
                                paths.FilesDirectory);
                        // Not every setting that the look needs belongs to something in the list, so everything also has the others.
                        if (items.AllItems.All(item => selectedKeys.Contains(item.Key)) && changes != null
                            && PenumbraMetaCodec.TryParse(filteredManip, out var chosen) && chosen != null)
                        {
                            var used = UnusedChanges.RemoveFrom(changes, resolvedFileMap.Keys.Concat(resolvedFileSwaps.Keys),
                                await _snapshotChangedItemService.GetWornGearAsync(glamourer),
                                await _snapshotChangedItemService.GetCustomizationFilterAsync(glamourer), GearSettings.ReadFromGame());
                            used.UnionWith(chosen);
                            filteredManip = used.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(used);
                        }

                        selectedPaths.UnionWith(PmpExportDependencyResolver.FindSkeletonFiles(
                            resolvedFileMap.Keys.Concat(resolvedFileSwaps.Keys), filteredManip));
                        var expandedPaths = PmpExportDependencyResolver.ExpandDependencies(
                            selectedPaths,
                            resolvedFileMap,
                            paths.FilesDirectory,
                            resolvedFileSwaps.Keys, out var leftOut);
                        var filteredFileMap = resolvedFileMap
                            .Where(kvp => expandedPaths.Contains(kvp.Key))
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
                        var filteredFileSwaps = resolvedFileSwaps
                            .Where(kvp => expandedPaths.Contains(kvp.Key))
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
                        PluginLog.Debug(
                            $"[PMP] Exporting {filteredFileMap.Count} files and {filteredFileSwaps.Count} swaps " +
                            $"for {selectedKeys.Count} selected changed items.");
                        await _pmpExportManager.SnapshotToPMPAsync(snapshotPath, target.Path, fileMapId,
                            filteredFileMap, filteredFileSwaps, filteredManip, true, glamourer, task.Report,
                            leftOut.Count == 0 ? null : "The skin that the clothes show is not in it. Choose it in the list as well if you want it.",
                            target.CompleteAsync);
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Error($"[PMP] Failed to prepare the export: {ex}");
                        Notify.Error($"PMP export failed: {ex.Message}");
                    }
                });
            },
            _dellow.Configuration.WorkingDirectory, toFolder, onCancelled: onCancelled);
    }

    /// <summary> Whether the mod goes straight into Penumbra, and what it is called. </summary>
    private void DrawPmpTargetOption()
    {
        _dellow.ModExport.DrawOption();
        if (_selectedSnapshot is not { } snapshot)
            return;

        // What was typed for one look does not fit another one.
        if (_pmpModNameLook != snapshot.FullName)
            (_pmpModName, _pmpModNameLook) = (string.Empty, snapshot.FullName);
        ImGui.SameLine();
        _dellow.ModExport.DrawName(ref _pmpModName, GetExportName(snapshot), ImGui.GetContentRegionAvail().X);
    }

    internal void DrawPmpToggleOptions()
    {
        var useInstalledMods = _dellow.Configuration.UseInstalledModsInPmp;
        if (Im.Checkbox("Options of installed mods", ref useInstalledMods))
        {
            _dellow.Configuration.UseInstalledModsInPmp = useInstalledMods;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "If you have a mod of this look installed, all its options for the exported items are added with their real names.\n"
            + "This includes options that swap models or textures, and can make the file a lot larger.\n"
            + "Ask the creators of the mods before you share the file.");

        ImGui.SameLine();
        var useOtherSaves = _dellow.Configuration.AddOtherSavesToPmp;
        if (Im.Checkbox("Versions from other saves", ref useOtherSaves))
        {
            _dellow.Configuration.AddOtherSavesToPmp = useOtherSaves;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Searches all your looks for the same gear with other options, and adds what it finds.\n"
            + "Save a character again after a change to collect more versions.");

        var rebuildToggles = _dellow.Configuration.RebuildTogglesInPmp;
        if (Im.Checkbox("Recreate toggles", ref rebuildToggles))
        {
            _dellow.Configuration.RebuildTogglesInPmp = rebuildToggles;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Adds options to the mod that show and hide the parts of each piece of gear and each weapon, also those that were hidden.\n"
            + "Dances and emotes with music get an option that turns it on and off.\n"
            + "Options that swap whole files can only come from installed mods or from other saves.");

        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(!rebuildToggles);
        var showHidden = _dellow.Configuration.ShowHiddenPartsInPmp;
        if (Im.Checkbox("Start with everything visible", ref showHidden))
        {
            _dellow.Configuration.ShowHiddenPartsInPmp = showHidden;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
            "Turns on every part when the mod is installed, instead of only those that were visible in the look.\n"
            + "Parts that are alternatives to each other can overlap until you turn one of them off in Penumbra.");

        var splitPieces = _dellow.Configuration.SplitPiecesInPmp;
        if (Im.Checkbox("Toggles for every piece", ref splitPieces))
        {
            _dellow.Configuration.SplitPiecesInPmp = splitPieces;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Also adds options for pieces that the mod has no toggle for, such as a belt or a choker.\n"
            + "This only works for pieces that are separate in the model, and it changes the exported copy of the model.");
    }

    private void SetAllPmpSelections(bool selected)
    {
        if (_pmpChangedItems == null)
            return;

        foreach (var item in _pmpChangedItems.Categories.SelectMany(FindPmpItems))
            _pmpItemSelection[item.Key] = selected;
    }

    private HashSet<string> GetSelectedPmpItemKeys()
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in _pmpItemSelection)
            if (value)
                selected.Add(key);

        return selected;
    }

    private static HashSet<string> BuildSelectedPmpGamePaths(SnapshotChangedItemSet items, HashSet<string> selectedKeys)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in selectedKeys)
        {
            if (!items.GamePathsByItemKey.TryGetValue(key, out var itemPaths))
                continue;

            foreach (var path in itemPaths)
                paths.Add(path);
        }

        return paths;
    }
}
