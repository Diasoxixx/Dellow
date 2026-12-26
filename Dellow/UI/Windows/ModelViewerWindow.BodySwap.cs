using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> Reshapes the gear of the shown look for another body mod, or for another size of the same one. </summary>
public sealed partial class ModelViewerWindow
{
    private const string KeepBodyName = "Keep the body";
    private const string KeepSizeName = "Keep the size";

    /// <summary> Asked for by another page before the look is there. </summary>
    /// <param name="Wearer"> The body that the gear shall fit, or null to choose nothing. </param>
    private sealed record BodyRequest(string SnapshotPath, LookBody? Wearer, string WearerName);

    /// <summary> What is shown, without the changes that were made to it here. </summary>
    /// <param name="Open"> Opens it with the shape that the gear had before. </param>
    private sealed record BodyLook(GlamourerHistoryEntry? Entry, IReadOnlyList<OutfitLabChoice> Choices, Func<Task<SnapshotModelReader>> Open);

    /// <param name="Body"> Null to keep the one that is there. </param>
    private sealed record BodyPick(BodyModChoice? Body);

    private BodyLook? _bodyLook;
    // Null while they are read, and as long as nobody needs them.
    private BodyChoices? _bodyChoices;
    private Lazy<BodyRecognizer>? _bodyRecognizer;
    private bool _isReadingBody;
    private int _bodyVersion;
    private string? _bodyProblem;
    private string? _bodyNote;
    private string _bodyFilter = string.Empty;
    private BodyRequest? _bodyRequest;
    // The place is only certain once the choices are there.
    private bool _scrollsToBody;

    /// <summary> Shows a look with the choices for its body in view. </summary>
    /// <param name="wearer"> Chooses what makes the gear fit this body. </param>
    internal void ShowBody(string snapshotPath, LookBody? wearer = null, string wearerName = "")
    {
        _bodyRequest = new BodyRequest(snapshotPath, wearer, wearerName);
        // On its page, the choices are always there.
        if (IsOpen)
            _isClippingOpen = true;
        Show(snapshotPath);
    }

    private void SetBodyLook(GlamourerHistoryEntry? entry, IReadOnlyList<OutfitLabChoice>? choices, Func<Task<SnapshotModelReader>> open)
    {
        choices ??= [];
        // Changes that were made here do not change what there is to choose.
        if (_bodyLook is not { } last || last.Entry != entry || !last.Choices.SequenceEqual(choices))
            ForgetBodyChoices();
        _bodyLook = new BodyLook(entry, choices, open);
    }

    private void ForgetBodyLook()
    {
        ForgetBodyChoices();
        _bodyLook = null;
    }

    private void ForgetBodyChoices()
    {
        ++_bodyVersion;
        _isReadingBody = false;
        _bodyChoices = null;
        _bodyProblem = null;
        _bodyNote = null;
    }

    /// <summary> Finds out once for each look what it can be reshaped for. </summary>
    private void UpdateBodyChoices()
    {
        var recognizer = _dellow.LookBodies.GetRecognizer();
        if (_bodyRecognizer != recognizer)
        {
            ForgetBodyChoices();
            _bodyRecognizer = recognizer;
        }

        if (_bodyLook is not { } look || _bodyChoices != null || _bodyProblem != null || _isReadingBody || _isLoading || _isUpdatingParts)
            return;

        _isReadingBody = true;
        var version = _bodyVersion;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            BodyChoices? choices = null;
            string? problem = null;
            try
            {
                // The first time, this reads the installed body mods. The picture does not have to wait for it.
                var bodies = recognizer.Value;
                var reader = await look.Open().ConfigureAwait(false);
                LookBody body;
                lock (reader)
                    body = reader.ReadBody(bodies);
                choices = BodyChoices.Create(body, bodies.Shapes);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Body] The body of the look could not be read: {ex}");
                problem = $"The body could not be read: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                if (version != _bodyVersion)
                    return;

                (_isReadingBody, _bodyChoices, _bodyProblem) = (false, choices, problem);
                if (choices != null)
                    UseBodyChoices(choices);
                else
                    _bodyRequest = null;
            });
        });
    }

    /// <summary> Drops what does not work with this outfit, and chooses what was asked for. </summary>
    private void UseBodyChoices(BodyChoices choices)
    {
        var dropped = _adjustments.Bodies.Where(target => choices.FindPart(target.Slot)?.Find(target) == null).ToArray();
        if (dropped.Length > 0)
        {
            // The user did not do this, so it is no step to undo.
            ConvertAdjustments(adjustments => adjustments with { Bodies = adjustments.Bodies.Except(dropped).ToArray() });
            _labChanged = true;
            _bodyNote = $"This outfit cannot get {string.Join(" or ", dropped.Select(DescribeTarget))}, so that is not chosen anymore.";
        }

        // Without a path, the look that was asked for is still to be opened.
        if (_bodyRequest is not { } request || _snapshotPath == null)
            return;

        _bodyRequest = null;
        if (request.SnapshotPath != _snapshotPath)
            return;

        _scrollsToBody = true;
        if (request.Wearer is not { } wearer)
            return;

        var targets = choices.GetTargetsFor(wearer);
        if (targets.Count == 0)
        {
            _bodyNote = $"Nothing can be set for the body of {request.WearerName}. "
                        + (BodyChoices.GetFitProblem(choices.Body, wearer) ?? "The list below does not have it.");
            return;
        }

        SetBodyTargets(targets);
        _bodyNote = $"Set to the body of {request.WearerName}.";
        // The rest of the outfit keeps its body, which can leave gaps.
        var missing = choices.Parts.Where(part => part.CanChange && wearer.FindPart(part.Slot) is not { IsKnown: true })
            .Select(part => GetBodyPartName(part.Slot).ToLowerInvariant()).ToArray();
        if (missing.Length > 0)
            _bodyNote += $" The body for the {string.Join(" and ", missing)} is not known there, so choose it yourself.";
    }


    private void DrawBodySwap(string? problem)
    {
        using var id = ImRaii.PushId("BodySwap");
        UpdateBodyChoices();
        DrawHeading("Body and size");
        if (_scrollsToBody || (_bodyRequest != null && _bodyRequest.SnapshotPath == _snapshotPath && _error == null))
        {
            ImGui.SetScrollHereY(0f);
            _scrollsToBody = false;
        }

        if (_bodyProblem is { } bodyProblem)
        {
            ImGui.TextWrapped(bodyProblem);
            return;
        }

        if (_bodyChoices is not { } choices)
        {
            if (_bodyLook != null || _isLoading)
                UiHelpers.DrawLoadingText("Looking for the body...");
            return;
        }

        if (_bodyNote is { } note)
            ImGui.TextWrapped(note);
        if (choices.SharedNames.Count > 0)
            DrawSharedBody(choices, problem);
        var canChange = false;
        foreach (var part in choices.Parts)
        {
            canChange |= part.CanChange;
            // Most body mods have no own hands and feet, so nothing is missing there.
            if (part.CanChange || part.Slot is EquipSlot.Body or EquipSlot.Legs)
                DrawBodyPart(choices, part, problem);
        }

        if (!canChange)
        {
            DrawBodyHint(choices.Body.Kind.Length == 0
                ? "Dellow finds the body by the skin in the gear."
                : "Dellow can only reshape gear for bodies that it knows. If you install the body mod in Penumbra, Dellow can learn it: "
                  + "press the button with the two arrows on the Body page of the look after that.");
            return;
        }

        if (_adjustments.Bodies.Count > 0 && _adjustmentNotes?.BodyResult is { } result)
            DrawBodyResult(result);
        DrawBodyHint(GetKindHint(choices.Body));
        DrawBodyHint("Tight clothes work best. After this, loose skirts and thick armor can need Fix clipping.");
    }

    private static void DrawBodyHint(string text)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextWrapped(text);
    }

    private static string GetKindHint(LookBody body)
    {
        var isFemale = body.Pieces.Values.Any(piece => piece.IsFemale);
        return $"Only bodies for {BodyKinds.GetName(body.Kind, isFemale)} textures are in the lists, since the skin would look wrong on others.";
    }

    private void DrawBodyResult(BodySwapResult result)
    {
        if (result.ChangedPieces.Count > 0)
            ImGui.TextWrapped($"Reshaped: {string.Join(", ", result.ChangedPieces)}.");
        else if (result.Problems.Count == 0)
            ImGui.TextWrapped("No gear had to be reshaped.");
        foreach (var problem in result.Problems)
        {
            UiHelpers.DrawStatusIcon(FontAwesomeIcon.ExclamationTriangle, new Vector4(1f, 0.75f, 0.2f, 1f));
            ImGui.SameLine();
            ImGui.TextWrapped(problem);
        }
    }

    /// <summary> Sets the same body mod for everything at once. The sizes have other names for each part, so those stay separate. </summary>
    private void DrawSharedBody(BodyChoices choices, string? problem)
    {
        using var id = ImRaii.PushId("Shared");
        var parts = choices.Parts.Where(part => part.CanChange).ToArray();
        var names = parts.Select(part => GetTarget(part.Slot)?.Name).Distinct().ToArray();
        Im.Text("All parts"u8);
        var preview = names.Length > 1 ? "Mixed" : names[0] ?? KeepBodyName;
        // Whether a body is related is the same for all parts of a look that belong together.
        var bodies = choices.SharedNames.Select(name => parts[0].FindBody(name)!).ToArray();
        if (DrawBodyCombo(preview, names.Length > 1 ? null : names[0], names is [null], bodies, null, ImGui.GetContentRegionAvail().X, problem)
            is not { } pick)
            return;

        SetBodyTargets(pick.Body == null
            ? []
            : parts.Select(part => part.ChangeBody(part.FindBody(pick.Body.Name)!, GetTarget(part.Slot))).OfType<BodyTarget>().ToArray());
    }

    private void DrawBodyPart(BodyChoices choices, BodyPartChoices part, string? problem)
    {
        using var id = ImRaii.PushId((int)part.Slot);
        var target = GetTarget(part.Slot);
        var name = GetBodyPartName(part.Slot);
        if (!part.CanChange)
        {
            ImGui.TextWrapped($"{name}: {GetMissingBody(choices.Body, part)}");
            return;
        }

        ImGui.TextWrapped(target == null ? $"{name}: {part.Current!.Name}" : $"{name}: {part.Current!.Name} to {DescribeTarget(target)}");
        var spacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var width = (ImGui.GetContentRegionAvail().X - spacing) / 2f;
        var currentName = part.Current.Shapes[0].Name;
        if (DrawBodyCombo(target?.Name ?? KeepBodyName, target?.Name, target == null, part.Bodies, currentName, width, problem) is { } pick)
            SetBodyTarget(part.Slot, pick.Body == null ? null : part.ChangeBody(pick.Body, target));
        ImGui.SameLine(0f, spacing);
        if (part.FindBody(target?.Name ?? currentName) is { } body)
            DrawSizeCombo(part, body, target, target == null || target.Name == currentName, width, problem);
    }

    /// <param name="chosenName"> The body mod that is chosen, or null. </param>
    /// <param name="currentName"> The body mod that the gear has now, or null if there is more than one. </param>
    /// <returns> Null if nothing was clicked. </returns>
    private BodyPick? DrawBodyCombo(string preview, string? chosenName, bool isKept,
        IReadOnlyList<BodyModChoice> bodies, string? currentName, float width, string? problem)
    {
        BodyPick? pick = null;
        using var disabled = ImRaii.Disabled(problem != null);
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##Body", ShortenPreview(preview, width), ImGuiComboFlags.HeightLargest))
        {
            if (combo)
            {
                if (ImGui.IsWindowAppearing())
                {
                    _bodyFilter = string.Empty;
                    ImGui.SetKeyboardFocusHere();
                }

                var scale = ImGuiHelpers.GlobalScale;
                ImGui.SetNextItemWidth(240f * scale);
                ImGui.InputTextWithHint("##Filter", "Search for a body mod...", ref _bodyFilter, 64);
                using (var list = ImRaii.Child("##Bodies", new Vector2(240f, 300f) * scale, false))
                {
                    if (list)
                        pick = DrawBodies(bodies, chosenName, isKept, currentName);
                }

                if (pick != null)
                    ImGui.CloseCurrentPopup();
                return pick;
            }
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, problem ?? "The body mod that the gear is reshaped for. It keeps the size if the other body has it.");
        return null;
    }

    private BodyPick? DrawBodies(IReadOnlyList<BodyModChoice> bodies, string? chosenName, bool isKept, string? currentName)
    {
        BodyPick? pick = null;
        if (_bodyFilter.Length == 0 && ImGui.Selectable(KeepBodyName, isKept))
            pick = new BodyPick(null);

        bool? isRelated = null;
        foreach (var body in bodies)
        {
            if (!body.Name.Contains(_bodyFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (body.IsRelated != isRelated)
            {
                isRelated = body.IsRelated;
                ImGui.Spacing();
                ImGui.TextDisabled(body.IsRelated ? "Related bodies" : "Other bodies");
                ImGui.Separator();
            }

            if (ImGui.Selectable(body.Name == currentName ? $"{body.Name} (now)##{body.Name}" : body.Name, body.Name == chosenName))
                pick = new BodyPick(body);
            if (body.Sizes.Count > 1 && ImGui.IsItemHovered())
                Im.Tooltip.OnHover($"Sizes: {string.Join(", ", body.Sizes.Select(size => GetSizeName(size.Size)))}");
        }

        if (isRelated == null && _bodyFilter.Length > 0)
            ImGui.TextDisabled("Nothing has this name.");
        return pick;
    }

    /// <param name="canKeep"> Whether these are the sizes of the body that is there now. </param>
    private void DrawSizeCombo(BodyPartChoices part, BodyModChoice body, BodyTarget? target, bool canKeep, float width, string? problem)
    {
        if (body.Sizes.Count == 1)
            problem ??= $"Dellow knows only one size of {body.Name}.";
        using var disabled = ImRaii.Disabled(problem != null);
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##Size", ShortenPreview(target == null ? KeepSizeName : GetSizeName(target.Size), width),
                   ImGuiComboFlags.HeightLarge))
        {
            if (combo)
            {
                if (canKeep && ImGui.Selectable(KeepSizeName, target == null))
                    SetBodyTarget(part.Slot, null);
                ImGui.TextDisabled($"Sizes of {body.Name}");
                ImGui.Separator();
                foreach (var (index, shape) in body.Sizes.Index())
                {
                    using var id = ImRaii.PushId(index);
                    // Choosing exactly what is there already is the same as keeping it.
                    var next = part.CreateTarget(shape);
                    if (ImGui.Selectable(next == null ? $"{GetSizeName(shape.Size)} (now)" : GetSizeName(shape.Size), target != null && target.Matches(shape)))
                        SetBodyTarget(part.Slot, next);
                }

                return;
            }
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, problem ?? "The size that the gear is reshaped for.");
    }

    private static string ShortenPreview(string text, float width)
        => AlbumUi.Shorten(text, width - ImGui.GetFrameHeight() - ImGui.GetStyle().FramePadding.X * 2f);

    private BodyTarget? GetTarget(EquipSlot slot)
        => _adjustments.Bodies.FirstOrDefault(target => target.Slot == slot);

    private void SetBodyTarget(EquipSlot slot, BodyTarget? target)
        => SetBodyTargets([.. _adjustments.Bodies.Where(other => other.Slot != slot), .. target == null ? [] : new[] { target }]);

    private void SetBodyTargets(IEnumerable<BodyTarget> targets)
    {
        _bodyNote = null;
        // Always in the same order, so that the same choices are equal.
        var bodies = targets.OrderBy(target => target.Slot).ToArray();
        if (!bodies.SequenceEqual(_adjustments.Bodies))
            Adjust(_adjustments with { Bodies = bodies });
    }

    private static string DescribeTarget(BodyTarget target)
        => target.Size.Length == 0 ? target.Name : $"{target.Name} ({target.Size})";

    private static string GetSizeName(string size)
        => size.Length == 0 ? "Standard" : size;

    private static string GetBodyPartName(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Body => "Chest",
            EquipSlot.Legs => "Legs",
            EquipSlot.Hands => "Hands",
            _ => "Feet"
        };

    /// <summary> Why there is nothing to choose for a part. </summary>
    private static string GetMissingBody(LookBody body, BodyPartChoices part)
        => part.Current switch
        {
            { IsKnown: true } current => $"{current.Name}. Dellow knows no other body for these textures.",
            { } current => $"{current.Name}, but not the same. Dellow does not know this one.",
            null when body.Pieces.GetValueOrDefault(part.Slot) is { HasSkin: true } piece
                => $"unknown body for {BodyKinds.GetName(piece.Kind, piece.IsFemale)} textures.",
            null => "no skin is visible there."
        };
}
