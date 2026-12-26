using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> The photos next to the versions of a look. </summary>
public partial class MainWindow
{
    // Nobody wants photos of a version that the mouse only passed by.
    private const long VersionPhotoRestMs = 500;

    private (string Folder, long Since, int Frame) _restedVersion;

    /// <summary> Draws the photo of a version at the start of its row. Pointing at it shows it larger, from all sides. </summary>
    private void DrawVersionPhoto(string snapshotPath, GlamourerHistoryEntry version, float size)
    {
        var folder = LookVersionPhotos.GetFolder(snapshotPath, version);
        var photo = _previewCache.Get(folder);
        var topLeft = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton($"##Photo{version.Timestamp}", new Vector2(size)) && photo != null)
            ShowLargePhoto(folder, string.IsNullOrEmpty(version.Description) ? Path.GetFileName(snapshotPath) : version.Description);
        AlbumUi.DrawPicture(photo, topLeft, new Vector2(size));
        if (!ImGui.IsItemHovered())
            return;

        var isWaiting = _dellow.SyncedLookPhotographer.IsWaiting(folder);
        _previewCache.DrawTooltip(folder, isWaiting ? "The photos of this version are being taken..." : photo != null ? "Click to see it large." : string.Empty);
        var (frame, now) = (ImGui.GetFrameCount(), Environment.TickCount64);
        var since = _restedVersion.Folder == folder && _restedVersion.Frame >= frame - 1 ? _restedVersion.Since : now;
        _restedVersion = (folder, since, frame);
        if (now - since >= VersionPhotoRestMs && _dellow.Configuration.Photo.AddsSidesToAlbum && _albumSidesTried.Add((folder, version.Timestamp)))
            _dellow.SyncedLookPhotographer.AddOfVersion(snapshotPath, version);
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
                    var folder = LookVersionPhotos.GetFolder(look.FullName, version);
                    LookVersionPhotos.TryDelete(look.FullName, version);
                    // Otherwise, it would come back by itself.
                    LookSidePhotos.Decline(folder);
                    ForgetPhotos(folder);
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
