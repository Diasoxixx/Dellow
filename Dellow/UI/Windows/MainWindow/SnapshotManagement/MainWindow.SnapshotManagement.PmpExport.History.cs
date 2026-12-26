using Dellow.Common;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.MaterialFixes;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawPmpHistorySelector()
    {
        EnsurePmpHistorySelection();

        ImGui.AlignTextToFramePadding();
        // Beside its name, there is not enough room for an entry in a small window.
        var isNarrow = ImGui.GetContentRegionAvail().X < NarrowExportWidth * ImGuiHelpers.GlobalScale;
        Im.Text("Source"u8);
        if (!isNarrow)
            ImGui.SameLine();

        var preview = _pmpHistoryCombo.Selection != null
            ? _pmpHistoryCombo.PreviewLabel
            : "Select a Glamourer entry";
        _pmpHistoryCombo.Draw("##PmpHistoryEntry", preview, ImGui.GetContentRegionAvail().X);

        Im.Tooltip.OnHover($"{preview}\n\nGlamourer history entry whose mods and equipped items are listed.");
    }

    private void EnsurePmpHistorySelection()
    {
        var entries = _glamourerHistory.Entries;
        if (entries.Count == 0)
        {
            _pmpHistoryCombo.SetSelection(null);
            return;
        }

        var current = _pmpHistoryCombo.Selection;
        if (current != null && entries.Any(e => ReferenceEquals(e, current)))
            return;

        var fallback = entries.LastOrDefault(e => !string.IsNullOrWhiteSpace(e.GlamourerString)) ?? entries[^1];
        _pmpHistoryCombo.SetSelection(fallback);
    }

    private void RequestPmpChangedItemsBuild()
    {
        if (_selectedSnapshotInfo == null)
            return;

        var fileMapId = PmpSelectedFileMapId ?? _selectedSnapshotInfo.CurrentFileMapId;
        var glamourerBase64 = PmpSelectedGlamourerBase64;
        var resolvedFileMap = FileMapUtil.ResolveFileMap(_selectedSnapshotInfo, fileMapId);
        var resolvedFileSwaps = FileMapUtil.ResolveFileSwaps(_selectedSnapshotInfo, fileMapId);

        if (_selectedSnapshot != null)
            MaterialFixStore.Apply(SnapshotPaths.From(_selectedSnapshot.FullName), resolvedFileMap, resolvedFileSwaps);
        var gamePaths = resolvedFileMap.Keys.Concat(resolvedFileSwaps.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var manipulations = FileMapUtil.ResolveManipulation(_selectedSnapshotInfo, fileMapId);
        var filesDirectory = _selectedSnapshot == null
            ? null
            : SnapshotPaths.From(_selectedSnapshot.FullName).FilesDirectory;
        _exportableSkin = SkinModWriter.Find(gamePaths);
        _pmpIsBuilding = true;
        _pmpBuildError = null;
        _pmpChangedItems = null;
        _pmpItemSelection.Clear();
        var buildToken = ++_pmpBuildToken;

        _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                var result = await _snapshotChangedItemService.BuildChangedItemsAsync(gamePaths, manipulations,
                    resolvedFileMap, filesDirectory);
                var allowedKeys = await _snapshotChangedItemService.GetEquippedItemKeysAsync(glamourerBase64);
                var customizationFilter =
                    await _snapshotChangedItemService.GetCustomizationFilterAsync(glamourerBase64);
                var customizationOverrides =
                    await _snapshotChangedItemService.GetCustomizationKeysFromManipulationsAsync(
                        manipulations,
                        customizationFilter);
                var filtered = _snapshotChangedItemService.FilterToItemKeys(result, allowedKeys, customizationFilter,
                    customizationOverrides, await _snapshotChangedItemService.GetWornItemsAsync(glamourerBase64));
                _dellow.QueueAction(() =>
                {
                    if (buildToken != _pmpBuildToken)
                        return;

                    ApplyPmpChangedItems(filtered);
                    _pmpIsBuilding = false;
                });
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Failed to build the list of modded items: {ex}");
                _dellow.QueueAction(() =>
                {
                    if (buildToken != _pmpBuildToken)
                        return;

                    _pmpBuildError = $"Failed to build item list: {ex.Message}";
                    _pmpIsBuilding = false;
                });
            }
        });
    }

    private void ApplyPmpChangedItems(SnapshotChangedItemSet items)
    {
        _pmpChangedItems = items;
        _pmpSearch = string.Empty;
        _pmpItemSelection.Clear();
        foreach (var item in items.AllItems)
            _pmpItemSelection[item.Key] = false;
    }
}
