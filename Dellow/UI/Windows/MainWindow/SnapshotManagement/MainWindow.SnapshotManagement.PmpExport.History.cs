using Dellow.Common;
using Dellow.Features.Pmp;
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
                var filtered = await FindPmpItemsAsync(gamePaths, manipulations, resolvedFileMap, filesDirectory, glamourerBase64);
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

    /// <summary> The modded things of a look that the character shows or uses. </summary>
    internal async Task<SnapshotChangedItemSet> FindPmpItemsAsync(IReadOnlyCollection<string> gamePaths, string manipulations,
        IReadOnlyDictionary<string, string> files, string? filesDirectory, string? glamourer)
    {
        var service = _snapshotChangedItemService;
        var wornItems = await service.GetWornItemsAsync(glamourer).ConfigureAwait(false);
        var effects = LeftoverEffects.FromGame(wornItems, manipulations);
        var leftover = effects.Find(files, filesDirectory);
        var result = await service.BuildChangedItemsAsync(gamePaths.Where(path => !leftover.Contains(path)), manipulations, files, filesDirectory).ConfigureAwait(false);
        effects.Assign(result);
        var worn = await service.GetEquippedItemKeysAsync(glamourer).ConfigureAwait(false);
        var customization = await service.GetCustomizationFilterAsync(glamourer).ConfigureAwait(false);
        var overrides = await service.GetCustomizationKeysFromManipulationsAsync(manipulations, customization).ConfigureAwait(false);
        return service.FilterToItemKeys(result, worn, customization, overrides, wornItems);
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
