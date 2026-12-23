using Dellow.Common;
using Dellow.Features.Pmp;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawPmpExportButton()
    {
        if (_selectedSnapshot == null || _selectedSnapshotInfo == null || _pmpChangedItems == null)
            return;

        var selectedKeys = GetSelectedPmpItemKeys();
        var exportDisabled = selectedKeys.Count == 0 || _pmpExportManager.IsExporting;
        var tooltip = _pmpExportManager.IsExporting
            ? "An export is already in progress..."
            : "Export a PMP containing only the selected items.";

        // Full-width export action reads better than a short centered button in a wide panel.
        if (UiHelpers.DrawStretchedIconButtonWithText(FontAwesomeIcon.BoxOpen, "Export Selected to PMP",
                tooltip, exportDisabled))
        {
            var snapshotPath = _selectedSnapshot.FullName;
            var snapshotName = _selectedSnapshot.Name;
            var fileMapId = PmpSelectedFileMapId ?? _selectedSnapshotInfo.CurrentFileMapId;
            var glamourer = PmpSelectedGlamourerBase64;
            var resolvedFileMap = FileMapUtil.ResolveFileMap(_selectedSnapshotInfo, fileMapId);
            var resolvedFileSwaps = FileMapUtil.ResolveFileSwaps(_selectedSnapshotInfo, fileMapId);

            var selectedPaths = BuildSelectedPmpGamePaths(selectedKeys);
            var filesDirectory = SnapshotPaths.From(snapshotPath).FilesDirectory;
            var manipBase = FileMapUtil.ResolveManipulation(_selectedSnapshotInfo, fileMapId);

            _dellow.FileDialogManager.SaveFileDialog(
                "Export PMP",
                ".pmp",
                $"{snapshotName}.pmp",
                ".pmp",
                (status, path) =>
                {
                    if (!status || string.IsNullOrEmpty(path))
                        return;

                    Notify.Info($"Starting PMP export for '{snapshotName}'...");
                    _dellow.ExecuteTrackedTask("Exporting PMP", async task =>
                    {
                        var expandedPaths = PmpExportDependencyResolver.ExpandDependencies(
                            selectedPaths,
                            resolvedFileMap,
                            filesDirectory,
                            resolvedFileSwaps.Keys);
                        var filteredFileMap = resolvedFileMap
                            .Where(kvp => expandedPaths.Contains(kvp.Key))
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
                        var filteredFileSwaps = resolvedFileSwaps
                            .Where(kvp => expandedPaths.Contains(kvp.Key))
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
                        PluginLog.Debug(
                            $"[PMP] Exporting {filteredFileMap.Count} files and {filteredFileSwaps.Count} swaps " +
                            $"for {selectedKeys.Count} selected changed items.");
                        var filteredManip = await _snapshotChangedItemService
                            .FilterManipulationsAsync(manipBase, selectedKeys);
                        await _pmpExportManager.SnapshotToPMPAsync(snapshotPath, path, fileMapId,
                            filteredFileMap, filteredFileSwaps, filteredManip, true, glamourer, task.Report);
                    });
                },
                _dellow.Configuration.WorkingDirectory);
        }
    }

    private void DrawPmpToggleOptions()
    {
        var rebuildToggles = _dellow.Configuration.RebuildTogglesInPmp;
        if (Im.Checkbox("Recreate toggles", ref rebuildToggles))
        {
            _dellow.Configuration.RebuildTogglesInPmp = rebuildToggles;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Adds options to the mod that show and hide the parts of each piece of gear, also those that were hidden.\n"
            + "Options that swap whole files or textures cannot be recreated, since a snapshot only has the files that were in use.");

        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(!rebuildToggles);
        var showHidden = _dellow.Configuration.ShowHiddenPartsInPmp;
        if (Im.Checkbox("Start with everything visible", ref showHidden))
        {
            _dellow.Configuration.ShowHiddenPartsInPmp = showHidden;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Turns on every part when the mod is installed, instead of only those that were visible in the snapshot.\n"
            + "Parts that are alternatives to each other can overlap until you turn one of them off in Penumbra.");
    }

    private void SetAllPmpSelections(bool selected)
    {
        var keys = _pmpItemSelection.Keys.ToArray();
        foreach (var key in keys)
            _pmpItemSelection[key] = selected;
    }

    private HashSet<string> GetSelectedPmpItemKeys()
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in _pmpItemSelection)
            if (value)
                selected.Add(key);

        return selected;
    }

    private HashSet<string> BuildSelectedPmpGamePaths(HashSet<string> selectedKeys)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_pmpChangedItems == null)
            return paths;

        foreach (var key in selectedKeys)
        {
            if (!_pmpChangedItems.GamePathsByItemKey.TryGetValue(key, out var itemPaths))
                continue;

            foreach (var path in itemPaths)
                paths.Add(path);
        }

        return paths;
    }
}
