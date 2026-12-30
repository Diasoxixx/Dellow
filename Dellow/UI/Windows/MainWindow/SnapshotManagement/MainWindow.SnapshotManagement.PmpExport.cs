using Dalamud.Interface.Colors;
using Dellow.UI;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string PmpFileExportText = "Export Selected to PMP";
    private const string PmpDirectExportText = "Add Selected to Penumbra";

    private string PmpExportText
        => _dellow.ModExport.IsDirect ? PmpDirectExportText : PmpFileExportText;

    private void DrawPmpExportTab()
    {
        using (var warningColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
        {
            Im.TextWrapped(
                "PMP export is experimental. Please report issues on GitHub.");
        }

        ImGui.Spacing();
        if (!DrawLookSelection("Select a look to export."))
            return;

        DrawPmpSelectionToolbar();
        DrawPmpCategorySelection();
        ImGui.Separator();

        // Reserve footer for separator, toggle options and export button without guessing oversized multiples of FrameHeight.
        var buttonLines = GetPmpButtonLines();
        var footerHeight = UiHelpers.GetLabeledIconButtonHeight() * buttonLines
                           + ImGui.GetStyle().ItemSpacing.Y * (6 + buttonLines)
                           + ImGui.GetFrameHeight() * 5
                           + 1f * ImGuiHelpers.GlobalScale;
        var listHeight = Math.Max(0f, ImGui.GetContentRegionAvail().Y - footerHeight);

        using (var listRegion = Im.Child.Begin("PmpItemsRegion", new Vector2(0, listHeight), false,
                   WindowFlags.NoScrollbar))
        {
            if (listRegion)
                DrawPmpCategoryTabs();
        }

        ImGui.Separator();
        ImGui.Spacing();
        DrawPmpToggleOptions();
        DrawPmpTargetOption();
        DrawSkinExportButton();
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < AlbumUi.GetButtonWidth(ItemMove.ButtonText, FontAwesomeIcon.ExchangeAlt))
            ImGui.NewLine();
        DrawItemMoveButton();
        ImGui.SameLine();
        // The texts would be cut off in a narrow window.
        if (ImGui.GetContentRegionAvail().X < GetPmpExportButtonWidth())
            ImGui.NewLine();
        DrawPmpExportButton();
    }

    private float GetPmpExportButtonWidth()
        => AlbumUi.GetButtonWidth(PmpExportText, FontAwesomeIcon.BoxOpen) + ImGui.GetStyle().ItemSpacing.X
           + ModExport.GetFolderButtonWidth(UiHelpers.GetLabeledIconButtonHeight());

    /// <summary> How many lines the buttons below the list need. In a narrow window, they are below each other. </summary>
    private int GetPmpButtonLines()
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var room = ImGui.GetContentRegionAvail().X;
        var (lines, used) = (1, AlbumUi.GetButtonWidth(SkinExport.ButtonText, FontAwesomeIcon.FileExport));
        foreach (var width in new[] { AlbumUi.GetButtonWidth(ItemMove.ButtonText, FontAwesomeIcon.ExchangeAlt), GetPmpExportButtonWidth() })
            if (used + spacing + width > room)
                (lines, used) = (lines + 1, width);
            else
                used += spacing + width;
        return lines;
    }

    /// <summary> Lets the person pick a version of the look, and starts to read what is modded in it. </summary>
    private bool DrawLookVersionSelection(string noSnapshotText)
    {
        if (_selectedSnapshot != null && _selectedSnapshotError != null)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            Im.TextWrapped(_selectedSnapshotError);
            return false;
        }

        if (_selectedSnapshotInfo == null || _selectedSnapshot == null)
        {
            Im.Text(_selectedSnapshot == null ? noSnapshotText : "Reading the look...");
            return false;
        }

        DrawPmpHistorySelector();
        ImGui.Spacing();

        if (_pmpNeedsRebuild && !_pmpIsBuilding)
        {
            _pmpNeedsRebuild = false;
            RequestPmpChangedItemsBuild();
        }

        return true;
    }

    /// <summary> Draws the selection of a history entry. Returns whether its modded items are known. </summary>
    private bool DrawLookSelection(string noSnapshotText)
    {
        if (!DrawLookVersionSelection(noSnapshotText))
            return false;

        if (_pmpIsBuilding)
        {
            UiHelpers.DrawLoadingText("Building item list...");
            return false;
        }

        if (!string.IsNullOrEmpty(_pmpBuildError))
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            Im.TextWrapped(_pmpBuildError);
            return false;
        }

        if (_pmpChangedItems == null || _pmpChangedItems.AllItems.Count == 0)
        {
            Im.Text("No modded items found for this history entry."u8);
            return false;
        }

        return true;
    }
}
