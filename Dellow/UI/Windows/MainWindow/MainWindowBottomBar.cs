using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

internal static class MainWindowBottomBar
{
    public static void Draw(Dellow dellow, IActiveSnapshotManager activeSnapshotManager, string wearingText, Action? showWorn,
        (string Tooltip, Action Run)? wayBack, (string Tooltip, Action Run)? keep)
    {
        if (AlbumUi.IconButton(FontAwesomeIcon.FolderOpen,
                $"Choose the folder of your looks\nNow: {dellow.Configuration.WorkingDirectory}"))
            dellow.FileDialogManager.OpenFolderDialog(
                "Where do you want to save your looks?",
                (status, path) =>
                {
                    if (!status || string.IsNullOrEmpty(path) || !Directory.Exists(path))
                        return;
                    dellow.Configuration.WorkingDirectory = path;
                    dellow.Configuration.Save();
                    Notify.Success("The album now shows the looks of this folder.");
                    dellow.InvokeSnapshotsUpdated();
                }
            );

        ImGui.SameLine();
        const string revertText = "Take everything off";
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var revertX = ImGui.GetContentRegionMax().X - AlbumUi.GetButtonWidth(revertText, FontAwesomeIcon.Undo);
        const string backText = "Go back";
        var backX = wayBack == null ? revertX : revertX - AlbumUi.GetButtonWidth(backText, FontAwesomeIcon.StepBackward) - spacing;
        const string keepText = "Keep it";
        var keepX = keep == null ? backX : backX - AlbumUi.GetButtonWidth(keepText, FontAwesomeIcon.Save) - spacing;
        // Long names must not cover the button on the left, or what is running.
        var room = keepX - ImGui.GetCursorPosX() - spacing;
        var shownText = AlbumUi.Shorten(wearingText, dellow.RunningTasks.Any(task => task.IsVisible) ? room / 2f : room);
        var textX = keepX - ImGui.CalcTextSize(shownText).X - spacing;
        DrawRunningTasks(dellow, ImGui.GetWindowPos().X + textX - spacing);

        if (wearingText.Length > 0)
        {
            ImGui.SetCursorPosX(textX);
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(shownText);
            if (showWorn != null && ImGui.IsItemHovered())
            {
                // A line below the text shows that it can be clicked.
                var (left, right) = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
                ImGui.GetWindowDrawList().AddLine(left with { Y = right.Y }, right, ImGui.GetColorU32(ImGuiCol.TextDisabled));
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsItemClicked())
                    showWorn();
            }

            var tooltip = string.Join('\n', new[] { shownText != wearingText ? wearingText : null, showWorn != null ? "Click to see this look in your album." : null }.OfType<string>());
            if (tooltip.Length > 0)
                Im.Tooltip.OnHover(tooltip);
            ImGui.SameLine();
        }

        if (keep is { } keepLook)
        {
            ImGui.SetCursorPosX(keepX);
            if (AlbumUi.Button(keepText, FontAwesomeIcon.Save, keepLook.Tooltip))
                keepLook.Run();
            ImGui.SameLine();
        }

        if (wayBack is { } back)
        {
            ImGui.SetCursorPosX(backX);
            if (AlbumUi.Button(backText, FontAwesomeIcon.StepBackward, back.Tooltip))
                back.Run();
            ImGui.SameLine();
        }

        ImGui.SetCursorPosX(revertX);
        var isDisabled = !activeSnapshotManager.HasActiveSnapshots;
        if (AlbumUi.Button(revertText, FontAwesomeIcon.Undo,
                isDisabled ? "Nobody wears one of your looks." : "Give everyone their own look back.", disabled: isDisabled))
            activeSnapshotManager.RevertAllSnapshots();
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
