using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;

namespace Dellow.UI.Windows;

/// <summary> Small changes of the shown look: gear for another body, hair that comes through the hat, and shoes that sink into the floor. </summary>
public sealed partial class ModelViewerWindow
{
    private const string AdjustSavePopupId = "Save adjusted look##ModelViewer";
    private const float Centimeters = 100f;

    // These belong to the shown snapshot, and go away with it.
    private LookAdjustments _adjustments = LookAdjustments.None;
    private AdjustedLook? _adjustmentNotes;
    // While the slider moves, in centimeters.
    private float _heelHeight;
    private bool _isMeasuringHeels;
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
        DrawHeading("Pictures on skin and gear");
        DrawStamps(problem);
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
            SaveAdjusted(snapshot, ShownLabLook!);
        ImGui.SameLine();
        if (AlbumUi.Button("Save as new look...", null, problem ?? "Keep both looks in your album.", disabled: problem != null))
        {
            _labName = GetFreeLabName($"{snapshot.Name} outfit");
            ImGui.OpenPopup(AdjustSavePopupId);
        }

        DrawSavePopup(AdjustSavePopupId, problem, ShownLabLook, DescribeAdjustments());
    }

    private static void DrawAdjustmentNote(string text)
    {
        using var indent = ImRaii.PushIndent();
        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextWrapped(text);
    }

    private void Adjust(LookAdjustments adjustments)
    {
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

    private string DescribeAdjustments()
    {
        var parts = _adjustments.Bodies.GroupBy(target => target.Name).Select(group =>
        {
            var sizes = string.Join(", ", group.Select(target => target.Size).Where(size => size.Length > 0).Distinct());
            return sizes.Length > 0 ? $"gear for {group.Key} ({sizes})" : $"gear for {group.Key}";
        }).ToList();
        if (_adjustments.FitsHair)
            parts.Add("hair under the hat");
        if (_adjustments.Dyes.Count > 0)
            parts.Add("other dyes");
        if (_adjustments.HeelHeight != null)
            parts.Add("height of the shoes");
        if (_adjustments.Stamps.Count > 0)
            parts.Add(_adjustments.Stamps.All(stamp => stamp.GearPath == null) ? "own tattoo" : "own picture");
        var text = string.Join(", ", parts);
        return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }

    private void SaveAdjusted(Snapshot snapshot, OutfitLabLook look)
    {
        var description = DescribeAdjustments();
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
