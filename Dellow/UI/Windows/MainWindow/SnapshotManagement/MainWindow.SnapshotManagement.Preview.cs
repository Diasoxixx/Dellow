using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string PreviewPopupId = "SnapshotPreviewPopup";

    private readonly SnapshotPreviewCache _previewCache = new();
    private bool _previewSaveInProgress;

    private void DrawSnapshotPreviewPopup(Snapshot? snapshot, bool hasPreview)
    {
        using var popup = ImRaii.Popup(PreviewPopupId);
        if (!popup || snapshot == null)
            return;

        var snapshotPath = snapshot.FullName;
        if (hasPreview && ImGui.Selectable("Show Large"))
            ShowLargePhoto(snapshotPath, snapshot.Name);
        if (ImGui.Selectable("Take Picture"))
            SaveSnapshotPreview(snapshotPath, SnapshotPreviewService.SaveFromGameScreenAsync(snapshotPath));
        Im.Tooltip.OnHover(
            "Uses the square in the middle of the game screen.\nPlugin windows are left out, but the game's own UI is not.");

        if (ImGui.Selectable("Choose Image..."))
            _dellow.FileDialogManager.OpenFileDialog(
                "Choose Preview Picture",
                "Images{.png,.jpg,.jpeg,.bmp}",
                (status, path) =>
                {
                    if (status && path.Count > 0)
                        SaveSnapshotPreview(snapshotPath,
                            SnapshotPreviewService.SaveFromImageFileAsync(snapshotPath, path[0]));
                },
                1);

        if (hasPreview && ImGui.Selectable("Remove Picture"))
            RemoveSnapshotPreview(snapshotPath);
        if (ImGui.Selectable(hasPreview ? "Take a New 3D Photo" : "Take a 3D Photo"))
            _dellow.ModelViewerWindow.TakePhotosOf([snapshotPath], hasPreview);
        Im.Tooltip.OnHover("Shows the look on the 3D page and takes its photos there, from all sides. Nobody has to wear it.\n"
                           + "The settings of the Friends page and the photo tools of the 3D page say where the camera is and how many there are.");
        var hasSides = LookSidePhotos.Find(snapshotPath).Length > 0;
        if (hasPreview && _dellow.Configuration.Photo.View.GetValid().SideCount > 1
            && ImGui.Selectable(hasSides ? "Take the Other Sides Again" : "Take Pictures of the Other Sides"))
        {
            LookSidePhotos.TryDelete(snapshotPath);
            _dellow.QueueAction(() => ForgetPhotos(snapshotPath));
            _dellow.SyncedLookPhotographer.AddOfAlbum(snapshotPath, true);
        }

        if (hasPreview)
            Im.Tooltip.OnHover("Your picture stays the first one. The others are taken in 3D, in the background.");
        if (hasSides && ImGui.Selectable("Remove the Pictures of the Other Sides"))
        {
            LookSidePhotos.Decline(snapshotPath);
            _dellow.QueueAction(() => ForgetPhotos(snapshotPath));
        }

        if (hasPreview)
            return;

        ImGui.Separator();
        if (ImGui.Selectable("Take 3D Photos of All Looks Without One"))
            _dellow.ModelViewerWindow.TakePhotosOf(GetLooksWithoutPicture());
        Im.Tooltip.OnHover("Shows one look after the other on the 3D page and takes their photos. This takes a few seconds for each.\n"
                           + "The background, pose and photo tools that you chose there are used for all of them.");
    }

    internal string[] GetLookPaths()
        => Array.ConvertAll(_snapshotList, item => item.Value.FullName);

    private string[] GetLooksWithoutPicture()
        => _snapshotList.Select(item => item.Value.FullName).Where(path => !File.Exists(SnapshotPaths.From(path).PreviewFile)).ToArray();

    internal void ShowNewPicture(string snapshotPath)
    {
        ForgetPhotos(snapshotPath);
        _previewCache.AnyPreviews = true;
    }

    internal void SaveSnapshotPreview(string snapshotPath, Task save)
    {
        _previewSaveInProgress = true;
        // Without a picture before, the look may have been one that should have none.
        var isFirst = !File.Exists(SnapshotPaths.From(snapshotPath).PreviewFile);
        _dellow.ExecuteTrackedTask("Saving picture", async _ =>
        {
            string? error = null;
            try
            {
                await save.ConfigureAwait(false);
                if (isFirst)
                    LookSidePhotos.TryForgetDecline(snapshotPath);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                PluginLog.Error($"Failed to save the preview picture for '{snapshotPath}': {ex}");
            }

            _dellow.QueueAction(() =>
            {
                _previewSaveInProgress = false;
                if (error != null)
                {
                    Notify.Error($"Failed to save the preview picture.\n{error}");
                    return;
                }

                ForgetPhotos(snapshotPath);
                _previewCache.AnyPreviews = true;
                Notify.Success("Preview picture saved.");
            });
        });
    }

    /// <summary> Taken right away, because the character may look different once the snapshot is saved. </summary>
    private Task<IDalamudTextureWrap>? StartAutomaticPicture(ICharacter character)
    {
        if (!_dellow.Configuration.TakePictureWhenSaving)
            return null;

        try
        {
            var picture = SnapshotPreviewService.TryCaptureCharacter(character);
            if (picture == null)
                PluginLog.Information("No preview picture was taken because the character is not on screen.");
            return picture;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Failed to take the preview picture: {ex}");
            return null;
        }
    }

    private async Task SaveAutomaticPictureAsync(string snapshotPath, Task<IDalamudTextureWrap> picture)
    {
        try
        {
            if (await LookVersionPhotos.SaveNewestAsync(snapshotPath, await picture.ConfigureAwait(false)).ConfigureAwait(false) is { } folder)
                _dellow.QueueAction(() => _previewCache.Invalidate(folder));
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Failed to save the picture of the new version of '{snapshotPath}': {ex}");
        }

        if (!_dellow.Configuration.ReplacePictureWhenSaving
            && File.Exists(SnapshotPaths.From(snapshotPath).PreviewFile))
        {
            SnapshotPreviewService.Discard(picture);
            return;
        }

        try
        {
            await SnapshotPreviewService.SaveAsync(snapshotPath, picture).ConfigureAwait(false);
            // They show what the character had on before.
            LookSidePhotos.TryDeleteOld(snapshotPath);
        }
        catch (Exception ex)
        {
            // The snapshot itself was saved, so this must not look like a failed snapshot.
            PluginLog.Error($"Failed to save the preview picture for '{snapshotPath}': {ex}");
            Notify.Warning($"The look was saved, but its preview picture was not.\n{ex.Message}");
        }
    }

    private void RemoveSnapshotPreview(string snapshotPath)
    {
        try
        {
            SnapshotPreviewService.Delete(snapshotPath);
            // Otherwise, a new one would be taken by itself.
            LookSidePhotos.Decline(snapshotPath);
            // Queued because this frame may still draw the old picture.
            _dellow.QueueAction(() => ForgetPhotos(snapshotPath));
        }
        catch (Exception ex)
        {
            Notify.Error($"Failed to remove the preview picture.\n{ex.Message}");
            PluginLog.Error($"Failed to remove the preview picture for '{snapshotPath}': {ex}");
        }
    }
}
