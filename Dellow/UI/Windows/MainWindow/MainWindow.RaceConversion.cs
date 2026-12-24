using Dellow.Common;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Dalamud.Interface.Textures;
using Luna;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string RacePopupId = "Convert to Another Race";

    private static readonly SubRace[] Clans =
        Enum.GetValues<SubRace>().Where(clan => clan != SubRace.Unknown).ToArray();

    private readonly SnapshotCombo _raceWearerCombo;
    private bool _openRacePopup;
    private bool _raceConversionInProgress;
    private SubRace _raceClan = SubRace.Raen;
    private bool _raceFemale;
    private (SubRace Clan, bool Female)? _raceSource;
    private bool _raceUseWearer;
    private bool _raceHair = true;
    private bool _raceTail = true;
    private bool _raceGear = true;
    private bool _raceAccessories = true;
    private bool _raceRefine = true;
    private bool _raceLoad;
    private string _raceName = string.Empty;
    private (SubRace Clan, bool Female)? _raceWearer;
    private RaceSlots? _raceSlots;
    private ushort? _raceHairSlot;
    private ushort? _raceTailSlot;

    /// <summary> What the converted hair and tail can replace on a race. </summary>
    private sealed record RaceSlots((SubRace Clan, bool Female) Race, IReadOnlyList<ushort> Hairstyles,
        IReadOnlyDictionary<ushort, uint> HairIcons, IReadOnlyList<ushort> Tails);

    private void DrawRaceButton()
    {
        var disabled = _raceConversionInProgress || _selectedSnapshot == null;
        var tooltip = _raceConversionInProgress
            ? "Converting the snapshot..."
            : disabled
                ? "Select a snapshot to convert it to another race"
                : "Convert to another race: make the modded hair, tail and gear of this snapshot show on another race, such as Au Ra.";
        if (UiHelpers.IconButton(FontAwesomeIcon.PeopleArrows, tooltip, default, disabled))
            _openRacePopup = true;
    }

    private void DrawRacePopup()
    {
        if (_openRacePopup)
        {
            _openRacePopup = false;
            _raceSource = _glamourerHistory.Entries.LastOrDefault() is { } entry
                          && SnapshotRaceConverter.TryGetRace(entry.GlamourerString, out var clan, out var female)
                ? (clan, female)
                : null;
            _raceFemale = _raceSource?.Female ?? false;
            _raceWearerCombo.SetSelection(null);
            _raceHairSlot = null;
            _raceTailSlot = null;
            _raceName = GetFreeRaceName();
            ImGui.OpenPopup(RacePopupId);
        }

        using var modal = ImRaii.PopupModal(RacePopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!modal)
            return;

        var source = _selectedSnapshot;
        var width = 380f * ImGuiHelpers.GlobalScale;
        Im.Text($"Snapshot: {source?.Name}"
                + (_raceSource is { } race ? $" ({GetRaceName(race.Clan, race.Female)})" : string.Empty));

        ImGui.Spacing();
        if (ImGui.RadioButton("Choose a race", !_raceUseWearer))
            _raceUseWearer = false;
        ImGui.SameLine();
        if (ImGui.RadioButton("Use the character of a snapshot", _raceUseWearer))
            _raceUseWearer = true;

        if (_raceUseWearer)
            _raceWearerCombo.Draw("##RaceWearer", "Select a Snapshot...", width);
        else
            DrawRaceSelection(width);

        ImGui.Spacing();
        Im.Text("What to convert"u8);
        DrawRaceParts();
        DrawRaceSlots(width);

        ImGui.Spacing();
        ImGui.Checkbox("Refine the fit with the game's own models", ref _raceRefine);
        Im.Tooltip.OnHover(
            "Fits hair to the shape of the new head, and gear between male and female characters. Dellow compares models that the game has for both, and only uses this if it makes them match better. Turn it off if something looks distorted.");

        ImGui.Spacing();
        Im.Text("Name of the new snapshot"u8);
        ImGui.SetNextItemWidth(width);
        Im.Input.Text("##RaceName", ref _raceName);

        DrawLoadCheckbox(ref _raceLoad);

        ImGui.Spacing();
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width))
            Im.TextWrapped(
                (_raceUseWearer
                    ? "The character keeps their own version of what is not selected."
                    : "What is not selected stays as it is, so mods made only for the old race do not show there.")
                + " Uses the newest state of the snapshot and does not change it. Faces, ears and horns are not converted. Small gaps or clipping are possible, most of all around horns and between genders.");
        ImGui.Separator();

        var problem = GetRaceProblem(source);
        if (UiHelpers.ButtonEx("Convert", problem ?? "Create the converted snapshot.", new Vector2(120, 0),
                problem != null))
        {
            ConvertRace(source!, _raceName.Trim());
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (Im.Button("Cancel", new Vector2(120, 0)))
            ImGui.CloseCurrentPopup();
    }

    private void DrawLoadCheckbox(ref bool load)
    {
        var canLoad = _isActorModifiable && TryGetSelectedActor(out _);
        using (ImRaii.Disabled(!canLoad))
        {
            var isChecked = load && canLoad;
            if (ImGui.Checkbox("Load it on the selected actor", ref isChecked))
                load = isChecked;
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(canLoad
                ? "Loads the new snapshot as soon as it is ready."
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

        if (tailProblem != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tailProblem);
        ImGui.SameLine();
        ImGui.Checkbox("Gear", ref _raceGear);
        ImGui.SameLine();
        ImGui.Checkbox("Accessories", ref _raceAccessories);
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
        if (_raceSource is { } source && !SnapshotRaceConverter.HasTail(source.Clan))
            return "The character of this snapshot has no tail.";
        return (_raceUseWearer ? _raceWearer?.Clan : _raceClan) is { } clan && !SnapshotRaceConverter.HasTail(clan)
            ? "Only Miqo'te, Au Ra and Hrothgar can have a tail."
            : null;
    }

    private RaceConversionParts GetRaceParts()
        => (_raceHair ? RaceConversionParts.Hair : RaceConversionParts.None)
           | (_raceTail && GetTailProblem() == null ? RaceConversionParts.Tail : RaceConversionParts.None)
           | (_raceGear ? RaceConversionParts.Gear : RaceConversionParts.None)
           | (_raceAccessories ? RaceConversionParts.Accessories : RaceConversionParts.None);

    private static string GetClanName(SubRace clan)
        => $"{clan.ToRace().ToName()} ({clan.ToName()})";

    private static string GetRaceName(SubRace clan, bool female)
        => $"{GetClanName(clan)}, {(female ? "Female" : "Male")}";

    private string GetFreeRaceName()
    {
        var name = $"{_selectedSnapshot?.Name} converted";
        for (var i = 2; IsSnapshotNameTaken(name); ++i)
            name = $"{_selectedSnapshot?.Name} converted {i}";
        return name;
    }

    private string? GetRaceProblem(Snapshot? source)
    {
        if (source == null || _raceSource is not { } race)
            return "This snapshot has no complete Glamourer look.";
        if (GetRaceParts() == RaceConversionParts.None)
            return "Select what to convert first.";
        if (_raceUseWearer)
        {
            if (_raceWearerCombo.Selection == null)
                return "Select the snapshot of the character first.";
            if (_raceWearerCombo.Selection.Value.FullName == source.FullName)
                return "Select another snapshot than the one to convert.";
        }
        else if (SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female)
                 == SnapshotRaceConverter.GetGenderRace(_raceClan, _raceFemale))
        {
            return "The snapshot already has this race and gender.";
        }

        return GetNewSnapshotNameProblem(_raceName);
    }

    /// <summary> Remembers the selected actor, to load a snapshot on it that is not ready yet. </summary>
    /// <returns> Loads the snapshot at a path. Null if there is no actor or nothing should be loaded. </returns>
    private Action<string>? PrepareLoad(bool load)
    {
        if (!load || !_isActorModifiable || !TryGetSelectedActor(out var actor) || _objIdxSelected is not { } objIdx)
            return null;

        var actorName = actor.Name.TextValue;
        return snapshotPath => _dellow.QueueAction(() => LoadNewSnapshot(actor, actorName, objIdx, snapshotPath));
    }

    private void LoadNewSnapshot(ICharacter actor, string actorName, int objIdx, string snapshotPath)
    {
        var current = Svc.Objects[objIdx];
        if (current?.Address != actor.Address || current.Name.TextValue != actorName)
            Notify.Warning("The new snapshot was not loaded, because the actor is no longer there.");
        else if (_isSnapshotLoadInProgress)
            Notify.Warning("The new snapshot was not loaded, because another one is still loading.");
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

    private void ConvertRace(Snapshot source, string name)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var slots = GetRaceSlots();
        var options = new RaceConversionOptions(_raceClan, _raceFemale,
            _raceUseWearer ? _raceWearerCombo.Selection!.Value.FullName : null, GetRaceParts(),
            GetSelectedSlot(_raceHairSlot, slots?.Hairstyles), GetSelectedSlot(_raceTailSlot, slots?.Tails), _raceRefine);
        var load = PrepareLoad(_raceLoad);
        _raceConversionInProgress = true;
        _dellow.ExecuteTrackedTask("Converting race", async task =>
        {
            try
            {
                RaceConversionResult result;
                using (_snapshotFileService.BlockChanges())
                    result = await SnapshotRaceConverter.CreateAsync(GameRaceData.FromGame(), workingDirectory,
                        source.FullName, name, options, task.Report).ConfigureAwait(false);

                NotifyConverted(name, result);
                _dellow.InvokeSnapshotsUpdated();
                load?.Invoke(Path.Combine(workingDirectory, name));
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not convert the snapshot.\n{ex.Message}");
                PluginLog.Error($"Could not convert '{source.FullName}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _raceConversionInProgress = false);
            }
        });
    }
}
