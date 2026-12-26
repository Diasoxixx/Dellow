using Dalamud.Interface.Colors;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public sealed partial class ConfigWindow
{
    private void DrawPhotoSection()
    {
        Im.Text("Photos"u8);
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.TextWrapped("New photos in the album and on the Friends page are compressed. This does the same with the ones from before.");
        ImGui.Spacing();
        var isBusy = _storageTask != null;
        if (UiHelpers.ButtonEx("Compress Old Photos", isBusy
                ? "Wait until Dellow is finished with the current backup, restore or check."
                : "Makes the photo files of all looks and friends much smaller. They look the same, but single pixels change a bit.\n"
                  + "This cannot be undone. Hold Ctrl and click.", default, isBusy || !ImGui.GetIO().KeyCtrl))
            CompressPhotos();
    }

    private void CompressPhotos()
        => RunStorageTask("Compressing photos", "compress the photos", task =>
        {
            // Each person has a folder with looks on the Friends page.
            var friends = _dellow.SyncedLooks.Entries.Select(entry => entry.Folder);
            var looks = Directory.EnumerateDirectories(_configuration.WorkingDirectory).Where(path => File.Exists(SnapshotPaths.From(path).SnapshotFile))
                .Concat(friends).ToArray();
            var (count, saved, failed) = (0, 0L, 0);
            foreach (var (index, look) in looks.Index())
            {
                _storageCancellation.Token.ThrowIfCancellationRequested();
                task.Report(index / (float)looks.Length);
                // Also the ones of versions and of the other sides. The mod files are none of those.
                string[] files;
                try
                {
                    files = ((string[])[look, .. LookVersionPhotos.GetFolders(look), .. LookSidePhotos.Find(look)])
                        .Select(folder => SnapshotPaths.From(folder).PreviewFile).Where(File.Exists).ToArray();
                }
                catch (IOException)
                {
                    // It was removed in the meantime.
                    continue;
                }

                foreach (var file in files)
                    try
                    {
                        var difference = SnapshotPreviewService.CompressAsync(file).GetAwaiter().GetResult();
                        saved += difference;
                        count += difference > 0 ? 1 : 0;
                    }
                    catch (Exception ex)
                    {
                        ++failed;
                        PluginLog.Warning($"Could not compress the photo '{file}': {ex.Message}");
                    }
            }

            var text = count == 0 ? "All photos are compressed already." : $"{count} photos are smaller now and need {GetSizeText(saved)} less.";
            if (failed == 0)
                Notify.Success(text);
            else
                Notify.Warning($"{text}\n{failed} could not be changed.");
        });
}
