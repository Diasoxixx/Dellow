using Dellow.Common;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Dalamud.Interface.Textures;
using Luna;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private static readonly SubRace[] Clans =
        Enum.GetValues<SubRace>().Where(clan => clan != SubRace.Unknown).ToArray();

    private readonly SnapshotCombo _raceWearerCombo;
    private string? _racePath;
    private GlamourerHistory? _raceHistory;
    private RaceResult? _raceKnownResult;
    private bool _raceConversionInProgress;
    private SubRace _raceClan = SubRace.Raen;
    private bool _raceFemale;
    private (SubRace Clan, bool Female)? _raceSource;
    private bool _raceUseWearer;
    private bool _raceHair = true;
    private bool _raceTail = true;
    private bool _raceGear = true;
    private bool _raceAccessories = true;
    private bool _raceAnimations = true;
    private bool _raceRefine = true;
    private string _raceName = string.Empty;
    private (SubRace Clan, bool Female)? _raceWearer;
    private RaceSlots? _raceSlots;
    private ushort? _raceHairSlot;
    private ushort? _raceTailSlot;
    private PartAdjustment _raceHairAdjustment = PartAdjustment.None;
    private PartAdjustment _raceTailAdjustment = PartAdjustment.None;
    private RaceResult? _lastRaceConversion;
    private bool _canReplaceRaceResult;
    private bool _replaceRaceResult;

    /// <summary> What the converted hair and tail can replace on a race. </summary>
    private sealed record RaceSlots((SubRace Clan, bool Female) Race, IReadOnlyList<ushort> Hairstyles,
        IReadOnlyDictionary<ushort, uint> HairIcons, IReadOnlyList<ushort> Tails);

    /// <param name="Options"> What was chosen for it. </param>
    private sealed record RaceResult(string SourcePath, string ResultPath, RaceConversionOptions Options);

    /// <summary> Another look starts over, but reading the same one again keeps the choices. </summary>
    private void PrepareRacePages()
    {
        _raceLooks = GetChosenLooks();
        var path = _selectedSnapshot?.FullName;
        if (path != _racePath)
        {
            _racePath = path;
            _raceSource = null;
            _raceHistory = null;
            PrepareRaceChoices();
        }
        else if (_raceKnownResult != _lastRaceConversion)
        {
            FindLastRaceResult();
            // Another name was typed while the conversion was running, maybe even for another look.
            if (string.Equals(_raceName.Trim(), Path.GetFileName(_lastRaceConversion?.ResultPath), StringComparison.OrdinalIgnoreCase))
                _raceName = GetFreeRaceName();
        }

        // The list may have been read again, and the look may be gone or have another name since then.
        if (_raceWearerCombo.Selection is { } wearer && !_snapshotList.Contains(wearer))
            _raceWearerCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == wearer.Value.FullName));

        if (ReferenceEquals(_raceHistory, _glamourerHistory) || _glamourerHistory.Entries.Count == 0)
            return;

        _raceHistory = _glamourerHistory;
        var hadSource = _raceSource != null;
        _raceSource = SnapshotRaceConverter.TryGetRace(_glamourerHistory.Entries[^1].GlamourerString, out var clan, out var female)
            ? (clan, female)
            : null;
        if (!hadSource && _lastRaceConversion?.SourcePath != path)
            _raceFemale = _raceSource?.Female ?? false;
    }

    /// <summary> The left page: what to convert, and to what. </summary>
    private void DrawRacePage()
    {
        if (ConvertsSeveral)
        {
            DrawSeveralRaceLooks();
        }
        else
        {
            DrawLookCombo("Change race", "##RaceLook");
            if (_selectedSnapshot == null)
                return;

            if (_raceSource is { } race)
                ImGui.TextDisabled($"Made for {GetRaceName(race.Clan, race.Female)}");
        }

        ImGui.Separator();

        using var child = ImRaii.Child("RaceOptions", Vector2.Zero, false);
        if (!child)
            return;

        var width = ImGui.GetContentRegionAvail().X;
        if (ImGui.RadioButton("Choose a race", !_raceUseWearer))
            _raceUseWearer = false;
        ImGui.SameLine();
        if (ImGui.RadioButton("Use the character of another look", _raceUseWearer))
            _raceUseWearer = true;

        if (_raceUseWearer)
            _raceWearerCombo.Draw("##RaceWearer", _raceWearerCombo.Selection?.Value.Name ?? "Choose a look...", width);
        else
            DrawRaceSelection(width);

        ImGui.Spacing();
        Im.Text("What to convert"u8);
        DrawRaceParts();
        DrawRaceSlots(width);
        DrawRaceAdjustments(width);

        ImGui.Spacing();
        ImGui.Checkbox("Refine the fit with the game's own models", ref _raceRefine);
        Im.Tooltip.OnHover(
            "Fits hair to the shape of the new head, and gear between male and female characters. Dellow compares models that the game has for both, and only uses this if it makes them match better. Turn it off if something looks distorted.");
    }

    /// <summary> The right page: the look, and what happens with the new one. </summary>
    private void DrawRaceResultPage()
    {
        if (ConvertsSeveral)
        {
            DrawSeveralRaceResults();
            return;
        }

        if (_selectedSnapshot is not { } source)
        {
            AlbumUi.DrawMessage("Choose the look to convert first.");
            return;
        }

        var area = ImGui.GetContentRegionAvail();
        var convertHeight = 42f * ImGuiHelpers.GlobalScale;
        // The hint below the button takes up to five lines.
        var controls = ImGui.GetFrameHeightWithSpacing() * (_canReplaceRaceResult ? 4f : 3f) + convertHeight
                       + ImGui.GetTextLineHeightWithSpacing() * 2f + ImGui.GetTextLineHeight() * 5f + ImGui.GetStyle().ItemSpacing.Y * 2f;
        var size = new Vector2(area.X, Math.Clamp(area.Y - controls, 60f * ImGuiHelpers.GlobalScale, area.X));
        if ((_racePhotoView ??= new LookPhotoView(_previewCache)).Draw(source.FullName, size, "No picture yet"))
            ShowLargePhoto(source.FullName, source.Name);

        ImGui.Spacing();
        Im.Text("Name of the new look"u8);
        var replace = _canReplaceRaceResult && _replaceRaceResult;
        using (ImRaii.Disabled(replace))
        {
            ImGui.SetNextItemWidth(area.X);
            var name = replace ? Path.GetFileName(_lastRaceConversion!.ResultPath) : _raceName;
            if (Im.Input.Text("##RaceName", ref name) && !replace)
                _raceName = name;
        }

        if (_canReplaceRaceResult)
        {
            ImGui.Checkbox("Replace the last result", ref _replaceRaceResult);
            Im.Tooltip.OnHover(
                $"Useful to try other settings. '{Path.GetFileName(_lastRaceConversion!.ResultPath)}' moves to the recycle bin, where you can restore it.");
        }

        DrawResultOptions();
        var problem = _raceConversionInProgress ? "Another look is being converted..." : GetRaceProblem(source);
        if (AlbumUi.Button("Convert", FontAwesomeIcon.PeopleArrows, problem ?? "Make the converted look. The original stays as it is.",
                new Vector2(area.X, convertHeight), AlbumButton.Primary, problem != null))
            ConvertRace(source, _raceName.Trim());

        AlbumUi.DrawMessage((_raceUseWearer
                                ? "The character keeps their own version of what is not selected."
                                : "What is not selected stays as it is, so mods made only for the old race do not show there.")
                            + " Faces, horns and ears that are not part of a tail mod are not converted. Small gaps or clipping are possible, most of all around horns and between genders.");
    }

    private void FindLastRaceResult()
    {
        _raceKnownResult = _lastRaceConversion;
        _canReplaceRaceResult = _lastRaceConversion is { } last && last.SourcePath == _racePath && Directory.Exists(last.ResultPath);
    }

    /// <summary> Keeps the choices if the same snapshot is converted again, since that is to change some of them. </summary>
    private void PrepareRaceChoices()
    {
        var settings = _dellow.Configuration.RaceConversion;
        _raceClan = settings.Clan;
        _raceRefine = settings.Refine;
        _raceName = GetFreeRaceName();

        // Another look may have been selected since then, with other choices.
        var last = _lastRaceConversion?.SourcePath == _racePath ? _lastRaceConversion?.Options : null;
        FindLastRaceResult();
        _raceWearerCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == last?.WearerPath));
        _raceFemale = last?.Female ?? _raceFemale;
        _raceHairSlot = last?.HairSlot;
        _raceTailSlot = last?.TailSlot;
        _raceHairAdjustment = last?.Hair ?? PartAdjustment.None;
        _raceTailAdjustment = last?.Tail ?? PartAdjustment.None;
        _replaceRaceResult = false;
    }

    private void DrawRaceAdjustments(float width)
    {
        var hasTail = _raceTail && GetTailProblem() == null;
        if (!_raceHair && !hasTail)
            return;

        ImGui.Spacing();
        using var tree = ImRaii.TreeNode("Adjust by hand");
        Im.Tooltip.OnHover(
            "Changes the size and position after the conversion, for example if hair floats above the head or goes into it. Convert once without changes to see if you need this.");
        if (!tree)
            return;

        if (_raceHair)
            DrawAdjustment("Hair", ref _raceHairAdjustment, width);
        if (hasTail)
            DrawAdjustment("Tail", ref _raceTailAdjustment, width);
    }

    private static void DrawAdjustment(string name, ref PartAdjustment adjustment, float width)
    {
        using var id = ImRaii.PushId(name);
        Im.Text(name);
        if (adjustment != PartAdjustment.None)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Reset"))
                adjustment = PartAdjustment.None;
        }

        var (size, sideways, up, forward) = adjustment;
        DrawSlider("Size", ref size, 0.01f, 70f, 130f, "%.0f%%");
        DrawSlider("Width", ref sideways, 0.01f, 80f, 120f, "%.0f%%");
        DrawSlider("Down / up", ref up, 0.01f, -10f, 10f, "%.1f cm");
        DrawSlider("Back / front", ref forward, 0.01f, -10f, 10f, "%.1f cm");
        adjustment = new PartAdjustment(size, sideways, up, forward);
        return;

        void DrawSlider(string label, ref float value, float unit, float minimum, float maximum, string format)
        {
            var shown = value / unit;
            ImGui.SetNextItemWidth(width * 0.6f);
            if (ImGui.SliderFloat(label, ref shown, minimum, maximum, format, ImGuiSliderFlags.AlwaysClamp))
                value = shown * unit;
        }
    }

    /// <summary> What to do with a snapshot that is about to be made. </summary>
    private void DrawResultOptions()
    {
        var settings = _dellow.Configuration.RaceConversion;
        var show = settings.Show;
        if (ImGui.Checkbox("Open it in the 3D viewer", ref show))
        {
            settings.Show = show;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Shows the new look as soon as it is ready, without loading it.");

        var canLoad = _isActorModifiable && TryGetSelectedActor(out _);
        using (ImRaii.Disabled(!canLoad))
        {
            var load = settings.Load && canLoad;
            if (ImGui.Checkbox("Load it on the selected actor", ref load))
            {
                settings.Load = load;
                _dellow.Configuration.Save();
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(canLoad
                ? "Loads the new look as soon as it is ready."
                : "Select an actor in GPose first.");
    }

    private void DrawRaceSelection(float width)
    {
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##RaceClan", GetClanName(_raceClan)))
        {
            if (combo)
                foreach (var clan in Clans)
                    if (ImGui.Selectable(GetClanName(clan), clan == _raceClan))
                        _raceClan = clan;
        }

        if (ImGui.RadioButton("Female", _raceFemale))
            _raceFemale = true;
        ImGui.SameLine();
        if (ImGui.RadioButton("Male", !_raceFemale))
            _raceFemale = false;
    }

    private void DrawRaceParts()
    {
        ImGui.Checkbox("Hair", ref _raceHair);
        ImGui.SameLine();
        var tailProblem = GetTailProblem();
        using (ImRaii.Disabled(tailProblem != null))
        {
            var tail = _raceTail && tailProblem == null;
            if (ImGui.Checkbox("Tail", ref tail))
                _raceTail = tail;
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tailProblem ?? "Many tail mods also contain ears. These are converted together with the tail.");
        ImGui.SameLine();
        ImGui.Checkbox("Gear", ref _raceGear);
        ImGui.SameLine();
        ImGui.Checkbox("Accessories", ref _raceAccessories);
        ImGui.Checkbox("Animations", ref _raceAnimations);
        Im.Tooltip.OnHover("Modded emotes, poses and walks. Another character keeps the modded ones that it already has."u8);
    }

    private void DrawRaceSlots(float width)
    {
        var hair = _raceHair;
        var tail = _raceTail && GetTailProblem() == null;
        if (!hair && !tail)
            return;

        ImGui.Spacing();
        if (GetRaceSlots() is not { } slots)
        {
            Im.Text("Select the character to choose what to replace."u8);
            return;
        }

        Im.Text("What to replace on the new race"u8);
        if (hair)
            DrawSlotCombo("Hairstyle", slots.Hairstyles, slots.HairIcons, ref _raceHairSlot, width);
        if (tail && slots.Tails.Count > 0)
            DrawSlotCombo("Tail", slots.Tails, null, ref _raceTailSlot, width);
    }

    private static void DrawSlotCombo(string name, IReadOnlyList<ushort> slots, IReadOnlyDictionary<ushort, uint>? icons,
        ref ushort? selected, float width)
    {
        // Another race may not have the one that was selected before.
        if (selected is { } value && !slots.Contains(value))
            selected = null;

        ImGui.SetNextItemWidth(width);
        using var combo = ImRaii.Combo($"##RaceSlot{name}", GetLabel(selected), ImGuiComboFlags.HeightLarge);
        if (!combo)
            return;

        if (ImGui.Selectable(GetLabel(null), selected == null))
            selected = null;
        foreach (var slot in slots)
        {
            var size = icons == null ? 0f : 48f * ImGuiHelpers.GlobalScale;
            var topLeft = ImGui.GetCursorScreenPos();
            if (ImGui.Selectable(icons == null ? GetLabel(slot) : $"##{slot}", slot == selected,
                    ImGuiSelectableFlags.None, new Vector2(0, size)))
                selected = slot;
            if (icons == null || !ImGui.IsItemVisible())
                continue;

            if (icons.TryGetValue(slot, out var icon)
                && Svc.Texture.TryGetFromGameIcon(new GameIconLookup(icon), out var shared)
                && shared.GetWrapOrDefault() is { } texture)
                UiHelpers.DrawImageFitted(texture, topLeft, new Vector2(size));
            ImGui.GetWindowDrawList().AddText(
                topLeft + new Vector2(size + ImGui.GetStyle().ItemInnerSpacing.X * 2,
                    (size - ImGui.GetTextLineHeight()) / 2f),
                ImGui.GetColorU32(ImGuiCol.Text), GetLabel(slot));
        }

        return;

        string GetLabel(ushort? slot)
            => slot is { } id ? $"{name} {id}" : $"{name}: automatic";
    }

    private RaceSlots? GetRaceSlots()
    {
        if ((_raceUseWearer ? _raceWearer : (_raceClan, _raceFemale)) is not { } race)
            return null;
        if (_raceSlots?.Race == race)
            return _raceSlots;

        try
        {
            var game = GameRaceData.FromGame();
            _raceSlots = new RaceSlots(race, SnapshotRaceConverter.GetHairSlots(game, race.Clan, race.Female),
                GameRaceData.ReadHairstyleIcons(race.Clan, race.Female),
                SnapshotRaceConverter.GetTailSlots(game, race.Clan, race.Female));
        }
        catch (Exception ex)
        {
            // The automatic choice still works, and trying again for every frame would not help.
            PluginLog.Warning($"Could not read the hairstyles and tails of {race.Clan}: {ex}");
            _raceSlots = new RaceSlots(race, [], new Dictionary<ushort, uint>(), []);
        }

        return _raceSlots;
    }

    /// <summary> Reads the race of a snapshot that was just selected. It is null until then, or if there is none. </summary>
    private void ReadRace(SnapshotCombo combo, IFileSystemData<Snapshot>? selection,
        Action<(SubRace Clan, bool Female)?> setRace)
    {
        setRace(null);
        if (selection == null)
            return;

        var path = SnapshotPaths.From(selection.Value.FullName).GlamourerHistoryFile;
        _ = Task.Run(async () =>
        {
            try
            {
                var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(path).ConfigureAwait(false);
                if (history?.Entries.LastOrDefault() is not { } entry
                    || !SnapshotRaceConverter.TryGetRace(entry.GlamourerString, out var clan, out var female))
                    return;

                _dellow.QueueAction(() =>
                {
                    if (ReferenceEquals(combo.Selection, selection))
                        setRace((clan, female));
                });
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not read the race of '{path}': {ex}");
            }
        });
    }

    private static ushort? GetSelectedSlot(ushort? slot, IReadOnlyList<ushort>? slots)
        => slot is { } value && slots?.Contains(value) == true ? slot : null;

    private string? GetTailProblem()
    {
        // With several looks, those without a tail only leave it out.
        if (!ConvertsSeveral && _raceSource is { } source && !SnapshotRaceConverter.HasTail(source.Clan))
            return "The character of this look has no tail.";
        return (_raceUseWearer ? _raceWearer?.Clan : _raceClan) is { } clan && !SnapshotRaceConverter.HasTail(clan)
            ? "Only Miqo'te, Au Ra and Hrothgar can have a tail."
            : null;
    }

    private RaceConversionParts GetRaceParts()
        => (_raceHair ? RaceConversionParts.Hair : RaceConversionParts.None)
           | (_raceTail && GetTailProblem() == null ? RaceConversionParts.Tail : RaceConversionParts.None)
           | (_raceGear ? RaceConversionParts.Gear : RaceConversionParts.None)
           | (_raceAccessories ? RaceConversionParts.Accessories : RaceConversionParts.None)
           | (_raceAnimations ? RaceConversionParts.Animations : RaceConversionParts.None);

    private static string GetClanName(SubRace clan)
        => $"{clan.ToRace().ToName()} ({clan.ToName()})";

    private static string GetRaceName(SubRace clan, bool female)
        => $"{GetClanName(clan)}, {(female ? "Female" : "Male")}";

    private string GetFreeRaceName()
        => GetFreeRaceName(_selectedSnapshot?.Name ?? string.Empty);

    private string GetFreeRaceName(string source, IReadOnlySet<string>? others = null)
        => GetFreeLookName($"{source} converted", others);

    private string? GetRaceProblem(Snapshot? source)
    {
        if (source == null || _raceSource is not { } race)
            return _raceHistory != null || _selectedSnapshotInfo != null ? "This look has no complete Glamourer design." : "Reading the look...";
        if (GetRaceParts() == RaceConversionParts.None)
            return "Select what to convert first.";
        if (_raceUseWearer)
        {
            if (_raceWearerCombo.Selection == null)
                return "Select the look of the character first.";
            if (_raceWearerCombo.Selection.Value.FullName == source.FullName)
                return "Select another look than the one to convert.";
            if (_raceWearer is { } wearer && SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female)
                == SnapshotRaceConverter.GetGenderRace(wearer.Clan, wearer.Female))
                return "Both looks already have the same race and gender. Use mix and match to combine them.";
        }
        else if (SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female)
                 == SnapshotRaceConverter.GetGenderRace(_raceClan, _raceFemale))
        {
            return "The look already has this race and gender.";
        }

        if (!_canReplaceRaceResult || !_replaceRaceResult)
            return GetNewSnapshotNameProblem(_raceName);
        return _raceUseWearer && _raceWearerCombo.Selection!.Value.FullName == _lastRaceConversion!.ResultPath
            ? "The last result cannot replace itself. Select another character."
            : null;
    }

    /// <summary> Remembers the options and the selected actor for a snapshot that is not ready yet. </summary>
    /// <returns> Shows and loads the snapshot at a path, as far as this was chosen. </returns>
    private Action<string> PrepareResult()
    {
        var settings = _dellow.Configuration.RaceConversion;
        var show = settings.Show;
        var actor = settings.Load && _isActorModifiable && TryGetSelectedActor(out var selected) ? selected : null;
        var actorName = actor?.Name.TextValue ?? string.Empty;
        var objIdx = _objIdxSelected;
        return snapshotPath => _dellow.QueueAction(() =>
        {
            if (show)
                _dellow.ModelViewerWindow.Show(snapshotPath);
            if (actor != null && objIdx is { } index)
                LoadNewSnapshot(actor, actorName, index, snapshotPath);
        });
    }

    private void LoadNewSnapshot(ICharacter actor, string actorName, int objIdx, string snapshotPath)
    {
        var current = Svc.Objects[objIdx];
        if (current?.Address != actor.Address || current.Name.TextValue != actorName)
            Notify.Warning("The new look was not loaded, because the actor is no longer there.");
        else if (_isSnapshotLoadInProgress)
            Notify.Warning("The new look was not loaded, because another one is still loading.");
        else
            LoadSnapshotOnto(actor, objIdx, snapshotPath, null, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    private static void NotifyConverted(string name, RaceConversionResult result)
    {
        var summary =
            $"Created '{name}'. Reshaped {result.ReshapedCount} model(s), and {result.ReusedCount} more fit(s) without changes."
            + (result.RefinedCount > 0 ? $" Refined the fit of {result.RefinedCount}." : string.Empty);
        var warnings = new List<string>();
        if (result.Problems.Count > 0)
            warnings.Add($"Could not convert:\n{string.Join('\n', result.Problems.Take(5))}"
                         + (result.Problems.Count > 5 ? $"\nand {result.Problems.Count - 5} more" : string.Empty));
        if (result.MissingFileCount > 0)
            warnings.Add($"{result.MissingFileCount} mod file(s) were already missing from the original.");
        if (warnings.Count > 0)
            Notify.Warning($"{summary}\n{string.Join('\n', warnings)}");
        else
            Notify.Success(summary);
    }

    /// <summary> Tags and notes of the last result belong to the new one, too. </summary>
    private static void KeepNote(string oldPath, string newPath)
    {
        try
        {
            if (LookNotes.Read(oldPath) is { Length: > 0 } note)
                LookNotes.Write(newPath, note);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not keep the note of '{oldPath}': {ex.Message}");
        }
    }

    private void RememberRaceChoices()
    {
        var settings = _dellow.Configuration.RaceConversion;
        settings.Clan = _raceClan;
        settings.Refine = _raceRefine;
        _dellow.Configuration.Save();
    }

    private RaceConversionOptions GetRaceOptions()
    {
        var slots = GetRaceSlots();
        return new RaceConversionOptions(_raceClan, _raceFemale,
            _raceUseWearer ? _raceWearerCombo.Selection!.Value.FullName : null, GetRaceParts(),
            GetSelectedSlot(_raceHairSlot, slots?.Hairstyles), GetSelectedSlot(_raceTailSlot, slots?.Tails), _raceRefine,
            _raceHairAdjustment, _raceTailAdjustment);
    }

    private void ConvertRace(Snapshot source, string name)
    {
        RememberRaceChoices();
        var replacedPath = _canReplaceRaceResult && _replaceRaceResult ? _lastRaceConversion!.ResultPath : null;
        if (replacedPath != null)
            name = Path.GetFileName(replacedPath);
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var options = GetRaceOptions();
        var skeletons = _dellow.CreateSkeletonLibrary();
        var useResult = PrepareResult();
        _raceConversionInProgress = true;
        _dellow.ExecuteTrackedTask("Converting race", async task =>
        {
            try
            {
                RaceConversionResult result;
                using (_snapshotFileService.BlockChanges())
                {
                    var replaced = replacedPath != null && Directory.Exists(replacedPath)
                        ? SnapshotRecycleBin.MoveToBin(replacedPath, DateTime.UtcNow)
                        : null;
                    if (replaced != null)
                        _dellow.QueueAction(() =>
                            _activeSnapshotManager.OnSnapshotMoved(replacedPath!, replaced.SnapshotPath));
                    try
                    {
                        result = await SnapshotRaceConverter.CreateAsync(GameRaceData.FromGame(), workingDirectory,
                            source.FullName, name, options, skeletons, task.Report).ConfigureAwait(false);
                    }
                    catch when (replaced != null)
                    {
                        var restoredPath = SnapshotRecycleBin.Restore(workingDirectory, replaced);
                        _dellow.QueueAction(() =>
                            _activeSnapshotManager.OnSnapshotMoved(replaced.SnapshotPath, restoredPath));
                        throw;
                    }

                    if (replaced != null)
                        KeepNote(replaced.SnapshotPath, Path.Combine(workingDirectory, name));
                }

                var resultPath = Path.Combine(workingDirectory, name);
                NotifyConverted(name, result);
                _dellow.InvokeSnapshotsUpdated();
                useResult(resultPath);
                _dellow.QueueAction(() => _lastRaceConversion = new RaceResult(source.FullName, resultPath, options));
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not convert the look.\n{ex.Message}");
                PluginLog.Error($"Could not convert '{source.FullName}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _raceConversionInProgress = false);
            }
        });
    }
}
