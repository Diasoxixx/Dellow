using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> The part of the viewer that puts pictures of the user on the skin and the gear. </summary>
public partial class ModelViewerWindow
{
    private const int MaximumStamps = 8;
    private const float NewStampSize = 0.1f;
    private const float LargestStamp = 80f;
    // The mouse moves a bit with every click.
    private const float ClickDistance = 4f;
    private const float Degrees = 180f / MathF.PI;
    // Closer to the middle of the body, both sides would be on top of each other. In meters.
    private const float SmallestSideDistance = 0.01f;
    private static readonly Vector3 NewStampColor = new(0.1f);

    /// <summary> What is put on the character with the next click. </summary>
    /// <param name="Number"> The one that is moved, or null for a new one. </param>
    private sealed record StampPlacement(SkinStamp Stamp, int? Number);

    private SkinPicker? _picker;
    private Matrix4x4[] _shownBones = [];
    private StampPlacement? _stampPlacement;
    private int _chosenStamp;
    // While a slider moves.
    private SkinStamp? _editedStamp;
    private bool _isEditingStamp;
    private Vector2? _stampPress;
    private bool _isReadingStamp;
    // While a color is being chosen.
    private Vector3? _editedStampColor;
    private string? _stampError;
    // Why the user has to choose a place.
    private string? _placementNote;
    // Where the mouse is, while a picture is being placed.
    private SkinStamp? _hoveredStamp;
    // Dellow draws the pictures itself while they are edited. They are only in the textures for the graphics of the game.
    private IReadOnlyList<SkinStamp> _readStamps = [];
    private IReadOnlyList<SkinStamp> _shownStamps = [];
    // What is below each picture, for the list of them and the model that it was looked up with.
    private (IReadOnlyList<SkinStamp> Stamps, ViewerModel? Model) _checkedStamps = ([], null);
    private (bool IsPlaced, SkinStamper.TextureSharing Sharing)[] _stampPlaces = [];
    private bool _isCheckingStamps;
    private SkinExport? _skinExport;
    // What has skin in the shown look, so that its files are not searched in every frame.
    private (SnapshotMixer.Look? Look, SkinModParts Parts) _exportableSkin;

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
                addProblem ?? "Put a picture of your own on the skin or the gear, such as a tattoo or a logo.\nPictures with a transparent background work best.",
                disabled: addProblem != null))
            OpenStampPicture();
        ImGui.SameLine();
        if (AlbumUi.Button("My pictures", FontAwesomeIcon.Images, "The pictures that you keep, to use them on other looks."))
            OpenKeptPictures();
        ImGui.SetNextWindowPos(ImGui.GetItemRectMin() with { Y = ImGui.GetItemRectMax().Y + 4f * ImGuiHelpers.GlobalScale }, ImGuiCond.Appearing);
        DrawKeptPictures(addProblem);
        if (_stampError is { } error)
            DrawAdjustmentNote(error);

        if (IsPlacingStamp)
        {
            if (_placementNote is { } note)
                DrawAdjustmentNote(note);
            ImGui.TextWrapped("Move the mouse over the character to see the picture, then click to put it there. You can still turn the view.");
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
                (_chosenStamp, _editedStamp, _editedStampColor) = (i, null, null);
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
                ChangeStamps([.. stamps.Take(i), .. stamps.Skip(i + 1)]);
                return;
            }
        }

        if (_chosenStamp < stamps.Count)
            DrawStampSettings(stamps, problem);
        if (stamps.Count > 0 && GetStampNote() is { } stampNote)
            DrawAdjustmentNote(stampNote);
        DrawSkinExport(problem);
    }

    /// <summary> Works with pictures that are not saved yet as well. </summary>
    private void DrawSkinExport(string? problem)
    {
        if (_reader is not { } reader)
            return;

        _skinExport ??= new SkinExport(_dellow);
        var shown = ShownLabLook?.Look ?? reader.Files.Look;
        if (!ReferenceEquals(_exportableSkin.Look, shown))
            _exportableSkin = (shown, SkinModWriter.Find(shown.Files.Keys.Concat(shown.Swaps.Keys)));

        var available = _exportableSkin.Parts;
        if (_adjustments.Stamps.Any(stamp => stamp.GearPath == null))
            available |= SkinModParts.Body | SkinModParts.Face;
        _skinExport.Draw(GetExportName(), _snapshotPath ?? string.Empty, available, () =>
        {
            var (look, addStamps) = (ShownLabLook ?? CreateUnchangedLook(reader), PrepareStamps());
            return async () => (await addStamps(look).ConfigureAwait(false)).Look;
        }, problem);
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
        var isOnBothSides = stamp.IsOnBothSides;
        if (_stampPlaces.Length == stamps.Count && _stampPlaces[_chosenStamp].Sharing.HasFlag(SkinStamper.TextureSharing.OtherSide))
        {
            if (ImGui.Checkbox("On both sides", ref isOnBothSides))
                hasChanged = isDone = true;
            Im.Tooltip.OnHover("Shows the picture on the left and the right side.\nWhen this is off, it is only where you put it.");
        }

        DrawStampPictureSettings(stamp.Picture);
        if (DrawStampCopies(stamps, stamp))
            return;
        if (AlbumUi.Button("Keep for other looks", FontAwesomeIcon.Heart,
                _isReadingStamp ? "The picture is still loading..."
                    : "Adds it to \"My pictures\", with its size, colors and place.\nDo this before you save the look, as the picture is a part of the skin after that.",
                new Vector2(ImGui.GetContentRegionAvail().X, 0f), disabled: _isReadingStamp))
            KeepPicture(stamp);

        if (hasChanged)
            _editedStamp = stamp with
            {
                Size = Math.Clamp(size, 1f, LargestStamp) / Centimeters, Turn = turn / Degrees,
                Strength = Math.Clamp(strength / 100f, 0f, 1f), IsMirrored = isMirrored, IsOnBothSides = isOnBothSides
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

    /// <summary> What is changed about the picture itself, no matter where it is. </summary>
    private void DrawStampPictureSettings(StampPicture picture)
    {
        using var disabled = ImRaii.Disabled(_isReadingStamp);
        var hasNoBackground = picture.Edit.HasNoBackground;
        if (ImGui.Checkbox("Remove the background", ref hasNoBackground))
            EditStampPicture(picture, picture.Edit with { HasNoBackground = hasNoBackground });
        Im.Tooltip.OnHover("Everything in the color of the edge of the picture becomes see-through, such as the white paper of a drawing.");

        var color = _editedStampColor ?? picture.Edit.Color;
        var hasColor = color != null;
        if (ImGui.Checkbox("One color", ref hasColor))
        {
            _editedStampColor = null;
            EditStampPicture(picture, picture.Edit with { Color = hasColor ? NewStampColor : null });
            return;
        }

        Im.Tooltip.OnHover("Paints the whole picture in one color, such as white or red ink. Works best without a background.");
        if (color is not { } chosen)
            return;

        ImGui.SameLine();
        if (ImGui.ColorEdit3("##StampColor", ref chosen, ImGuiColorEditFlags.NoInputs))
            _editedStampColor = chosen;
        // Every step of a large picture takes a moment, so only the color that the mouse stops at is used.
        if (_editedStampColor is { } edited && !ImGui.IsMouseDown(ImGuiMouseButton.Left) && !_isReadingStamp)
        {
            _editedStampColor = null;
            EditStampPicture(picture, picture.Edit with { Color = edited });
        }
    }

    private void EditStampPicture(StampPicture picture, StampPictureEdit edit)
    {
        if (edit == picture.Edit)
            return;

        _isReadingStamp = true;
        _stampError = null;
        _dellow.ExecuteBackgroundTask(() =>
        {
            StampPicture? edited = null;
            string? error = null;
            try
            {
                edited = edit.Apply(picture.Original ?? picture);
                // The window would stand still for a moment if this was done there.
                _ = edited.Texture;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The picture could not be changed: {ex}");
                error = $"The picture could not be changed: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                _isReadingStamp = false;
                _stampError = error;
                if (edited == null)
                    return;

                // It can have been moved or taken off in the meantime. Only the chosen one changes, not its copies.
                if (_editedStamp is { } moved && ReferenceEquals(moved.Picture, picture))
                    _editedStamp = moved with { Picture = edited };
                var stamps = _adjustments.Stamps.ToArray();
                var number = _chosenStamp < stamps.Length && ReferenceEquals(stamps[_chosenStamp].Picture, picture)
                    ? _chosenStamp
                    : Array.FindIndex(stamps, stamp => ReferenceEquals(stamp.Picture, picture));
                if (number < 0)
                    return;

                stamps[number] = stamps[number] with { Picture = edited };
                ChangeStamps(stamps);
            });
            return Task.CompletedTask;
        });
    }

    /// <returns> Whether there is one more now. </returns>
    private bool DrawStampCopies(IReadOnlyList<SkinStamp> stamps, SkinStamp stamp)
    {
        var problem = stamps.Count >= MaximumStamps ? $"There can be {MaximumStamps} pictures at once. Save the look to add more."
            : _isReadingStamp ? "The picture is still loading..."
            : null;
        var width = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0f);
        if (AlbumUi.Button("Copy", FontAwesomeIcon.Clone, problem ?? "Puts the same picture somewhere else, with the same size and colors.", width,
                disabled: problem != null))
        {
            PlaceStamp(new StampPlacement(stamp, null));
            return true;
        }

        ImGui.SameLine();
        var sideProblem = problem ?? (MathF.Abs(stamp.Position.X) < SmallestSideDistance ? "This picture is in the middle of the body." : null);
        if (!AlbumUi.Button("Other side", FontAwesomeIcon.ArrowsAltH,
                sideProblem ?? "Adds the same picture on the other arm, leg or side of the body, as in a mirror.\nTurn off \"Mirror\" for the new one if it has letters.",
                width, disabled: sideProblem != null))
            return false;

        SetStamp(stamps.Count, stamp.GetOtherSide());
        return true;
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
        ChangeStamps(stamps);
    }

    /// <summary> The look itself stays as it is, unless the game draws it. </summary>
    private void ChangeStamps(IReadOnlyList<SkinStamp> stamps)
    {
        _adjustmentHistory.Add(_adjustments);
        ShowStamps(stamps);
    }

    private void ShowStamps(IReadOnlyList<SkinStamp> stamps)
    {
        _adjustments = _adjustments with { Stamps = stamps };
        if (_labLook == null && _reader is { } reader)
            _labLook = CreateUnchangedLook(reader);
        _needsDrawing = true;
    }

    /// <summary> What the look has to be read with, so that the chosen graphics can show it. </summary>
    private LookAdjustments GetReadAdjustments()
        => WantsGameGraphics && !IsPlacingStamp ? _adjustments : _adjustments.WithoutStamps();

    private static OutfitLabLook CreateUnchangedLook(SnapshotModelReader reader)
        => new(reader.Files.Look, new NewFiles(), []);

    /// <summary> Puts the pictures into the textures, if they are not there yet. Takes a while, so only when the look is needed. </summary>
    private Func<OutfitLabLook, Task<OutfitLabLook>> PrepareStamps()
    {
        var stamps = _adjustments.Stamps;
        if (stamps.Count == 0 || _readStamps.Count > 0 || _reader is not { } reader)
            return Task.FromResult;

        var bodies = CreateBodyLibrary(_snapshotPath!);
        return async look =>
        {
            var (result, note) = await LookAdjuster.StampAsync(look, stamps, changed => SnapshotModelReader.OpenAsync(GameRaceData.FromGame(),
                _changedItemService, changed, reader.Looks, reader.ShownLook, bodies)).ConfigureAwait(false);
            if (note != null)
                Notify.Warning(note);
            return result;
        };
    }

    /// <summary> Shows the pictures on the character the way they are now. </summary>
    private void UpdateStamps()
    {
        if (_renderer is not { } renderer || _shownModel is not { } model)
            return;

        // The textures have them already.
        if (!_showsCharacter || _shownStamps.Count > 0)
        {
            _needsDrawing |= renderer.SetStamps([]);
            return;
        }

        var stamps = _adjustments.Stamps;
        CheckStamps(model, stamps);
        var shown = stamps.ToList();
        if (_stampPlacement is { } placement)
        {
            // The one that is moved is only where the mouse is, or where it was before.
            if (_hoveredStamp is { } hovered && placement.Number is { } number && number < shown.Count)
                shown[number] = hovered;
            else if (_hoveredStamp is { } added)
                shown.Add(added);
        }
        else if (_editedStamp is { } edited && _chosenStamp < shown.Count)
            shown[_chosenStamp] = edited;

        _needsDrawing |= renderer.SetStamps(shown.Select((stamp, i) => new ViewerStamp(stamp.Picture.Texture, stamp.GearPath, stamp.GetProjection(),
            stamp.IsOnBothSides && i < _stampPlaces.Length && i < stamps.Count && ReferenceEquals(stamp.Picture, stamps[i].Picture) && _stampPlaces[i].Sharing.HasFlag(SkinStamper.TextureSharing.OtherSide))));
    }

    /// <summary> Finds out what is below the pictures. Until then, they are shown as before. </summary>
    private void CheckStamps(ViewerModel model, IReadOnlyList<SkinStamp> stamps)
    {
        if (_isCheckingStamps || (_checkedStamps.Model == model && ReferenceEquals(_checkedStamps.Stamps, stamps)))
            return;

        _checkedStamps = (stamps, model);
        if (stamps.Count == 0)
        {
            _stampPlaces = [];
            return;
        }

        _isCheckingStamps = true;
        _dellow.ExecuteBackgroundTask(() =>
        {
            (bool, SkinStamper.TextureSharing)[] places = [];
            try
            {
                places = SkinStamper.Check(model, stamps);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The pictures could not be checked: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                _isCheckingStamps = false;
                if (_adjustments.Stamps.Count > 0)
                    _stampPlaces = places;
            });
            return Task.CompletedTask;
        });
    }

    private string? GetStampNote()
        => _shownStamps.Count > 0 ? _adjustmentNotes?.StampNote
            : _stampPlaces.Length != _adjustments.Stamps.Count ? null
            : SkinStamper.GetNote(_adjustments.Stamps, _stampPlaces.Select(place => place.IsPlaced), _stampPlaces.Aggregate(SkinStamper.TextureSharing.None, (all, place) => all | place.Sharing));

    private string GetStampReport()
    {
        var parts = _adjustments.Stamps.Select((stamp, i) => $"{Describe(stamp)} on {stamp.GearPath ?? "skin"}, "
            + (i < _stampPlaces.Length ? $"placed {_stampPlaces[i].IsPlaced}, shared {_stampPlaces[i].Sharing}" : "not checked")).ToList();
        if (_stampPlacement is { } placement)
            parts.Add($"{Describe(placement.Stamp)} is being placed, below the mouse: {(_hoveredStamp is { } hovered ? hovered.GearPath ?? "skin" : "nothing")}");
        return parts.Count == 0 ? "none" : $"{string.Join("; ", parts)}; in the textures: {_shownStamps.Count}";

        static string Describe(SkinStamp stamp)
            => $"{stamp.Picture.Width} x {stamp.Picture.Height}, {stamp.Size * Centimeters:0.#} cm, strength {stamp.Strength:0.##}";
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
                    // The window would stand still for a moment if this was done there.
                    _ = picture.Texture;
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
        _placementNote = null;
        _editedStamp = _hoveredStamp = null;
        // A single piece cannot be changed.
        if (!_showsCharacter && _reader is { } reader)
            OpenCharacter(reader);
    }

    private void StopPlacingStamp()
        => (_stampPlacement, _stampPress, _hoveredStamp, _placementNote) = (null, null, null, null);

    private void ForgetStamps()
    {
        _adjustmentHistory.Clear();
        StopPlacingStamp();
        (_picker, _editedStamp, _editedStampColor, _stampError, _isEditingStamp, _chosenStamp) = (null, null, null, null, false, 0);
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
        SetStamp(placement.Number ?? _adjustments.Stamps.Count, place);
    }

    /// <summary> Finds where the picture would be, which the next frame shows. </summary>
    private void FindHoveredStamp(Vector2 topLeft, Vector2 area, bool isHovered)
    {
        if (_stampPlacement is not { } placement || _showsGamePicture)
            return;

        // It stays where it was while the view turns.
        if (isHovered && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right)))
            return;

        var isCovered = false;
        _hoveredStamp = isHovered ? FindStampPlace(placement.Stamp, topLeft, area, out isCovered) : null;
        if (isCovered)
            Im.Tooltip.OnHover("Pictures do not work on this. Take it off with \"Parts\" to get to what is below.");
        else if (isHovered && _hoveredStamp == null)
            Im.Tooltip.OnHover("Move the mouse over the character to see the picture.");
    }

    private SkinStamp? FindStampPlace(SkinStamp stamp, Vector2 topLeft, Vector2 area, out bool isCovered)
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
        return stamp with { Position = position, Normal = normal, Up = upward, GearPath = picker.GetGear(point) };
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
}
