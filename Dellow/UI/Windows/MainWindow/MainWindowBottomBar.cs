using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

internal static class MainWindowBottomBar
{
    public static void Draw(Dellow dellow, IActiveSnapshotManager activeSnapshotManager)
    {
        var workingDirectory = dellow.Configuration.WorkingDirectory;

        const float selectorWidthPercentage = 0.4f;

        var totalSelectorWidth = ImGui.GetContentRegionAvail().X * selectorWidthPercentage;
        var buttonSize = new Vector2(ImGui.GetFrameHeight());
        var itemSpacing = ImGui.GetStyle().ItemSpacing.X;
        var inputWidth = totalSelectorWidth - buttonSize.X - itemSpacing;

        ImGui.SetNextItemWidth(inputWidth);
        Im.Input.Text(
            "##SnapshotsFolder",
            ref workingDirectory,
            flags: InputTextFlags.ReadOnly
        );

        ImGui.SameLine();

        if (
            UiHelpers.IconButton(
                FontAwesomeIcon.Folder,
                "Select Snapshots Folder",
                buttonSize,
                false
            )
        )
            dellow.FileDialogManager.OpenFolderDialog(
                "Where do you want to save your snaps?",
                (status, path) =>
                {
                    if (!status || string.IsNullOrEmpty(path) || !Directory.Exists(path))
                        return;
                    dellow.Configuration.WorkingDirectory = path;
                    dellow.Configuration.Save();
                    Notify.Success("Working directory updated.");
                    dellow.InvokeSnapshotsUpdated();
                }
            );

        ImGui.SameLine();

        var revertButtonText = "Revert All";
        var revertPadding = ImGui.GetStyle().FramePadding.X * 2 + 16f * ImGuiHelpers.GlobalScale;
        var revertButtonWidth = Im.Font.CalculateSize(revertButtonText).X + revertPadding;
        var revertButtonSize = new Vector2(revertButtonWidth, 0);
        var isRevertDisabled = !activeSnapshotManager.HasActiveSnapshots;

        var buttonPosX = ImGui.GetWindowContentRegionMax().X - revertButtonSize.X;
        DrawRunningTasks(dellow, ImGui.GetWindowPos().X + buttonPosX - itemSpacing);
        ImGui.SetCursorPosX(buttonPosX);

        using var d = ImRaii.Disabled(isRevertDisabled);
        if (Im.Button(revertButtonText, revertButtonSize)) activeSnapshotManager.RevertAllSnapshots();
        Im.Tooltip.OnHover(
            HoveredFlags.AllowWhenDisabled,
            isRevertDisabled
                ? "No snapshots are currently active."
                : "Revert all currently applied snapshots."
        );
    }

    private static void DrawRunningTasks(Dellow dellow, float rightEdge)
    {
        var tasks = dellow.RunningTasks.Where(task => task.IsVisible).ToArray();
        if (tasks.Length == 0)
            return;

        // Cut off instead of drawn over the button when the window is narrow.
        var topLeft = ImGui.GetCursorScreenPos();
        ImGui.PushClipRect(topLeft, new Vector2(rightEdge, topLeft.Y + ImGui.GetFrameHeight()), true);
        using (ImRaii.Group())
        {
            UiHelpers.DrawRunningTask(tasks[0]);
            if (tasks.Length > 1)
            {
                ImGui.SameLine();
                Im.Text($"+{tasks.Length - 1} more");
            }
        }

        ImGui.PopClipRect();
        if (tasks.Length > 1)
            Im.Tooltip.OnHover(string.Join('\n', tasks.Select(task => $"{task.Label} {task.Status}")));
        ImGui.SameLine();
    }
}
