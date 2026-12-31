using Dellow.Services.BodySwap;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Small changes of the shown look: gear for another body, hair that comes through the hat, and shoes that sink into the floor. </summary>
public sealed partial class ModelViewerWindow
{
    private ItemMove? _itemMove;
    private PartsExport? _partsExport;

    private const string AdjustSavePopupId = "Save adjusted look##ModelViewer";
    private const float Centimeters = 100f;

    // These belong to the shown snapshot, and go away with it.
    private LookAdjustments _adjustments = LookAdjustments.None;
    private AdjustedLook? _adjustmentNotes;
    private readonly StepHistory<LookAdjustments> _adjustmentHistory = new((first, second) => first == second);
    // While the slider moves, in centimeters.
    private float _heelHeight;
    private bool _isMeasuringHeels;
    // While the slider moves, in centimeters.
    private float _neckFade = NeckMatch.Usual.Fade * Centimeters;
    private NeckSide _seamSide = NeckSide.Face;
    private string? _heelNote;
    private SnapshotModelReader? _heelReader;

    // Of the last frame.
    private float _repairsHeight;

    /// <summary> Everything that can be changed, where it shares the room with the picture. </summary>
    private void DrawRepairs(Snapshot snapshot)
    {
        if (!_isClippingOpen)
        {
            DrawClipping(snapshot);
            return;
        }

        // The picture would not be visible anymore if all of it was shown.
        const float largestShare = 0.5f;
        var height = Math.Max(1f, Math.Min(_repairsHeight, ImGui.GetContentRegionAvail().Y * largestShare));
        using var child = ImRaii.Child("Repairs", new Vector2(0f, height), false);
        if (!child)
            return;

        DrawClipping(snapshot);
        DrawAdjustments(snapshot);
        _repairsHeight = ImGui.GetCursorPosY();
    }

    private void DrawAdjustments(Snapshot snapshot)
    {
        using var id = ImRaii.PushId("Adjust");
        if (_heelReader != null && _adjustments.HeelHeight == null && _heelReader != _reader)
            (_heelReader, _heelNote) = (null, null);

        // What is changed while it is saved would be lost, as the saved look is opened after that.
        var problem = _isSavingLab ? _isPreparingSpawn ? "The look is being prepared for GPose..." : "The look is being saved..."
            : _isLoading || _isUpdatingParts || _labChanged ? "The look is still loading..."
            : _reader == null ? "Choose a look first."
            : null;
        DrawBodySwap(problem ?? (_isMeasuringHeels ? "The shoes are being measured..." : null));
        DrawHeading("Hat and shoes");
        using (ImRaii.Disabled(problem != null || _isMeasuringHeels))
        {
            var fitsHair = _adjustments.FitsHair;
            if (ImGui.Checkbox("Keep hair under the hat", ref fitsHair))
                Adjust(_adjustments with { FitsHair = fitsHair });
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
            problem ?? "Presses the hair down so that it does not come through the hat of this look. Also for modded hair that was never made for hats.");
        if (_adjustments.FitsHair && _adjustmentNotes?.HairNote is { } hairNote)
            DrawAdjustmentNote(hairNote);

        using (ImRaii.Disabled(problem != null || _isMeasuringHeels))
        {
            var setsHeels = _adjustments.HeelHeight != null;
            if (ImGui.Checkbox("Set the height of the shoes", ref setsHeels))
            {
                if (setsHeels)
                    MeasureHeels(_reader!);
                else
                    Adjust(_adjustments with { HeelHeight = null });
            }
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
            problem ?? "Measures the soles and writes the height into the shoes, so that the feet do not sink into the floor.\n"
            + "In the game, the plugin Simple Heels reads it and lifts the character. The 3D viewer looks the same.");
        if (_adjustments.HeelHeight is { } height)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            using (ImRaii.Disabled(_isSavingLab))
                ImGui.SliderFloat("##Height", ref _heelHeight, -5f, 30f, "Lift by %.1f cm", ImGuiSliderFlags.AlwaysClamp);
            if (ImGui.IsItemDeactivatedAfterEdit() && MathF.Abs(_heelHeight - height * Centimeters) > 0.01f)
                Adjust(_adjustments with { HeelHeight = _heelHeight / Centimeters });
        }

        if ((_adjustments.HeelHeight == null ? _heelNote : _adjustmentNotes?.HeelNote ?? _heelNote) is { } heelNote)
            DrawAdjustmentNote(heelNote);
        DrawDyes(problem ?? (_isMeasuringHeels ? "The shoes are being measured..." : null));
        DrawNeck(problem ?? (_isMeasuringHeels ? "The shoes are being measured..." : null));
        DrawHeading("Pictures on skin and gear");
        DrawStamps(problem);
        DrawHeading("Move or export parts");
        DrawPartButtons(snapshot, problem);
        DrawAdjustmentHistory(problem ?? (_isSavingLab ? "The look is being saved..." : null));
        if (_adjustments == LookAdjustments.None)
            return;

        if (_labCharacter != null)
        {
            ImGui.TextDisabled("The outfit lab saves it like this.");
            return;
        }

        problem ??= GetUnsavedProblem(snapshot) ?? (_labError != null ? "This does not work."
            : _labLook == null ? "The look is still loading..."
            // The height would be missing in the saved look, and the box would be empty again.
            : _isMeasuringHeels ? "The shoes are being measured..."
            : _adjustments with { Bodies = [] } == LookAdjustments.None && _adjustmentNotes?.BodyResult is { ChangedPieces.Count: 0 }
                ? "No gear was reshaped, so there is nothing to save."
            : null);
        if (_labError is { } error)
            ImGui.TextWrapped(error);
        if (AlbumUi.Button("Save", FontAwesomeIcon.Check,
                problem ?? "Save it to this look as a new version. The old version stays in the list.",
                kind: AlbumButton.Primary, disabled: problem != null))
            SaveAsVersion(snapshot, ShownLabLook!, DescribeAdjustments());
        ImGui.SameLine();
        if (AlbumUi.Button("Save as new look...", null, problem ?? "Keep both looks in your album.", disabled: problem != null))
        {
            _labName = GetFreeLabName($"{snapshot.Name} outfit");
            ImGui.OpenPopup(AdjustSavePopupId);
        }

        DrawSavePopup(AdjustSavePopupId, problem, ShownLabLook, DescribeAdjustments());
        DrawWearButton(problem, () => ShownLabLook!);
    }

    private void DrawNeck(string? problem)
    {
        DrawHeading("Neck");
        using (ImRaii.Disabled(problem != null))
        {
            var joins = _adjustments.Seam != null;
            if (ImGui.Checkbox("Close the seam at the neck", ref joins))
                Adjust(_adjustments with { Seam = joins ? _seamSide : null });
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
            problem ?? "Puts the edges of the face and the body onto each other, and gives them the same light.\n"
            + "Use it when there is a line or a small gap at the neck, for example after you changed the face.");
        if (_adjustments.Seam is { } side)
        {
            using (ImRaii.Disabled(problem != null))
            using (ImRaii.PushIndent())
            {
                if (ImGui.RadioButton("Change the face", side == NeckSide.Face) && side != NeckSide.Face)
                    Adjust(_adjustments with { Seam = _seamSide = NeckSide.Face });
                ImGui.SameLine();
                if (ImGui.RadioButton("Change the body", side == NeckSide.Body) && side != NeckSide.Body)
                    Adjust(_adjustments with { Seam = _seamSide = NeckSide.Body });
            }

            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
                problem ?? "The face is usually best, because it stays the same when you change clothes.");
            if (_adjustmentNotes?.SeamNote is { } seamNote)
                DrawAdjustmentNote(seamNote);
        }

        using (ImRaii.Disabled(problem != null))
        {
            var matches = _adjustments.Neck != null;
            if (ImGui.Checkbox("Match the skin to the face", ref matches))
                // A gap between the models would still show as a line, so this closes it as well.
                Adjust(matches
                    ? _adjustments with { Neck = NeckMatch.Usual with { Fade = _neckFade / Centimeters }, Seam = _adjustments.Seam ?? _seamSide }
                    : _adjustments with { Neck = null });
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
            problem ?? "Removes the difference in color, shine and light between the face and the body, for example after you changed the face.\n"
            + "The skin of the body looks like the one of the face. Tattoos and details stay.\n"
            + "If only one of them has a painted neck, the body follows the face.\n"
            + "This also closes the seam, since both together leave the least of a line. You can turn that off again above.");
        if (_adjustments.Neck is not { } neck)
            return;

        using (ImRaii.Disabled(problem != null))
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            ImGui.SliderFloat("##NeckFade", ref _neckFade, NeckMatch.SmallestFade * Centimeters, NeckMatch.LargestFade * Centimeters,
                "Blend over %.0f cm", ImGuiSliderFlags.AlwaysClamp);
            if (ImGui.IsItemDeactivatedAfterEdit() && MathF.Abs(_neckFade - neck.Fade * Centimeters) > 0.1f)
                Adjust(_adjustments with { Neck = neck with { Fade = _neckFade / Centimeters } });
            var isWholeBody = neck.IsWholeBody;
            if (ImGui.Checkbox("Change the whole body", ref isWholeBody))
                Adjust(_adjustments with { Neck = neck with { IsWholeBody = isWholeBody } });
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
            problem ?? "Gives all of the body the tone of the face. Without it, only the skin close to the neck changes.");
        if (_adjustmentNotes?.NeckNote is { } note)
            DrawAdjustmentNote(note);
    }

    /// <summary> They work with the saved look. Moving a piece adds its own version. </summary>
    private void DrawPartButtons(Snapshot snapshot, string? problem)
    {
        if (_reader is not { } reader)
            return;

        problem ??= _labCharacter != null ? "Save the outfit as a look first."
            : HasUnsavedChanges ? "Save or undo your changes first." : null;
        var (path, shown, looks) = (snapshot.FullName, reader.ShownLook, reader.Looks);
        _itemMove ??= new ItemMove(_dellow);
        _itemMove.Draw(GetExportName(), $"{path}|{shown?.Timestamp}|{shown?.FileMapId}",
            () => SnapshotMixer.ReadLookAsync(path, shown), () =>
            {
                var bodies = CreateBodyLibrary(path);
                return changed => SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _changedItemService, changed, looks, shown,
                    bodies);
            }, problem, () =>
            {
                if (_snapshotPath != path)
                    return;

                // Shows the new version.
                _chosenLook = null;
                OpenSnapshot(path);
            }, saveProblem: GetUnsavedProblem(snapshot),
            text: AlbumUi.GetButtonWidth(ItemMove.ButtonText, FontAwesomeIcon.ExchangeAlt) <= ImGui.GetContentRegionAvail().X ? ItemMove.ButtonText : "Move a piece...");

        ImGui.SameLine();
        // In a narrow window, it goes below.
        if (ImGui.GetContentRegionAvail().X < AlbumUi.GetButtonWidth(PartsExport.ButtonText, FontAwesomeIcon.BoxOpen))
            ImGui.NewLine();
        _partsExport ??= new PartsExport(_dellow, _mainWindow);
        _partsExport.Draw(GetExportName(), $"{path}|{shown?.Timestamp}|{shown?.FileMapId}", () => path, shown, problem);

        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < AlbumUi.GetButtonWidth(PoseModExport.ButtonText, FontAwesomeIcon.Running))
            ImGui.NewLine();
        DrawPoseModButton();
    }

    private static void DrawAdjustmentNote(string text)
    {
        using var indent = ImRaii.PushIndent();
        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextWrapped(text);
    }

    private void DrawAdjustmentHistory(string? problem)
    {
        if (!_adjustmentHistory.CanUndo && !_adjustmentHistory.CanRedo)
            return;

        ImGui.Spacing();
        if (AlbumUi.Button("Undo", FontAwesomeIcon.Undo, problem ?? "Takes back the last change of the body, hat, shoes, dyes, neck or pictures.",
                disabled: problem != null || !_adjustmentHistory.CanUndo) && _adjustmentHistory.TryUndo(_adjustments, out var before))
            ShowAdjustments(before);
        ImGui.SameLine();
        if (AlbumUi.Button("Redo", FontAwesomeIcon.Redo, problem ?? "Does it again.",
                disabled: problem != null || !_adjustmentHistory.CanRedo) && _adjustmentHistory.TryRedo(_adjustments, out var after))
            ShowAdjustments(after);
    }

    private void ShowAdjustments(LookAdjustments adjustments)
    {
        StopPlacingStamp();
        (_editedStamp, _editedStampColor, _bodyNote) = (null, null, null);
        _chosenStamp = Math.Clamp(_chosenStamp, 0, Math.Max(0, adjustments.Stamps.Count - 1));
        if (adjustments.HeelHeight is { } height)
            _heelHeight = height * Centimeters;
        if (adjustments.Neck is { } neck)
            _neckFade = neck.Fade * Centimeters;
        if (adjustments.Seam is { } side)
            _seamSide = side;
        // Pictures alone are shown without reading the look again.
        var isOnlyPictures = adjustments.WithoutStamps() == _adjustments.WithoutStamps();
        _adjustments = adjustments;
        if (isOnlyPictures)
            ShowStamps(adjustments.Stamps);
        else
            _labChanged = true;
    }

    /// <summary> Takes something out that does not work anymore, also from the steps to undo. </summary>
    private void ConvertAdjustments(Func<LookAdjustments, LookAdjustments> convert)
    {
        _adjustments = convert(_adjustments);
        _adjustmentHistory.Update(_adjustments, convert);
    }

    private void Adjust(LookAdjustments adjustments)
    {
        _adjustmentHistory.Add(_adjustments);
        _adjustments = adjustments;
        _labChanged = true;
    }

    private static string Describe(HeelInfo info)
    {
        var saved = info.Saved is { } height
            ? string.Create(CultureInfo.InvariantCulture, $"Before, the shoes said {height * Centimeters:0.0} cm.")
            : "The shoes had no height.";
        return info.Measured <= 0f
            ? $"These shoes are flat, so they need no height. {saved}"
            : string.Create(CultureInfo.InvariantCulture, $"The soles are {info.Measured * Centimeters:0.0} cm below the floor. {saved}");
    }

    private void MeasureHeels(SnapshotModelReader reader)
    {
        _isMeasuringHeels = true;
        _dellow.ExecuteBackgroundTask(() =>
        {
            HeelInfo? info = null;
            string? note = null;
            try
            {
                lock (reader)
                    info = HeelHeight.Measure(reader);
                note = info == null ? "This look has no shoes." : Describe(info);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Heels] The shoes could not be measured: {ex}");
                note = $"The shoes could not be measured: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                _isMeasuringHeels = false;
                if (_reader != reader)
                    return;

                (_heelReader, _heelNote) = (reader, note);
                if (info == null)
                    return;

                // The soles of flat shoes are a bit higher than the floor in a model, but not while the character stands on it.
                var height = Math.Max(0f, info.Measured);
                _heelHeight = height * Centimeters;
                Adjust(_adjustments with { HeelHeight = height });
            });
            return Task.CompletedTask;
        });
    }

    private string DescribeAdjustments(bool hasFixedClipping = false)
    {
        var parts = new List<string>();
        if (hasFixedClipping)
            parts.Add(ClippingVersionName);
        if (_adjustments.Bodies.Count > 0)
            parts.Add(LookBodyFitter.Describe(_adjustments.Bodies));
        if (_adjustments.FitsHair)
            parts.Add("hair under the hat");
        if (_adjustments.Dyes.Count > 0)
            parts.Add("other dyes");
        if (_adjustments.HeelHeight != null)
            parts.Add("height of the shoes");
        if (_adjustments.Seam != null)
            parts.Add("closed seam at the neck");
        if (_adjustments.Neck != null)
            parts.Add("skin like the face");
        if (_adjustments.Stamps.Count > 0)
            parts.Add(_adjustments.Stamps.All(stamp => stamp.GearPath == null) ? "own tattoo" : "own picture");
        var text = string.Join(", ", parts);
        return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }

    private void SaveAsVersion(Snapshot snapshot, OutfitLabLook look, string description)
    {
        var addStamps = PrepareStamps();
        _isSavingLab = true;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            var isSaved = false;
            try
            {
                look = await addStamps(look).ConfigureAwait(false);
                await LookVersionWriter.SaveAsync(_dellow.SnapshotFileService, look, description).ConfigureAwait(false);
                isSaved = true;
                Notify.Success($"Saved to '{snapshot.Name}'.");
                _dellow.InvokeSnapshotsUpdated();
            }
            catch (Exception ex)
            {
                Notify.Error($"The look could not be saved.\n{ex.Message}");
                PluginLog.Error($"[Viewer] Could not save '{snapshot.Name}': {ex}");
            }

            _dellow.QueueAction(() =>
            {
                _isSavingLab = false;
                if (!isSaved || _snapshotPath != snapshot.FullName)
                    return;

                // The newest version has it all now. A picture that was being moved is not one of its own anymore.
                ForgetStamps();
                _adjustments = LookAdjustments.None;
                _chosenLook = null;
                OpenSnapshot(snapshot.FullName);
            });
        });
    }
}
