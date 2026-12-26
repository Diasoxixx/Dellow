using System.Threading;
using Dellow.Services.Bodies;
using Dellow.Services.ClippingFix;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The clipping fixer: reshapes the gear of the shown look where skin comes through it. </summary>
public sealed partial class ModelViewerWindow
{
    private const string ClippingSavePopupId = "Save fixed gear##ModelViewer";
    private const float SquareCentimeters = 10000f;
    // Less than this cannot be seen.
    private const float SmallestClipping = 0.1f / SquareCentimeters;
    private const int ClippingMoments = 2;

    // Each kind of pose bends the body in its own way. The numbers are the ones in the list of animations.
    private static readonly string[] ClippingPoses =
    [
        "Standing", "Standing pose 2", "Standing pose 4", "Standing pose 5", "Sitting on a chair 1", "Sitting on a chair 2",
        "Sitting on the ground 1", "Sitting on the ground 3", "Lying down 1"
    ];

    /// <summary> Gear that was reshaped, but is not saved. </summary>
    /// <param name="Reader"> The look that it is for. </param>
    /// <param name="Result"> What is shown, without the gear that was left out since then. </param>
    /// <param name="Look"> The same look with the new gear, or null if nothing changes. </param>
    /// <param name="Unchanged"> The gear that was left out when the fix was made, so that it has none. </param>
    /// <param name="CanFix"> Whether moving any gear helps. </param>
    /// <param name="Body"> The body mods whose whole shape was the guide, or null if there was only the skin of the look. </param>
    private sealed record ClippingFix(SnapshotModelReader Reader, ClippingResult Result, OutfitLabLook? Look,
        IReadOnlySet<string> Unchanged, bool CanFix, string? Body);

    private bool _isClippingOpen;
    // In centimeters.
    private float _clippingMove = 2f;
    private ClippingFix? _clippingFix;
    private bool _showsClippingFix = true;
    // The slots of the gear that keeps its shape. Stays while the window is open, also when the outfit changes.
    private readonly HashSet<EquipSlot> _unfixedSlots = [];
    private bool _isChoosingClipping;
    private int _clippingChoice;
    private string? _clippingError;
    private SnapshotModelReader? _clippingErrorReader;

    // The look that is being worked on, or null.
    private SnapshotModelReader? _clippingReader;
    private CancellationTokenSource? _clippingCancellation;
    private volatile string _clippingStep = string.Empty;
    private volatile float _clippingProgress;

    /// <summary> The new gear of the look that is shown, if it is turned on. </summary>
    private ClippingFix? ShownClippingFix
        => _showsClippingFix && _clippingFix is { Look: not null } fix && fix.Reader == _reader ? fix : null;

    /// <summary> The look of the outfit lab the way it is shown. </summary>
    private OutfitLabLook? ShownLabLook
        => _labLook == null ? null : ShownClippingFix?.Look ?? _labLook;

    private void DrawClippingButton()
    {
        if (UiHelpers.ButtonEx("Fix clipping", _isClippingOpen
                ? "Hide the clipping fixer and the other changes."
                : "Find skin that comes through the gear in different poses, and reshape the gear.\nThe choices for body and size, hat, shoes and tattoos are here as well.", default))
            _isClippingOpen = !_isClippingOpen;
    }

    private void DrawClipping(Snapshot snapshot)
    {
        ForgetOldClipping();
        if (!_isClippingOpen)
            return;

        using var id = ImRaii.PushId("Clipping");
        ImGui.Separator();
        if (_clippingReader != null)
        {
            UiHelpers.DrawLoadingText(_clippingStep, _clippingProgress > 0f ? _clippingProgress : null);
            ImGui.SameLine();
            if (UiHelpers.ButtonEx("Cancel", "Stop and keep the gear as it is.", default))
                StopClipping();
            ImGui.Separator();
            return;
        }

        if (_round is { Work: RoundWork.FixClipping })
        {
            // It saves this by itself.
            UiHelpers.DrawLoadingText("Working on the chosen looks...");
            ImGui.Separator();
            return;
        }

        var problem = _isLoading || _isUpdatingParts ? "The look is still loading..."
            : _isOpeningAnimator ? "The poses are still loading..."
            : _reader == null || _animator == null || !_showsCharacter ? "Show the whole character first."
            : _isChoosingClipping ? "The gear is being changed..."
            : _reader.WornClothes is { Count: > 0 } clothes && clothes.All(piece => _unfixedSlots.Contains(piece.Slot))
                ? "Tick the gear to fix first."
            : null;
        if (UiHelpers.ButtonEx(_clippingFix == null ? "Start" : "Start again", problem
                ?? "Checks standing, sitting and lying poses, and the pose that is shown now. Your look is not changed.",
                default, problem != null))
            StartClipping(_reader!, _animator!);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(ImGui.GetContentRegionAvail().X, 1f));
        ImGui.SliderFloat("##Move", ref _clippingMove, 0.3f, 3f, "Move the gear by up to %.1f cm", ImGuiSliderFlags.AlwaysClamp);
        Im.Tooltip.OnHover("Lower values keep the shape of the gear. Higher values also fix gear that was made for another body."u8);

        if (_reader != null)
            DrawClippingGear(_reader);
        if (_clippingError != null)
            ImGui.TextWrapped(_clippingError);
        else if (_clippingFix is { } fix)
            DrawClippingResult(snapshot, fix);
        ImGui.Separator();
    }

    /// <summary> Picks which gear is fixed. After a fix, this gives a piece its old shape back or takes the new one again. </summary>
    private void DrawClippingGear(SnapshotModelReader reader)
    {
        var pieces = reader.WornClothes;
        if (pieces.Count == 0)
            return;

        Im.Text("Gear to fix"u8);
        foreach (var (index, piece) in pieces.Index())
        {
            using var id = ImRaii.PushId(index);
            var isChosen = !_unfixedSlots.Contains(piece.Slot);
            if (ImGui.Checkbox(piece.Name, ref isChosen))
            {
                if (isChosen)
                    _unfixedSlots.Remove(piece.Slot);
                else
                    _unfixedSlots.Add(piece.Slot);
                if (_clippingFix is { } old)
                    ChooseClippingGear(old);
            }

            Im.Tooltip.OnHover("Untick it to keep the shape of this piece as it is."u8);
            if (_clippingFix is not { } fix)
                continue;

            var area = fix.Result.Gear.GetValueOrDefault(piece.ModelPath);
            var count = fix.Result.Areas.Count;
            ImGui.SameLine();
            ImGui.TextDisabled(isChosen && fix.Unchanged.Contains(piece.ModelPath) ? "press Start again to fix it"
                : area.Before / count < SmallestClipping && area.After / count < SmallestClipping ? "nothing comes through"
                : !isChosen ? $"{FormatArea(area.After / count)}, not fixed"
                : $"{FormatArea(area.Before / count)} before, {FormatArea(area.After / count)} after");
        }
    }

    private HashSet<string> GetUnfixedModels(SnapshotModelReader reader)
        => reader.WornClothes.Where(piece => _unfixedSlots.Contains(piece.Slot)).Select(piece => piece.ModelPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary> Uses the fix that is there for the gear that is ticked now, which is much quicker than a new one. </summary>
    private void ChooseClippingGear(ClippingFix fix)
    {
        var reader = fix.Reader;
        var unchanged = GetUnfixedModels(reader);
        var problems = _labLook?.Problems ?? [];
        var choice = ++_clippingChoice;
        _isChoosingClipping = true;
        _dellow.ExecuteBackgroundTask(() =>
        {
            try
            {
                var result = fix.Result.KeepUnchanged(unchanged);
                OutfitLabLook? look = null;
                if (fix.CanFix && result.Moves.Count > 0)
                    lock (reader)
                        look = GearReshaper.Apply(reader, result.Moves, problems);
                Finish(() =>
                {
                    _clippingFix = fix with { Result = result, Look = look };
                    _partsChanged = true;
                });
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Clipping] The gear could not be changed: {ex}");
                Finish(() => (_clippingError, _clippingErrorReader) = ($"This does not work: {ex.Message}", reader));
            }

            return Task.CompletedTask;
        });
        return;

        void Finish(Action action)
            => _dellow.QueueAction(() =>
            {
                // Something else was picked in the meantime.
                if (choice != _clippingChoice)
                    return;

                _isChoosingClipping = false;
                if (_clippingFix?.Reader == reader && _reader == reader)
                    action();
            });
    }

    private void DrawClippingResult(Snapshot snapshot, ClippingFix fix)
    {
        var result = fix.Result;
        ImGui.TextWrapped(fix.Body != null
            ? $"Used the full body shape: {fix.Body}"
            : "Used only the visible skin, because Dellow does not know this body.");
        Im.Tooltip.OnHover(fix.Body != null
            ? "Dellow knows the body that the gear was made for, also where its skin was left out. Hands and feet are still estimated from the skin."u8
            : "The fix works like in older versions. If you install the body mod, Dellow can use its full shape. Lalafell always use the visible skin."u8);
        if (fix.Look == null)
        {
            ImGui.TextWrapped(result.CoveredArea <= 0f ? "This look has no skin below its gear, so nothing can come through."
                : result.Before < SmallestClipping ? "No skin comes through the gear in these poses."
                : fix.CanFix ? "None of the ticked gear has a fix."
                : "Some skin comes through the gear, but moving the ticked gear does not make it better.");
            return;
        }

        var count = result.Areas.Count;
        ImGui.TextWrapped($"Skin that comes through: {FormatArea(result.Before / count)} before, {FormatArea(result.After / count)} after (average of all poses)");
        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover(string.Join('\n', result.Areas.GroupBy(area => area.Pose).Select(group =>
                $"{group.Key}: {FormatArea(group.Max(area => area.Before))} before, {FormatArea(group.Max(area => area.After))} after")));

        if (ImGui.Checkbox("Show the fixed gear", ref _showsClippingFix))
            _partsChanged = true;
        Im.Tooltip.OnHover("Turn it off and on to compare."u8);
        if (_labCharacter != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(_showsClippingFix ? "The outfit lab saves it like this." : "The outfit lab saves the gear without the fix.");
            return;
        }

        var problem = GetUnsavedProblem(snapshot) ?? (_isSavingLab ? _isPreparingSpawn ? "The look is being prepared for GPose..." : "The look is being saved..." : _isChoosingClipping ? "The gear is being changed..."
            : _isMeasuringHeels ? "The shoes are being measured..." : null);
        if (UiHelpers.ButtonEx("Save", problem ?? "Save it to this look as a new version. The old version stays in the list.", default, problem != null))
            SaveAsVersion(snapshot, fix.Look, DescribeAdjustments(true));
        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Save as new look...", problem ?? "Keep the look with the fixed gear in your list.", default, problem != null))
        {
            _labName = GetFreeLabName($"{snapshot.Name} fixed");
            ImGui.OpenPopup(ClippingSavePopupId);
        }

        var wearProblem = problem;
        DrawSavePopup(ClippingSavePopupId, problem, fix.Look, DescribeAdjustments(true));
        ImGui.SameLine();
        problem = _isSavingLab ? _isPreparingSpawn ? "The look is being prepared for GPose..." : "The look is being saved..." : _isChoosingClipping ? "The gear is being changed..." : _isMeasuringHeels ? "The shoes are being measured..." : GetSpawnProblem();
        if (UiHelpers.ButtonEx("Spawn in GPose", problem ?? "Spawn a new actor with Brio that wears the fixed gear, without saving it.",
                default, problem != null))
            SpawnLab(fix.Look);
        DrawWearButton(wearProblem, () => fix.Look);
    }

    private static string FormatArea(float area)
        => string.Create(CultureInfo.InvariantCulture, $"{area * SquareCentimeters:0.0} cm²");

    /// <summary> What was found only counts for the look that it was found in. </summary>
    private void ForgetOldClipping()
    {
        if (_clippingReader != null && _clippingReader != _reader)
            StopClipping();
        if (_clippingFix != null && _clippingFix.Reader != _reader)
        {
            _clippingFix = null;
            ++_clippingChoice;
            _isChoosingClipping = false;
        }

        if (_clippingError != null && _clippingErrorReader != _reader)
            _clippingError = null;
    }

    private void StopClipping()
    {
        _clippingCancellation?.Cancel();
        _clippingCancellation = null;
        _clippingReader = null;
    }

    private void StartClipping(SnapshotModelReader reader, CharacterAnimator animator)
    {
        if (ShownClippingFix != null)
            _partsChanged = true;
        _clippingFix = null;
        _clippingError = null;
        _clippingReader = reader;
        _clippingStep = "Reading the poses...";
        _clippingProgress = 0f;
        var source = _clippingCancellation = new CancellationTokenSource();
        var cancellation = source.Token;
        var unchanged = GetUnfixedModels(reader);
        var options = new ClippingOptions(_clippingMove / 100f, unchanged);
        var problems = _labLook?.Problems ?? [];
        var recognizer = _dellow.LookBodies.GetRecognizer();
        var animations = ClippingPoses.Select(name => _animations.FirstOrDefault(animation
            => animation.Group == AnimationCatalog.PoseGroup && animation.Name == name)).OfType<AnimationEntry>().ToArray();

        // Poses are read one after another, and the ones that are picked in the meantime wait for these.
        BeginPose();
        var previous = _poseTask;
        var poses = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                ViewerModel model;
                lock (reader)
                    model = reader.ReadCharacter(reader.Parts.Where(part => part != ViewerPart.Weapons).ToHashSet());
                var samples = await animator.SampleAsync(animations, ClippingMoments, model.Bones, cancellation).ConfigureAwait(false);
                return (model, samples);
            }
            finally
            {
                _dellow.QueueAction(() => FinishPose(false));
            }
        }, CancellationToken.None);
        // Whether it works is of no interest to the next pose.
        _poseTask = poses.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        _ = Task.Run(async () =>
        {
            try
            {
                var (model, samples) = await poses.ConfigureAwait(false);
                _clippingStep = "Looking for the body below the gear...";
                var guide = CreateBodyGuide(reader, recognizer);
                cancellation.ThrowIfCancellationRequested();
                _clippingStep = "Looking for clipping and reshaping the gear...";
                var result = ClippingFixer.Fix(model, samples.Select(sample => new ClippingPose(sample.Name, sample.Bones)).ToArray(),
                    options, progress => _clippingProgress = progress, cancellation, guide);
                OutfitLabLook? look = null;
                var canFix = result.Moves.Count > 0 && result.Before - result.After >= SmallestClipping;
                if (canFix)
                    lock (reader)
                        look = GearReshaper.Apply(reader, result.Moves, problems);
                Finish(() =>
                {
                    _clippingFix = new ClippingFix(reader, result, look, unchanged, canFix, guide?.Description);
                    _showsClippingFix = true;
                    _partsChanged |= look != null;
                });
            }
            catch (OperationCanceledException)
            {
                // Nothing is changed yet.
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Clipping] The gear could not be fixed: {ex}");
                Finish(() => (_clippingError, _clippingErrorReader) = ($"This does not work: {ex.Message}", reader));
            }
        }, CancellationToken.None);
        return;

        void Finish(Action action)
            => _dellow.QueueAction(() =>
            {
                if (_clippingCancellation != source || _clippingReader != reader)
                    return;

                _clippingCancellation = null;
                _clippingReader = null;
                action();
            });
    }

    /// <summary> The fix also works without the shape of the body, so nothing that goes wrong here may stop it. </summary>
    private static BodyGuide? CreateBodyGuide(SnapshotModelReader reader, Lazy<BodyRecognizer> recognizer)
    {
        try
        {
            // The first time, this reads the installed body mods.
            var bodies = recognizer.Value;
            lock (reader)
                return BodyGuide.Create(reader, bodies);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Clipping] The body of the look could not be read, so only its skin is used: {ex}");
            return null;
        }
    }

    /// <summary> Puts the new shape of the gear on a model that was read without it. </summary>
    private ViewerModel ApplyClippingFix(ViewerModel model)
        => ShownClippingFix is not { } fix
            ? model
            : model with
            {
                Meshes = model.Meshes.Select(mesh
                    => fix.Result.Moves.TryGetValue(new MeshKey(mesh.ModelPath, mesh.MeshIndex), out var moves)
                       && moves.Length == mesh.Vertices.Length
                        ? mesh with
                        {
                            Vertices = mesh.Vertices.Select((vertex, i) => vertex with { Position = vertex.Position + moves[i] }).ToArray()
                        }
                        : mesh).ToArray()
            };
}
