using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Everything that makes the picture a good photo: colors, blur, shape and size. </summary>
public sealed partial class ModelViewerWindow
{
    private const string PhotoToolsText = "Photo tools";

    private PhotoPanel? _photoPanel;
    private PhotoSettings? _photoSettings;
    private bool _photoSettingsChanged;
    private bool _showsPhotoTools;

    private PhotoEffects? _photoEffects;
    // The game does not say how far away its character is, so only the background behind it is blurred.
    private PhotoEffects? _backgroundEffects;
    private bool _hasPhotoProblem;

    // How the picture in the window was made, so that a photo is the same.
    private Vector2 _shownArea;
    private ViewerCamera _shownCamera;

    private PhotoSettings PhotoTools
        => _photoSettings ??= _dellow.Configuration.Photo.Settings.GetValid();

    private bool CanBlur
        => _renderer is { Distances: not 0 };

    /// <summary> The settings lie on the picture, so that every page has them at the same place. </summary>
    private void DrawPhotoTools(Vector2 topLeft, Vector2 area)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var margin = 8f * scale;
        var button = new Vector2(AlbumUi.GetButtonWidth(PhotoToolsText, FontAwesomeIcon.SlidersH), ImGui.GetFrameHeight());
        // The other button is in the same row.
        var photoWidth = AlbumUi.GetButtonWidth(PhotoButtonText, FontAwesomeIcon.Camera);
        if (area.X < button.X + photoWidth + margin * 3f || area.Y < button.Y + margin * 2f)
            return;

        ImGui.SetCursorScreenPos(topLeft + new Vector2(area.X - photoWidth - button.X - margin * 2f, margin));
        if (AlbumUi.Button(PhotoToolsText, FontAwesomeIcon.SlidersH, "Blur, color filters, shape and size of the photo.", button,
                _showsPhotoTools ? AlbumButton.Primary : AlbumButton.Normal))
            _showsPhotoTools = !_showsPhotoTools;

        var panel = new Vector2(Math.Min(300f * scale, area.X - margin * 2f), Math.Min(460f * scale, area.Y - button.Y - margin * 3f));
        if (!_showsPhotoTools || panel.Y < 80f * scale)
            return;

        ImGui.SetCursorScreenPos(topLeft + new Vector2(area.X - panel.X - margin, button.Y + margin * 2f));
        using var color = ImRaii.PushColor(ImGuiCol.ChildBg, ImGui.GetColorU32(ImGuiCol.PopupBg));
        using var child = ImRaii.Child("PhotoTools", panel, true, ImGuiWindowFlags.NoMove);
        if (!child)
            return;

        if (_hasPhotoProblem)
        {
            ImGui.TextWrapped("The photo tools do not work on this computer. Photos are saved as you see them.");
            return;
        }

        _photoPanel ??= new PhotoPanel(_dellow.FileDialogManager, _dellow.Configuration.Photo, _dellow.Configuration.Save);
        var settings = PhotoTools;
        if (_photoPanel.Draw(ref settings, CanBlur, !_showsGamePicture))
            _photoSettingsChanged = true;
        _photoSettings = settings;
        DrawAutomaticView();
    }

    /// <summary> Where the camera is for photos that are taken by themselves, on this page and on the Friends page. </summary>
    private void DrawAutomaticView()
    {
        ImGui.Spacing();
        ImGui.TextDisabled("Automatic photos");
        ImGui.Separator();
        var half = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0f);
        var isDisabled = !_showsCharacter || _shownModel == null || _shownArea.X < 1f || _shownArea.Y < 1f;
        if (AlbumUi.Button("Use this view", null,
                "Automatic photos of friends' looks and of looks in your album are then taken from where the camera is now.\nIt fits to the size of each character.",
                half, disabled: isDisabled) && _shownModel is { } model)
        {
            var preferences = _dellow.Configuration.Photo;
            preferences.View = new PhotoFraming(model, _shownBones).GetView(_target, GetDistance(_shownArea), _yaw, _pitch, _shownArea.X / _shownArea.Y,
                preferences.View.GetValid().SideCount);
            _dellow.Configuration.Save();
            Notify.Success("Automatic photos now use this view.");
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Show theirs", null, "Moves the camera to where automatic photos are taken from.", half, disabled: isDisabled))
            ShowAutomaticView();
    }

    private void ShowAutomaticView()
    {
        if (_shownModel is not { } model || _bounds is not { } bounds || _shownArea.X < 1f || _shownArea.Y < 1f)
            return;

        var view = _dellow.Configuration.Photo.View.GetValid();
        var camera = new PhotoFraming(model, _shownBones).GetCamera(view, _shownArea.X / _shownArea.Y);
        Focus(bounds);
        (_target, _yaw, _pitch) = (camera.Target, view.Turn, view.Tilt);
        SetDistance(bounds, _shownArea, Vector3.Distance(camera.Position, camera.Target));
    }

    private void PickFocus(Vector2 topLeft, Vector2 area)
    {
        if (_photoPanel is not { IsPickingFocus: true } panel || !_showsPhotoTools || !ImGui.IsItemClicked(ImGuiMouseButton.Left))
            return;

        var settings = PhotoTools;
        panel.PickFocus(ref settings, (ImGui.GetIO().MousePos - topLeft) / area);
        _photoSettings = settings;
        _photoSettingsChanged = true;
    }

    /// <summary> Adds the character of the game and everything that was chosen for photos to what the renderer drew. </summary>
    /// <returns> The finished picture, which can be the same one. </returns>
    private nint FinishPicture((int Width, int Height) size, nint picture, nint distances, ViewerCamera camera)
    {
        // The picture has the right shape already.
        var settings = PhotoTools with { Frame = PhotoFrame.Free };
        PhotoDepth? depth = distances == 0 ? null : PhotoDepth.FromDistances(distances);
        var focus = GetFocusDistance(camera);
        if (_showsGamePicture)
        {
            var background = picture;
            if (settings.Blur > 0f && depth != null)
                background = ApplyEffects(ref _backgroundEffects, new PhotoInput(picture, size.Width, size.Height, depth, focus),
                    new PhotoSettings { Blur = settings.Blur, SharpArea = settings.SharpArea });
            try
            {
                picture = DrawGamePicture(size, background, camera);
            }
            catch (Exception ex)
            {
                // The model comes back with the next frame.
                GameView.Fail("The picture of the game could not be shown.", ex);
            }

            settings = settings with { Blur = 0f };
            depth = null;
        }

        return ApplyEffects(ref _photoEffects, new PhotoInput(picture, size.Width, size.Height, depth, focus), settings);
    }

    private nint ApplyEffects(ref PhotoEffects? effects, in PhotoInput input, PhotoSettings settings)
    {
        if (settings.IsNeutral || _hasPhotoProblem)
            return input.View;

        try
        {
            effects ??= new PhotoEffects(Svc.PluginInterface.UiBuilder.DeviceHandle);
            effects.Draw(input, settings);
            return effects.Picture;
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] The photo tools do not work: {ex}");
            _hasPhotoProblem = true;
            return input.View;
        }
    }

    /// <summary> How far the face is away from the camera, in the direction in which it looks. </summary>
    private float GetFocusDistance(ViewerCamera camera)
    {
        var forward = Vector3.Normalize(camera.Target - camera.Position);
        return Math.Max(Vector3.Dot((_posedFace?.Center ?? camera.Target) - camera.Position, forward), 0.05f);
    }

    /// <summary> Draws what is in the window once more, in the size that was chosen for photos. </summary>
    private Task<IDalamudTextureWrap> DrawPhoto()
    {
        var size = PhotoSettings.GetPixels(_shownArea, PhotoTools.Size);
        var longSide = Math.Max(size.Width, size.Height);
        // The album shows photos larger than a small window does.
        if (PhotoTools.Size == PhotoSize.Screen && longSide is > 0 and < SnapshotPreviewService.MaxPreviewSize)
        {
            size = PhotoSettings.GetPixels(_shownArea * ((float)SnapshotPreviewService.MaxPreviewSize / longSide), PhotoSize.Screen);
            longSide = SnapshotPreviewService.MaxPreviewSize;
        }

        if (longSide > ModelRenderer.MaximumPhotoSize)
            size = PhotoSettings.GetPixels(_shownArea * ((float)ModelRenderer.MaximumPhotoSize / longSide), PhotoSize.Screen);
        return DrawPhoto(size);
    }

    private Task<IDalamudTextureWrap> DrawPhoto((int Width, int Height) size)
    {
        if (_renderer is not { } renderer)
            throw new InvalidOperationException("There is nothing to take a photo of.");

        // The one in the window can be used up for the photo, also if it does not work.
        _shownPicture.Set(0);
        _needsDrawing = true;
        Task<IDalamudTextureWrap>? photo = null;
        renderer.DrawPhoto(size.Width, size.Height, _shownCamera, (picture, distances) =>
        {
            photo = CopyPicture(FinishPicture(size, picture, distances, _shownCamera), size);
            // It is copied a bit later. Until then, nothing else may be drawn to it.
            _photoEffects?.ForgetPicture();
            _gameComposer?.ForgetPicture();
        });
        return photo!;
    }

    /// <summary> Copies a picture that was just drawn. It is only kept in memory until that is done. </summary>
    internal static Task<IDalamudTextureWrap> CopyPicture(nint picture, (int Width, int Height) size)
    {
        var finished = new RenderedPicture(picture, size.Width, size.Height);
        try
        {
            return Svc.Texture.CreateFromExistingTextureAsync(finished, leaveWrapOpen: false, debugName: "Dellow.ViewerPhoto");
        }
        catch
        {
            finished.Dispose();
            throw;
        }
    }

    private void ForgetPhotoEffects()
    {
        _photoEffects?.Dispose();
        _photoEffects = null;
        _backgroundEffects?.Dispose();
        _backgroundEffects = null;
    }
}
