namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawSnapshotManagementPanel()
    {
        Im.Text("Snapshots"u8);
        ImGui.Separator();

        // The picture is as tall as the two rows of controls next to it.
        var previewSize = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y
                          + UiHelpers.GetLabeledIconButtonHeight() + ImGui.GetStyle().CellPadding.Y * 2;
        DrawSnapshotPreview(previewSize);
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            DrawSnapshotHeader();
            DrawActionButtons();
        }

        if (_selectedSnapshot != null && PluginUtil.IsInGpose())
            DrawSpawnButton(_selectedSnapshot);

        ImGui.Spacing();

        if (_selectedSnapshot != null)
            DrawHistoryTabs();
        else if (_snapshotList.Length > 0)
            Im.Text("Select a snapshot to manage."u8);
        else
            Im.Text(
                "No snapshots found. Select an actor and click 'Save Snapshot' to create one."u8
            );
    }

    private void DrawHistoryTabs()
    {
        using var tabBar = Im.TabBar.Begin("HistoryTabs"u8);
        if (!tabBar)
            return;

        var onHistoryTab = false;

        using (var tab = Im.TabBar.BeginItem("Glamourer"u8))
        {
            if (tab)
            {
                onHistoryTab = true;
                DrawHistoryList("Glamourer", _glamourerHistory.Entries);
            }
        }

        using (var tab = Im.TabBar.BeginItem("Customize+"u8))
        {
            if (tab)
            {
                onHistoryTab = true;
                DrawHistoryList("Customize+", _customizeHistory.Entries);
            }
        }

        using (var tab = Im.TabBar.BeginItem("Mods"u8))
        {
            if (tab)
                DrawModsTab();
        }

        using (var tab = Im.TabBar.BeginItem("PMP Export"u8))
        {
            if (tab)
                DrawPmpExportTab();
        }

        using (var tab = Im.TabBar.BeginItem("Character Export"u8))
        {
            if (tab)
                DrawCharacterExportTab();
        }

        if (onHistoryTab)
            DrawHistorySortTabButton();
    }
}
