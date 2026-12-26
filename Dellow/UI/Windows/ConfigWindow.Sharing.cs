using Dalamud.Interface.Colors;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Keeps files that several looks have only once. </summary>
public sealed partial class ConfigWindow
{
    private void DrawSharingSection()
    {
        Im.Text("Same Files in Several Looks"u8);
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.TextWrapped("New looks share the mod files that another look has already. This does the same with the looks from before.");
        ImGui.Spacing();
        var isBusy = _storageTask != null;
        if (UiHelpers.ButtonEx("Free Up Space", isBusy
                ? "Wait until Dellow is finished with the current backup, restore or check."
                : "Keeps only one copy on the disk of each file that several looks have. Nothing changes for the looks, and each one can still be deleted alone.\n"
                  + "The folders still show their old size in Windows, but the disk has more free space.", default, isBusy))
            ShareFiles();
    }

    private void ShareFiles()
        => RunStorageTask("Freeing up space", "free up space", task =>
        {
            var result = SharedLookFiles.ShareAll(_configuration.WorkingDirectory, _dellow.SnapshotFileService.BlockChanges, task.Report,
                _storageCancellation.Token);
            if (result.Count == 0)
                Notify.Info("There is nothing to free up. No file is there twice, or the disk cannot share files.");
            else
                Notify.Success($"{result.Count} files are shared between looks now. That freed {GetSizeText(result.Size)}.");
        });
}
