using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using TerraFX.Interop.DirectX;

namespace Dellow.UI.Windows;

/// <summary> Takes one photo that shows a look from all sides, next to each other. </summary>
public sealed partial class ModelViewerWindow
{
    private const int SideCount = 4;
    private const int SideHeight = 1200;
    // The empty space beside a character is left out. This is the width for a height of one.
    private const float WidestSide = 0.62f;
    // The game needs some frames until its character is seen from the new side.
    private const long SideDelay = 150;
    private const long GameSideDelay = 500;

    /// <summary> The photos so far, and what to go back to when all of them are there. </summary>
    private sealed record SidesPhoto(string? Path, Snapshot? Look, string Name, float Yaw, CharacterAnimator? Animator, bool WasPlaying)
    {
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
        if (!AlbumUi.IconButton(FontAwesomeIcon.GripHorizontal, "Take one photo with all sides next to each other.\nIt starts with the side that you see now.",
                disabled: _needsDrawing))
            return;

        var look = _labCharacter == null || _labChoices.Count == 0 ? GetSnapshot() : null;
        _sides = new SidesPhoto(_snapshotPath, look, $"{look?.Name ?? $"{_labCharacter?.Name} outfit"} all sides", _yaw, _animator, _animator is { IsPlaying: true });
        // Every side should show the same moment.
        if (_animator is { } animator)
            animator.IsPlaying = false;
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
            sides.Pictures.Add(DrawPhoto((width, height)));
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] Could not take a photo of all sides: {ex}");
            Notify.Error($"Could not take the photo.\n{ex.Message}");
            StopSides();
            return;
        }

        if (sides.Pictures.Count < SideCount)
        {
            _yaw = (sides.Yaw + MathF.PI * 2f * sides.Pictures.Count / SideCount) % (MathF.PI * 2f);
            _needsDrawing = true;
            sides.TurnedAt = Environment.TickCount64;
            return;
        }

        DiscardPhoto();
        _photo = new NewPhoto(JoinSidesAsync([.. sides.Pictures], width, height), sides.Look, sides.Name, null) { HasAllSides = true };
        ImGui.OpenPopup(PhotoPopupId);
        // They belong to the new photo now.
        sides.Pictures.Clear();
        StopSides();
    }

    /// <summary> Something else is shown now, or the photos do not work. </summary>
    private void CheckSides()
    {
        if (_sides is { } sides && (_snapshotPath != sides.Path || _error != null || _round != null || _clip != null))
            StopSides();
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
