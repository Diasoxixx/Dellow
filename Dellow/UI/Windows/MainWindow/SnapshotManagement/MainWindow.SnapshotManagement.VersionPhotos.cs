using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> The photos next to the versions of a look. </summary>
public partial class MainWindow
{
    private const float LargeVersionPhoto = 320f;

    /// <summary> Draws the photo of a version at the start of its row. Pointing at it shows it larger. </summary>
    private void DrawVersionPhoto(string snapshotPath, GlamourerHistoryEntry version, float size)
    {
        var photo = _previewCache.Get(LookVersionPhotos.GetFolder(snapshotPath, version));
        AlbumUi.DrawPicture(photo, ImGui.GetCursorScreenPos(), new Vector2(size));
        ImGui.Dummy(new Vector2(size));
        if (photo == null || !ImGui.IsItemHovered())
            return;

        var large = photo.Size * (LargeVersionPhoto * ImGuiHelpers.GlobalScale / Math.Max(photo.Width, photo.Height));
        using var tooltip = ImRaii.Tooltip();
        AlbumUi.DrawPicture(photo, ImGui.GetCursorScreenPos(), large);
        ImGui.Dummy(large);
    }

    private void DrawVersionPhotoMenu(Snapshot look, GlamourerHistoryEntry version)
    {
        ImGui.Separator();
        if (LookVersionPhotos.Exists(look.FullName, version))
        {
            if (ImGui.Selectable("Use its photo for the look"))
                UseVersionPhoto(look.FullName, version);
            if (ImGui.Selectable("Remove its photo"))
                // This frame may still draw it.
                _dellow.QueueAction(() =>
                {
                    LookVersionPhotos.TryDelete(look.FullName, version);
                    _previewCache.Invalidate(LookVersionPhotos.GetFolder(look.FullName, version));
                });
            return;
        }

        if (ImGui.Selectable("Take its photo in 3D"))
            _dellow.ModelViewerWindow.TakePhotosOf(look.FullName, [version]);
        Im.Tooltip.OnHover("Shows this version on the 3D page and takes its photo there. Nobody has to wear it.");
        if (ImGui.Selectable("Take photos of all versions without one"))
            _dellow.ModelViewerWindow.TakePhotosOf(look.FullName,
                _glamourerHistory.Entries.Where(entry => !LookVersionPhotos.Exists(look.FullName, entry)).Reverse().ToArray());
        Im.Tooltip.OnHover("Shows one version after the other on the 3D page. This takes a few seconds for each.");
    }

    private void UseVersionPhoto(string snapshotPath, GlamourerHistoryEntry version)
    {
        var photo = SnapshotPaths.From(LookVersionPhotos.GetFolder(snapshotPath, version)).PreviewFile;
        SaveSnapshotPreview(snapshotPath, SnapshotPreviewService.SaveFromImageFileAsync(snapshotPath, photo));
    }
}
