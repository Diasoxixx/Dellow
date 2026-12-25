using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

/// <summary> The part of the viewer that puts pictures of the user on the skin. </summary>
public partial class ModelViewerWindow
{
    private const int MaximumStamps = 8;
    private const float NewStampSize = 0.1f;
    private const float LargestStamp = 80f;
    // The mouse moves a bit with every click.
    private const float ClickDistance = 4f;
    private const float GhostOpacity = 0.85f;
    private const float Degrees = 180f / MathF.PI;

    /// <summary> What is put on the skin with the next click. </summary>
    /// <param name="Number"> The one that is moved, or null for a new one. </param>
    private sealed record StampPlacement(SkinStamp Stamp, int? Number);

    private SkinPicker? _picker;
    private Matrix4x4[] _shownBones = [];
    private StampPlacement? _stampPlacement;
    private int _chosenStamp;
    // While a slider moves. The skin itself is only changed after that, as it takes a moment.
    private SkinStamp? _editedStamp;
    private bool _isEditingStamp;
    private Vector2? _stampPress;
    private bool _isReadingStamp;
    private string? _stampError;
    private readonly Dictionary<StampPicture, Task<IDalamudTextureWrap>> _stampTextures = [];

    private bool IsPlacingStamp
        => _stampPlacement != null;

    private void DrawStamps(string? problem)
    {
        using var id = ImRaii.PushId("Stamps");
        var stamps = _adjustments.Stamps;
        var addProblem = _isReadingStamp ? "The picture is still loading..."
            : stamps.Count >= MaximumStamps ? $"There can be {MaximumStamps} pictures at once. Save the look to add more."
            : problem;
        if (AlbumUi.Button("Add a picture...", FontAwesomeIcon.Image,
                addProblem ?? "Put a picture of your own on the skin, such as a tattoo.\nPictures with a transparent background work best.",
                disabled: addProblem != null))
            OpenStampPicture();
        if (_stampError is { } error)
            DrawAdjustmentNote(error);

        if (IsPlacingStamp)
        {
            ImGui.TextWrapped("Click on the skin where the picture should be. You can still turn the view.");
            if (AlbumUi.Button("Cancel", null))
                StopPlacingStamp();
        }

        for (var i = 0; i < stamps.Count; ++i)
        {
            using var stampId = ImRaii.PushId(i);
            var buttons = (ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X) * 2f;
            var width = ImGui.GetContentRegionAvail().X - buttons;
            ImGui.AlignTextToFramePadding();
            if (ImGui.Selectable(AlbumUi.Shorten(stamps[i].Picture.Name, width), _chosenStamp == i, ImGuiSelectableFlags.None, new Vector2(width, 0f)))
                (_chosenStamp, _editedStamp) = (i, null);
            ImGui.SameLine(ImGui.GetContentRegionMax().X - buttons + ImGui.GetStyle().ItemSpacing.X);
            if (UiHelpers.IconButton(FontAwesomeIcon.ArrowsAlt, problem ?? "Put it somewhere else", disabled: problem != null))
            {
                _chosenStamp = i;
                PlaceStamp(new StampPlacement(stamps[i], i));
            }

            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash, problem ?? "Take it off", disabled: problem != null))
            {
                StopPlacingStamp();
                _chosenStamp = Math.Max(0, _chosenStamp >= i ? _chosenStamp - 1 : _chosenStamp);
                Adjust(_adjustments with { Stamps = [.. stamps.Take(i), .. stamps.Skip(i + 1)] });
                return;
            }
        }

        if (_chosenStamp < stamps.Count)
            DrawStampSettings(stamps, problem);
        if (stamps.Count > 0 && _adjustmentNotes?.StampNote is { } note)
            DrawAdjustmentNote(note);
    }

    private void DrawStampSettings(IReadOnlyList<SkinStamp> stamps, string? problem)
    {
        // The slider must not be turned off while it moves.
        using var disabled = ImRaii.Disabled(problem != null && !_isEditingStamp);
        var stamp = _editedStamp ?? stamps[_chosenStamp];
        var (size, turn, strength, isMirrored) = (stamp.Size * Centimeters, stamp.Turn * Degrees, stamp.Strength * 100f, stamp.IsMirrored);
        var (hasChanged, isActive, isDone) = (false, false, false);
        Slide("##Size", ref size, 1f, LargestStamp, "Size %.1f cm", ImGuiSliderFlags.Logarithmic);
        Slide("##Turn", ref turn, -180f, 180f, "Turn %.0f degrees", ImGuiSliderFlags.None);
        Slide("##Strength", ref strength, 5f, 100f, "Strength %.0f%%", ImGuiSliderFlags.None);
        if (ImGui.Checkbox("Mirror", ref isMirrored))
            hasChanged = isDone = true;

        if (hasChanged)
            _editedStamp = stamp with
            {
                Size = Math.Clamp(size, 1f, LargestStamp) / Centimeters, Turn = turn / Degrees,
                Strength = Math.Clamp(strength / 100f, 0f, 1f), IsMirrored = isMirrored
            };
        _isEditingStamp = isActive;
        if (!isDone || _editedStamp is not { } edited)
            return;

        _isEditingStamp = false;
        SetStamp(_chosenStamp, edited);
        return;

        void Slide(string label, ref float value, float minimum, float maximum, string format, ImGuiSliderFlags flags)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            hasChanged |= ImGui.SliderFloat(label, ref value, minimum, maximum, format, flags);
            isActive |= ImGui.IsItemActive();
            isDone |= ImGui.IsItemDeactivatedAfterEdit();
        }
    }

    /// <param name="number"> The one to replace, or the number of stamps for a new one. </param>
    private void SetStamp(int number, SkinStamp stamp)
    {
        var stamps = _adjustments.Stamps.ToList();
        if (number < stamps.Count)
            stamps[number] = stamp;
        else
            stamps.Add(stamp);
        (_chosenStamp, _editedStamp) = (number, null);
        Adjust(_adjustments with { Stamps = stamps });
    }

    private void OpenStampPicture()
        => _dellow.FileDialogManager.OpenFileDialog("Open Picture", "Pictures{.png,.jpg,.jpeg,.bmp,.webp}", (isPicked, paths) =>
        {
            if (!isPicked || paths.Count == 0)
                return;

            _isReadingStamp = true;
            _stampError = null;
            _dellow.ExecuteBackgroundTask(async () =>
            {
                StampPicture? picture = null;
                string? error = null;
                try
                {
                    picture = await StampPictureReader.ReadAsync(paths[0]).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Stamp] The picture could not be read: {ex}");
                    error = $"The picture could not be read: {ex.Message}";
                }

                _dellow.QueueAction(() =>
                {
                    _isReadingStamp = false;
                    _stampError = error;
                    if (picture != null && _snapshotPath != null)
                        PlaceStamp(new StampPlacement(new SkinStamp(picture, Vector3.Zero, Vector3.UnitZ, Vector3.UnitY, NewStampSize), null));
                });
            });
        }, 1);

    private void PlaceStamp(StampPlacement placement)
    {
        _stampPlacement = placement;
        _stampPress = null;
        _editedStamp = null;
        // A single piece cannot be changed.
        if (!_showsCharacter && _reader is { } reader)
            OpenCharacter(reader);
    }

    private void StopPlacingStamp()
        => (_stampPlacement, _stampPress) = (null, null);

    private void ForgetStamps()
    {
        StopPlacingStamp();
        (_picker, _editedStamp, _stampError, _isEditingStamp, _chosenStamp) = (null, null, null, false, 0);
        foreach (var texture in _stampTextures.Values)
            _ = texture.ContinueWith(task => task.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        _stampTextures.Clear();
    }

    /// <summary> Puts the picture where the user clicks. Has to come right after the button of the view. </summary>
    private void HandleStamp(Vector2 topLeft, Vector2 area)
    {
        if (_stampPlacement is not { } placement || _showsGamePicture)
            return;

        var mouse = ImGui.GetIO().MousePos;
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            _stampPress = mouse;
        if (_stampPress is not { } press || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        _stampPress = null;
        // While the look is saved, a new picture would be lost, as the saved look is opened after that.
        if (Vector2.Distance(press, mouse) > ClickDistance * ImGuiHelpers.GlobalScale || _isUpdatingParts || _labChanged || _isSavingLab
            || FindStampPlace(placement.Stamp, topLeft, area, out _) is not { } place)
            return;

        StopPlacingStamp();
        SetStamp(placement.Number ?? _adjustments.Stamps.Count, place.Stamp);
    }

    /// <summary> Shows a flat picture where the one on the skin will be. </summary>
    private void DrawStampGhost(Vector2 topLeft, Vector2 area, bool isHovered)
    {
        if (_showsGamePicture || GetPicker() is not { } picker)
            return;

        if (_stampPlacement is { } placement)
        {
            if (!isHovered || ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right))
                return;

            if (FindStampPlace(placement.Stamp, topLeft, area, out var isCovered) is { } place)
                DrawStampGhost(place.Stamp, picker.GetMovement(place.Point), topLeft, area);
            else if (isCovered)
                Im.Tooltip.OnHover("Something is over the skin here. Take it off with \"Parts\" first.");
            return;
        }

        if (_editedStamp is { } edited && picker.FindClosest(edited.Position, edited.Normal) is { } point)
            DrawStampGhost(edited, picker.GetMovement(point), topLeft, area);
    }

    private void DrawStampGhost(SkinStamp stamp, Matrix4x4 movement, Vector2 topLeft, Vector2 area)
    {
        if (GetStampTexture(stamp.Picture) is not { } texture)
            return;

        // A bit above the skin, and as large as the pose makes it.
        var normal = Vector3.TransformNormal(stamp.Normal, movement);
        var scale = normal.Length();
        var center = Vector3.Transform(stamp.Position, movement);
        var (right, up) = stamp.GetSides(normal, Vector3.TransformNormal(stamp.Up, movement));
        (right, up) = (right * scale, up * scale);
        if (Project(center - right + up) is not { } first || Project(center + right + up) is not { } second
            || Project(center + right - up) is not { } third || Project(center - right - up) is not { } fourth)
            return;

        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRect(topLeft, topLeft + area, true);
        drawList.AddImageQuad(texture.Handle, first, second, third, fourth, Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY,
            ImGui.GetColorU32(Vector4.One with { W = GhostOpacity * stamp.Strength }));
        drawList.PopClipRect();
        return;

        Vector2? Project(Vector3 point)
        {
            var (backward, sideways, upward) = GetCameraDirections();
            var fromCamera = point - _shownCamera.Position;
            var depth = -Vector3.Dot(fromCamera, backward);
            if (depth < 0.01f)
                return null;

            var height = depth * MathF.Tan(ModelRenderer.FieldOfView / 2f);
            var place = new Vector2(Vector3.Dot(fromCamera, sideways) / height * area.Y / area.X, -Vector3.Dot(fromCamera, upward) / height);
            return topLeft + (place + Vector2.One) / 2f * area;
        }
    }

    private (SkinStamp Stamp, SkinPoint Point)? FindStampPlace(SkinStamp stamp, Vector2 topLeft, Vector2 area, out bool isCovered)
    {
        isCovered = false;
        if (GetPicker() is not { } picker)
            return null;

        var (backward, right, up) = GetCameraDirections();
        var place = ((ImGui.GetIO().MousePos - topLeft) / area * 2f - Vector2.One) * MathF.Tan(ModelRenderer.FieldOfView / 2f);
        var direction = right * (place.X * area.X / area.Y) - up * place.Y - backward;
        if (picker.Find(_shownCamera.Position, direction, out isCovered) is not { } point)
            return null;

        var (position, normal) = picker.GetPlace(point);
        // The top of the picture is the top of the view, no matter how the character stands.
        var upward = Matrix4x4.Invert(picker.GetMovement(point), out var back) ? Vector3.TransformNormal(up, back) : up;
        return (stamp with { Position = position, Normal = normal, Up = upward }, point);
    }

    private (Vector3 Backward, Vector3 Right, Vector3 Up) GetCameraDirections()
    {
        var backward = Vector3.Normalize(_shownCamera.Position - _shownCamera.Target);
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
        return (backward, right, Vector3.Cross(backward, right));
    }

    private SkinPicker? GetPicker()
    {
        if (_shownModel is not { } model || !_showsCharacter)
            return null;

        if (_picker?.Model == model)
            return _picker;

        _picker = new SkinPicker(model);
        _picker.SetPose(_shownBones);
        return _picker;
    }

    private void SetShownBones(Matrix4x4[] bones)
    {
        _shownBones = bones;
        _picker?.SetPose(bones);
    }

    private IDalamudTextureWrap? GetStampTexture(StampPicture picture)
    {
        if (!_stampTextures.TryGetValue(picture, out var texture))
            _stampTextures[picture] = texture = Svc.Texture.CreateFromRawAsync(RawImageSpecification.Rgba32(picture.Width, picture.Height),
                picture.Pixels, "Dellow.StampGhost");
        return texture.IsCompletedSuccessfully ? texture.Result : null;
    }
}
