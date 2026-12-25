using Dalamud.Interface.Colors;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawHistoryTabs()
    {
        if (_selectedSnapshotError != null)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            Im.TextWrapped(_selectedSnapshotError);
            return;
        }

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

        if (onHistoryTab)
            DrawHistorySortTabButton();
    }
}
