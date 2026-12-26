using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using TerraFX.Interop.DirectX;

namespace Dellow.UI.Windows;

/// <summary> Takes photos of a look from all sides, next to each other in one picture or each on its own. </summary>
public sealed partial class ModelViewerWindow
{
    private const int SideCount = 4;
    private const int SideHeight = 1200;
    // The empty space beside a character is left out. This is the width for a height of one.
    private const float WidestSide = 0.62f;
    // The game needs some frames until its character is seen from the new side.
    private const long SideDelay = 150;
    private const long GameSideDelay = 500;

    private const string SidesPopupId = "All sides##ModelViewer";

    private enum SidesUse
    {
        /// <summary> One picture with all of them next to each other. </summary>
        Joined,

        /// <summary> The first one becomes the photo of the look. The others can be seen by going around it. </summary>
        ForLook,

        /// <summary> Pictures on the computer of the player. </summary>
        Files
    }

    /// <summary> The photos so far, and what to go back to when all of them are there. </summary>
    /// <param name="Folder"> Where the photo of the look belongs, if they are for that. </param>
    /// <param name="Count"> How many photos there are from around the look. </param>
    /// <param name="Round"> The round that they are for. It has taken the first one already. </param>
    private sealed record SidesPhoto(SidesUse Use, int Count, string? Path, Snapshot? Look, string Name, string? Folder, LookRound? Round,
        float Yaw, CharacterAnimator? Animator, bool WasPlaying)
    {
        /// <summary> The number of the side that is shown now, from 0. </summary>
        public int Side
            => Pictures.Count + (Round == null ? 0 : 1);

        public List<Task<IDalamudTextureWrap>> Pictures { get; } = [];
        public long TurnedAt { get; set; } = Environment.TickCount64;
    }

    private SidesPhoto? _sides;

    private void DrawSidesButton(Vector2 topLeft, Vector2 area)
    {
        var margin = 8f * ImGuiHelpers.GlobalScale;
        var size = ImGui.GetFrameHeight();
        // The other three buttons are in the same row.
        var others = AlbumUi.GetButtonWidth(PhotoButtonText, FontAwesomeIcon.Camera) + AlbumUi.GetButtonWidth(PhotoToolsText, FontAwesomeIcon.SlidersH)
                     + AlbumUi.GetButtonWidth(ClipButtonText, FontAwesomeIcon.Video);
        if (area.X < size + others + margin * 5f || area.Y < size + margin * 2f)
            return;

        ImGui.SetCursorScreenPos(topLeft + new Vector2(area.X - others - size - margin * 4f, margin));
        if (AlbumUi.IconButton(FontAwesomeIcon.GripHorizontal, "Take photos from all sides.", disabled: _needsDrawing))
            ImGui.OpenPopup(SidesPopupId);
        ImGui.SetNextWindowPos(ImGui.GetItemRectMin() with { Y = ImGui.GetItemRectMax().Y + margin / 2f }, ImGuiCond.Appearing);
        DrawSidesPopup();
    }

    private void DrawSidesPopup()
    {
        using var popup = ImRaii.Popup(SidesPopupId);
        if (!popup)
            return;

        var look = _labCharacter == null || _labChoices.Count == 0 ? GetSnapshot() : null;
        var folder = look == null ? null : _mainWindow.GetPhotoFolder(look);
        var name = look?.Name ?? $"{_labCharacter?.Name} outfit";
        var width = new Vector2(280f * ImGuiHelpers.GlobalScale, 0f);
        ImGui.TextDisabled("The first one is what you see now.");
        ImGui.SetNextItemWidth(width.X * 0.5f);
        var preferences = _dellow.Configuration.Photo;
        var view = preferences.View.GetValid();
        // One is no choice here, but it is for automatic photos.
        var count = Math.Max(view.SideCount, 2);
        if (ImGui.SliderInt("Photos", ref count, 2, PhotoView.MaximumSideCount, "%d", ImGuiSliderFlags.AlwaysClamp))
            preferences.View = view with { SideCount = count };
        if (ImGui.IsItemDeactivatedAfterEdit())
            _dellow.Configuration.Save();
        Im.Tooltip.OnHover("How many there are from around the look. Automatic photos use the same number.");

        if (AlbumUi.Button("Use for this look", FontAwesomeIcon.Check, folder == null
                    ? "Save it to your album first."
                    : "The first one becomes the photo of the look. You can scroll through the others on its page.\nThey replace the photos that it has now.",
                width, AlbumButton.Primary, folder == null))
            Start(SidesUse.ForLook, count, name);
        if (AlbumUi.Button("Save each as a picture", FontAwesomeIcon.Save, $"Keeps them on your computer, in {PhotoFiles.GetFolder(preferences)}", width))
            Start(SidesUse.Files, count, name);
        if (AlbumUi.Button($"One picture with {SideCount} sides", FontAwesomeIcon.GripHorizontal, "They are next to each other in one photo.", width))
            Start(SidesUse.Joined, SideCount, $"{name} all sides");
        return;

        void Start(SidesUse use, int sideCount, string shownName)
        {
            StartSides(use, sideCount, look, shownName, folder, null);
            ImGui.CloseCurrentPopup();
        }
    }

    private void StartSides(SidesUse use, int count, Snapshot? look, string name, string? folder, LookRound? round)
    {
        _sides = new SidesPhoto(use, count, _snapshotPath, look, name, folder, round, _yaw, _animator, _animator is { IsPlaying: true });
        // Every side should show the same moment.
        if (_animator is { } animator)
            animator.IsPlaying = false;
        // The round has taken the first one.
        if (round != null)
            TurnToSide(_sides);
    }

    private void TurnToSide(SidesPhoto sides)
    {
        _yaw = (sides.Yaw + MathF.PI * 2f * sides.Side / sides.Count) % (MathF.PI * 2f);
        _needsDrawing = true;
        sides.TurnedAt = Environment.TickCount64;
    }

    /// <summary> Takes the photo of the next side once it can be seen. Has to come before the camera is used for the window. </summary>
    private void UpdateSides()
    {
        if (_sides is not { } sides || Environment.TickCount64 - sides.TurnedAt < (_showsGamePicture ? GameSideDelay : SideDelay))
            return;

        var height = Math.Min(SideHeight, (int)(ModelRenderer.MaximumPhotoSize * _shownArea.Y / Math.Max(_shownArea.X, 1f)));
        var width = Math.Max(1, (int)MathF.Round(_shownArea.X / Math.Max(_shownArea.Y, 1f) * height));
        try
        {
            // The photo of the look is as sharp as if it was the only one.
            sides.Pictures.Add(sides.Use != SidesUse.Joined && sides.Side == 0 ? DrawPhoto() : DrawPhoto((width, height)));
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] Could not take a photo of all sides: {ex}");
            Notify.Error($"Could not take the photo.\n{ex.Message}");
            CancelSides();
            return;
        }

        if (sides.Side < sides.Count)
        {
            TurnToSide(sides);
            return;
        }

        Task<IDalamudTextureWrap>[] pictures = [.. sides.Pictures];
        // They belong to someone else now.
        sides.Pictures.Clear();
        StopSides();
        if (sides.Use == SidesUse.Joined)
        {
            DiscardPhoto();
            _photo = new NewPhoto(JoinSidesAsync(pictures, width, height), sides.Look, sides.Name, null) { HasAllSides = true };
            ImGui.OpenPopup(PhotoPopupId);
        }
        else if (sides.Use == SidesUse.Files)
        {
            SaveSidesToFolder(pictures, sides.Name);
        }
        else if (sides.Round is { } round)
        {
            SaveSidesOfRound(round, sides.Folder!, pictures);
        }
        else
        {
            _mainWindow.SaveSnapshotPreview(sides.Folder!, SaveSidesOfLookAsync(sides.Folder!, pictures));
        }
    }

    private static async Task SaveSidesOfLookAsync(string folder, Task<IDalamudTextureWrap>[] pictures)
    {
        try
        {
            await SnapshotPreviewService.SaveAsync(folder, pictures[0]).ConfigureAwait(false);
        }
        catch
        {
            foreach (var picture in pictures.Skip(1))
                SnapshotPreviewService.Discard(picture);
            throw;
        }

        await LookSidePhotos.SaveAsync(folder, pictures[1..]).ConfigureAwait(false);
    }

    private void SaveSidesToFolder(Task<IDalamudTextureWrap>[] pictures, string name)
    {
        var folder = PhotoFiles.GetFolder(_dellow.Configuration.Photo);
        var isSmall = _dellow.Configuration.Photo.SavesSmallFiles;
        _dellow.ExecuteTrackedTask("Saving photos", async task =>
        {
            var used = 0;
            try
            {
                foreach (var (index, picture) in pictures.Index())
                {
                    ++used;
                    await PhotoFiles.SaveAsync(folder, $"{name} side {index + 1}", picture, isSmall).ConfigureAwait(false);
                    task.Report((index + 1f) / pictures.Length);
                }

                Notify.Success($"{pictures.Length} photos were saved.\n{folder}");
            }
            catch (Exception ex)
            {
                foreach (var picture in pictures.Skip(used))
                    SnapshotPreviewService.Discard(picture);
                PluginLog.Error($"[Viewer] Could not save the photos from all sides: {ex}");
                Notify.Error($"Could not save all of the photos.\n{ex.Message}");
            }
        });
    }

    private void SaveSidesOfRound(LookRound round, string folder, Task<IDalamudTextureWrap>[] pictures)
        => _dellow.ExecuteBackgroundTask(async () =>
        {
            Exception? error = null;
            try
            {
                await LookSidePhotos.SaveAsync(folder, pictures).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] Could not save the photos from around '{folder}': {ex}");
                error = ex;
            }

            _dellow.QueueAction(() =>
            {
                _mainWindow.ShowNewPicture(folder);
                if (error != null)
                    round.Problems.Add($"{Path.GetFileName(folder)}, other sides: {error.Message}");
                if (_round == round)
                    ShowNextOfRound(round);
            });
        });

    /// <summary> Something else is shown now, or the photos do not work. </summary>
    private void CheckSides()
    {
        if (_sides is { } sides && (_snapshotPath != sides.Path || _error != null || _round != sides.Round || _clip != null))
            CancelSides();
    }

    private void CancelSides()
    {
        var round = _sides?.Round;
        StopSides();
        // The photo of the look itself is there, so it goes on with the next one.
        if (round != null && _round == round)
            ShowNextOfRound(round);
    }

    private void StopSides()
    {
        if (_sides is not { } sides)
            return;

        _sides = null;
        foreach (var picture in sides.Pictures)
            SnapshotPreviewService.Discard(picture);
        _yaw = sides.Yaw;
        _needsDrawing = true;
        if (sides.Animator is { } animator && animator == _animator)
            animator.IsPlaying = sides.WasPlaying;
    }

    /// <param name="pictures"> All of them have the same size. They are used up. </param>
    private static async Task<IDalamudTextureWrap> JoinSidesAsync(IReadOnlyList<Task<IDalamudTextureWrap>> pictures, int width, int height)
    {
        const int pixelSize = 4;
        var sideWidth = Math.Min(width, (int)(height * WidestSide));
        var rowSize = sideWidth * pixelSize;
        var joined = new byte[rowSize * pictures.Count * height];
        var used = 0;
        try
        {
            foreach (var picture in pictures)
            {
                using var texture = await picture.ConfigureAwait(false);
                var (specification, pixels) = await Svc.TextureReadback.GetRawImageAsync(texture, new TextureModificationArgs
                {
                    MakeOpaque = true,
                    DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                    NewWidth = width,
                    NewHeight = height
                }, true).ConfigureAwait(false);
                for (var y = 0; y < height; ++y)
                    pixels.AsSpan(y * specification.Pitch + (width - sideWidth) / 2 * pixelSize, rowSize)
                        .CopyTo(joined.AsSpan((y * pictures.Count + used) * rowSize));
                ++used;
            }
        }
        catch
        {
            // The one that did not work is let go already.
            foreach (var picture in pictures.Skip(used + 1))
                SnapshotPreviewService.Discard(picture);
            throw;
        }

        return await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Rgba32(sideWidth * pictures.Count, height), joined, "Dellow.ViewerSides")
            .ConfigureAwait(false);
    }
}
