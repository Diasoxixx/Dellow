using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string PreviewPopupId = "SnapshotPreviewPopup";

    private readonly SnapshotPreviewCache _previewCache = new();
    private bool _previewSaveInProgress;

    private void DrawSnapshotPreview(float size)
    {
        var snapshot = _selectedSnapshot;
        var texture = snapshot == null ? null : _previewCache.Get(snapshot.FullName);

        if (texture == null)
        {
            var tooltip = snapshot == null
                ? "Select a snapshot to give it a preview picture."
                : _previewSaveInProgress
                    ? "Saving the preview picture..."
                    : "Add a preview picture.";
            if (UiHelpers.IconButton(FontAwesomeIcon.Camera, tooltip, new Vector2(size),
                    snapshot == null || _previewSaveInProgress))
                ImGui.OpenPopup(PreviewPopupId);
        }
        else
        {
            var topLeft = ImGui.GetCursorScreenPos();
            if (ImGui.InvisibleButton("##SnapshotPreview", new Vector2(size)) && !_previewSaveInProgress)
                ImGui.OpenPopup(PreviewPopupId);

            UiHelpers.DrawImageFitted(texture, topLeft, new Vector2(size));
            if (ImGui.IsItemHovered())
                UiHelpers.DrawImageTooltip(texture, "Click to change or remove this picture.");
        }

        DrawSnapshotPreviewPopup(snapshot, texture != null);
    }

    private void DrawSnapshotPreviewPopup(Snapshot? snapshot, bool hasPreview)
    {
        using var popup = ImRaii.Popup(PreviewPopupId);
        if (!popup || snapshot == null)
            return;

        var snapshotPath = snapshot.FullName;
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
    }

    private void SaveSnapshotPreview(string snapshotPath, Task save)
    {
        _previewSaveInProgress = true;
        _dellow.ExecuteTrackedTask("Saving picture", async _ =>
        {
            string? error = null;
            try
            {
                await save.ConfigureAwait(false);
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

                _previewCache.Invalidate(snapshotPath);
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
        if (!_dellow.Configuration.ReplacePictureWhenSaving
            && File.Exists(SnapshotPaths.From(snapshotPath).PreviewFile))
        {
            SnapshotPreviewService.Discard(picture);
            return;
        }

        try
        {
            await SnapshotPreviewService.SaveAsync(snapshotPath, picture).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The snapshot itself was saved, so this must not look like a failed snapshot.
            PluginLog.Error($"Failed to save the preview picture for '{snapshotPath}': {ex}");
            Notify.Warning($"The snapshot was saved, but its preview picture was not.\n{ex.Message}");
        }
    }

    private void RemoveSnapshotPreview(string snapshotPath)
    {
        try
        {
            SnapshotPreviewService.Delete(snapshotPath);
            // Queued because this frame may still draw the old picture.
            _dellow.QueueAction(() => _previewCache.Invalidate(snapshotPath));
        }
        catch (Exception ex)
        {
            Notify.Error($"Failed to remove the preview picture.\n{ex.Message}");
            PluginLog.Error($"Failed to remove the preview picture for '{snapshotPath}': {ex}");
        }
    }
}
