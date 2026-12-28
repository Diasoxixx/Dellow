using System.Threading;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using TerraFX.Interop.Windows;

namespace Dellow.UI.Windows;

/// <summary> Takes photos of what is shown in 3D, for the album, the Friends page or as a file. </summary>
public sealed partial class ModelViewerWindow
{
    private const string PhotoButtonText = "Take photo";
    private const string PhotoPopupId = "New photo##ModelViewer";

    /// <summary> A photo that nobody has decided about yet. </summary>
    /// <param name="Look"> The look that is on it, or null for an outfit that is not saved. </param>
    /// <param name="Folder"> Where the photo of the look belongs. People who are only shown have no place for it. </param>
    private sealed record NewPhoto(Task<IDalamudTextureWrap> Picture, Snapshot? Look, string Name, string? Folder)
    {
        public bool CanBeUsed
            => !HasAllSides && (Look == null || Folder != null);

        /// <summary> Whether it is several photos next to each other, which would be too small in the album. </summary>
        public bool HasAllSides { get; init; }

        /// <summary> The version that is on it, if the look is in the album and has several of them. </summary>
        public GlamourerHistoryEntry? Version { get; init; }

        /// <summary> Whether the look has a photo already. Asked in the background, because the disk could need a moment. </summary>
        public Task<bool> ReplacesOld { get; } = Folder == null ? Task.FromResult(false)
            : Task.Run(() => File.Exists(SnapshotPaths.From(Folder).PreviewFile));
    }

    private NewPhoto? _photo;
    private bool _wantsPhoto;
    // Becomes the photo of the outfit in the lab once that is saved.
    private Task<IDalamudTextureWrap>? _labPhoto;
    // Waits for the file dialog of "Save as...".
    private NewPhoto? _photoForDialog;

    /// <summary> On top of the picture, so that it is at the same place in every page. </summary>
    private void DrawPhotoButton(Vector2 topLeft, Vector2 area)
    {
        var margin = 8f * ImGuiHelpers.GlobalScale;
        var size = new Vector2(AlbumUi.GetButtonWidth(PhotoButtonText, FontAwesomeIcon.Camera), ImGui.GetFrameHeight());
        if (area.X < size.X + margin * 2f || area.Y < size.Y + margin * 2f)
            return;

        ImGui.SetCursorScreenPos(topLeft + new Vector2(area.X - size.X - margin, margin));
        if (AlbumUi.Button(PhotoButtonText, FontAwesomeIcon.Camera, "Take a photo of what you see here. You can use it as the photo of the look.",
                size, disabled: _needsDrawing))
            // Not now, because the picture that is on the screen in this frame would be thrown away.
            _wantsPhoto = true;
    }

    /// <summary> Has to come before the picture is given to ImGui, which only uses it at the end of the frame. </summary>
    private void TakePhoto()
    {
        _wantsPhoto = false;
        DiscardPhoto();
        // The outfit in the lab is not what the character has on in the album.
        var look = _labCharacter == null || _labChoices.Count == 0 ? GetSnapshot() : null;
        try
        {
            var picture = DrawPhoto();
            var folder = look == null ? null : _mainWindow.GetPhotoFolder(look);
            _photo = new NewPhoto(picture, look, look?.Name ?? $"{_labCharacter?.Name} outfit", folder)
            {
                Version = folder != null && folder == look?.FullName && _looks.Count > 1 ? _chosenLook ?? _looks[^1] : null
            };
            ImGui.OpenPopup(PhotoPopupId);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] Could not take a photo: {ex}");
            Notify.Error($"Could not take a photo.\n{ex.Message}");
        }
    }

    private void DrawPhotoPopup()
    {
        if (_photo is not { } photo)
            return;

        ImGui.SetNextWindowPos(ImGui.GetWindowViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f));
        using var popup = ImRaii.PopupModal(PhotoPopupId, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings);
        if (!popup)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var width = 380f * scale;
        if (photo.Picture.IsFaulted)
        {
            AlbumUi.DrawMessage($"The photo did not work: {photo.Picture.Exception?.InnerException?.Message}");
        }
        else if (!photo.Picture.IsCompletedSuccessfully)
        {
            // The window is centered once, so it must have its full height before the photo is there.
            var top = ImGui.GetCursorPosY();
            UiHelpers.DrawLoadingText("Taking the photo...");
            ImGui.Dummy(new Vector2(width, Math.Max(0f, width - (ImGui.GetCursorPosY() - top))));
        }
        else
        {
            var picture = photo.Picture.Result;
            var size = picture.Size * Math.Min(width / picture.Width, width / picture.Height);
            var topLeft = ImGui.GetCursorScreenPos() + new Vector2((width - size.X) / 2f, 0f);
            AlbumUi.DrawPicture(picture, topLeft, size);
            ImGui.Dummy(new Vector2(width, size.Y));
        }

        ImGui.Spacing();
        ImGui.TextUnformatted(AlbumUi.Shorten(photo.HasAllSides ? photo.Name : !photo.CanBeUsed ? $"A photo of {photo.Name}"
            : photo.Look == null ? "Use this photo for the new look?"
            : $"Use this as the photo of {photo.Look.Name}?", width));
        if (photo.HasAllSides)
            ImGui.TextDisabled("Copy it, or keep it as a picture.");
        else if (!photo.CanBeUsed)
            ImGui.TextDisabled("They are not in your album.");
        else if (photo.Look == null)
            ImGui.TextDisabled("It is added when you save the new look.");
        else if (photo.ReplacesOld is { IsCompletedSuccessfully: true, Result: true })
            ImGui.TextDisabled("It replaces the photo that the look has now.");

        var isReady = photo.Picture.IsCompletedSuccessfully;
        if (!photo.HasAllSides && AlbumUi.Button("Use as photo", FontAwesomeIcon.Check,
                photo.CanBeUsed ? string.Empty : "Save them to your album first, or keep this photo as a picture.",
                new Vector2(width, 38f * scale), AlbumButton.Primary, !isReady || !photo.CanBeUsed))
        {
            UsePhoto(photo);
            ImGui.CloseCurrentPopup();
        }

        if (photo is { Version: { } version, Folder: { } versionFolder }
            && AlbumUi.Button("Use for this version only", FontAwesomeIcon.History,
                $"Shows it next to \"{GetName(version)}\" under Versions. The photo of the look stays.", new Vector2(width, 0f), disabled: !isReady))
        {
            _photo = null;
            // This frame still draws the picture.
            _dellow.QueueAction(() => _mainWindow.SaveSnapshotPreview(LookVersionPhotos.GetFolder(versionFolder, version),
                LookVersionPhotos.SaveAsync(versionFolder, version, photo.Picture)));
            ImGui.CloseCurrentPopup();
        }

        var third = new Vector2((width - ImGui.GetStyle().ItemSpacing.X * 2f) / 3f, 0f);
        if (AlbumUi.Button("Copy", FontAwesomeIcon.Copy, "Then you can paste it, for example in a chat.", third, disabled: !isReady))
        {
            CopyPhoto(photo);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Save", FontAwesomeIcon.Save,
                $"Keep it as a picture on your computer, in {PhotoFiles.GetFolder(_dellow.Configuration.Photo)}", third, disabled: !isReady))
        {
            SavePhotoToFolder(photo);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Save as...", null, "Choose where to keep it.", third, disabled: !isReady))
        {
            SavePhotoToFile(photo);
            ImGui.CloseCurrentPopup();
        }

        if (AlbumUi.Button("Cancel", null, size: new Vector2(width, 0f)))
        {
            DiscardPhoto();
            ImGui.CloseCurrentPopup();
        }
    }

    private void UsePhoto(NewPhoto photo)
    {
        _photo = null;
        if (photo.Folder is not { } folder)
        {
            DiscardLabPhoto();
            _labPhoto = photo.Picture;
            return;
        }

        // This frame still draws the picture.
        _dellow.QueueAction(() => _mainWindow.SaveSnapshotPreview(folder,
            SnapshotPreviewService.SaveAsync(folder, photo.Picture)));
    }

    private void SavePhotoToFile(NewPhoto photo)
    {
        _photo = null;
        // There is only one file dialog at a time. One that was replaced never answers, so its photo is let go here.
        DiscardPhotoForDialog();
        _photoForDialog = photo;
        var extension = PhotoFiles.GetExtension(_dellow.Configuration.Photo.SavesSmallFiles);
        _dellow.FileDialogManager.SaveFileDialog("Save photo", "Large and exact{.png},Small{.jpg}", photo.Name + extension, extension, (isChosen, path) =>
        {
            if (_photoForDialog != photo)
                return;

            _photoForDialog = null;
            if (!isChosen || string.IsNullOrEmpty(path))
            {
                SnapshotPreviewService.Discard(photo.Picture);
                return;
            }

            _dellow.ExecuteTrackedTask("Saving photo", async _ =>
            {
                try
                {
                    await SnapshotPreviewService.SaveToFileAsync(path, photo.Picture,
                        path.EndsWith(PhotoFiles.GetExtension(true), StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                    Notify.Success("Photo saved.");
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Viewer] Could not save a photo: {ex}");
                    Notify.Error($"Could not save the photo.\n{ex.Message}");
                }
            });
        });
    }

    private void CopyPhoto(NewPhoto photo)
    {
        _photo = null;
        _dellow.ExecuteTrackedTask("Copying photo", async _ =>
        {
            try
            {
                using var picture = await photo.Picture.ConfigureAwait(false);
                await Svc.TextureReadback.CopyToClipboardAsync(picture, photo.Name, true).ConfigureAwait(false);
                Notify.Success("The photo was copied. You can paste it now.");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] Could not copy a photo: {ex}");
                Notify.Error($"Could not copy the photo.\n{ex.Message}");
            }
        });
    }

    private void SavePhotoToFolder(NewPhoto photo)
    {
        _photo = null;
        var folder = PhotoFiles.GetFolder(_dellow.Configuration.Photo);
        var isSmall = _dellow.Configuration.Photo.SavesSmallFiles;
        _dellow.ExecuteTrackedTask("Saving photo", async _ =>
        {
            try
            {
                var path = await PhotoFiles.SaveAsync(folder, photo.Name, photo.Picture, isSmall).ConfigureAwait(false);
                Notify.Success($"Photo saved as {Path.GetFileName(path)}.");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] Could not save a photo: {ex}");
                Notify.Error($"Could not save the photo.\n{ex.Message}");
            }
        });
    }

    private void DiscardPhoto()
    {
        if (_photo is not { } photo)
            return;

        _photo = null;
        _dellow.QueueAction(() => SnapshotPreviewService.Discard(photo.Picture));
    }

    private void DiscardPhotoForDialog()
    {
        if (_photoForDialog is { } photo)
            SnapshotPreviewService.Discard(photo.Picture);
        _photoForDialog = null;
    }

    private void DiscardLabPhoto()
    {
        if (_labPhoto != null)
            SnapshotPreviewService.Discard(_labPhoto);
        _labPhoto = null;
    }

    /// <summary> Keeps a picture on the graphics card for as long as it is copied, even if it is thrown away in the meantime. </summary>
    private sealed unsafe class RenderedPicture : IDalamudTextureWrap
    {
        private nint _view;

        public RenderedPicture(nint view, int width, int height)
        {
            ((IUnknown*)view)->AddRef();
            (_view, Width, Height) = (view, width, height);
        }

        public ImTextureID Handle
            => new(_view);

        public int Width { get; }
        public int Height { get; }

        public void Dispose()
        {
            var view = Interlocked.Exchange(ref _view, 0);
            if (view != 0)
                ((IUnknown*)view)->Release();
        }
    }
}
