using Dellow.Common;
using Dellow.Common.Utilities;
using Dellow.Services;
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

    /// <summary> The clans of a race share their models, except for those of the Hyur. </summary>
    private static readonly (SubRace Clan, bool Female)[] ModelRaces = Clans.SelectMany<SubRace, (SubRace Clan, bool Female)>(clan => [(clan, true), (clan, false)])
        .DistinctBy(race => SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female)).ToArray();

    // How much of the work is done before the mod is made.
    private const float ConvertPart = 0.8f;

    private readonly SnapshotCombo _raceWearerCombo;
    private readonly HistoryEntryCombo<GlamourerHistoryEntry> _raceVersionCombo;
    private string? _racePath;
    private GlamourerHistory? _raceHistory;
    private RaceResult? _raceKnownResult;
    private object? _raceKnownList;
    private bool _hasRaceSettings;
    private bool _raceConversionInProgress;
    private SubRace _raceClan = SubRace.Raen;
    private bool _raceFemale;
    // Until another race was picked.
    private bool _raceFollowsCharacter;
    // Until one was picked for the first time.
    private bool _raceFollowsGender;
    private (SubRace Clan, bool Female)? _raceSource;
    private bool _raceUseWearer;
    private bool _raceHair = true;
    private bool _raceTail = true;
    private bool _raceGear = true;
    private bool _raceAccessories = true;
    private bool _raceAnimations = true;
    private bool _raceRefine = true;
    private bool _raceKeepEars = true;
    // Whether the tail of a version of the open look has ears.
    private (string? Path, GlamourerHistoryEntry? Version) _raceTailEarsRead;
    private Task<bool>? _raceTailEars;
    private string _raceName = string.Empty;
    private string _raceSuggestedName = string.Empty;
    private (SubRace Clan, bool Female)? _raceWearer;
    private bool _raceWearerIsUnreadable;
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
        // Also without an open look, since several can be chosen then.
        ReadRaceSettings();
        _raceLooks = _friendRaceLooks.Length > 1 ? _friendRaceLooks
            : _friendExport?.Copy != null ? []
            : GetChosenLooks();
        var path = _selectedSnapshot?.FullName;
        if (path != _racePath)
        {
            _racePath = path;
            _raceSource = null;
            _raceHistory = null;
            _raceVersionCombo.SetSelection(null);
            PrepareRaceChoices();
        }
        // The last result or another look with the same name can be new, renamed or deleted if the list was read again.
        else if (!ReferenceEquals(_raceKnownResult, _lastRaceConversion) || !ReferenceEquals(_raceKnownList, _snapshotList))
        {
            var isNewResult = !ReferenceEquals(_raceKnownResult, _lastRaceConversion);
            FindLastRaceResult();
            // Another name was typed while the conversion was running, maybe even for another look.
            if (_raceName == _raceSuggestedName || isNewResult
                && string.Equals(_raceName.Trim(), Path.GetFileName(_lastRaceConversion?.ResultPath), StringComparison.OrdinalIgnoreCase))
                _raceName = _raceSuggestedName = GetFreeRaceName();
        }

        // The list may have been read again, and the look may be gone or have another name since then.
        if (_raceWearerCombo.Selection is { } wearer && !_snapshotList.Contains(wearer))
            _raceWearerCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == wearer.Value.FullName));

        if (ReferenceEquals(_raceHistory, _glamourerHistory) || _glamourerHistory.Entries.Count == 0)
            return;

        // An older version stays chosen if the same look was read again.
        var older = _raceVersionCombo.Selection is { } version && !ReferenceEquals(version, _raceHistory?.Entries.LastOrDefault())
            ? _glamourerHistory.Entries.LastOrDefault(entry => entry.Timestamp == version.Timestamp && entry.GlamourerString == version.GlamourerString)
            : null;
        _raceHistory = _glamourerHistory;
        _raceVersionCombo.SetSelection(older ?? _glamourerHistory.Entries[^1]);
    }

    private void ReadRaceSource(GlamourerHistoryEntry? version)
    {
        _raceSource = version != null && SnapshotRaceConverter.TryGetRace(version.GlamourerString, out var clan, out var female)
            ? (clan, female)
            : null;
        if (_raceFollowsGender && _raceSource is { } source)
            _raceFemale = source.Female;
    }

    /// <summary> The left page: what to convert, and to what. </summary>
    private void DrawRacePage()
    {
        // Also without an open look, since this does not need one.
        if (AlbumUi.Button("Combine a tail and ears...", FontAwesomeIcon.Cat,
                "Experimental: makes a new mod with the tail of one mod or look, and the ears that are in the tail of another one."))
            _dellow.TailMixWindow.IsOpen = true;
        if (ConvertsSeveral)
        {
            DrawSeveralRaceLooks();
        }
        else
        {
            DrawLookCombo("Change race", "##RaceLook");
            if (_selectedSnapshot == null)
                return;

            if (_selectedSnapshotError != null)
                AlbumUi.DrawMessage(_selectedSnapshotError);
            else if (_raceSource is { } race)
                ImGui.TextDisabled($"Made for {GetRaceName(race.Clan, race.Female)}");
            DrawRaceVersion();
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
        if (_raceUseWearer && _raceWearerIsUnreadable)
            AlbumUi.DrawMessage(GetRaceWearerProblem()!);
        if (MakesRaceParts)
            DrawOtherRaces();

        ImGui.Spacing();
        Im.Text("What to convert"u8);
        if (MakesRaceParts)
            DrawRacePartList(width);
        else
            DrawRaceParts();
        DrawRaceEars();
        DrawRaceSlots(width);
        DrawRaceAdjustments(width);

        ImGui.Spacing();
        ImGui.Checkbox("Refine the fit with the game's own models", ref _raceRefine);
        Im.Tooltip.OnHover(
            "Fits hair to the shape of the new head, and gear between male and female characters. Dellow compares models that the game has for both, and only uses this if it makes them match better. Turn it off if something looks distorted.");
    }

    private void DrawRaceVersion()
    {
        if (_selectedSnapshotError != null || _raceHistory is not { Entries.Count: > 1 } history)
            return;

        _raceVersionCombo.Draw("##RaceVersion", _raceVersionCombo.PreviewLabel, ImGui.GetContentRegionAvail().X);
        Im.Tooltip.OnHover($"{_raceVersionCombo.PreviewLabel}\n\nWhich of the {history.Entries.Count} saved versions to convert. The newest is the first.");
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

        if (MakesRaceParts)
        {
            DrawRacePartsResultPage(source);
            return;
        }

        var area = ImGui.GetContentRegionAvail();
        var convertHeight = 42f * ImGuiHelpers.GlobalScale;
        // The hint below the button takes up to five lines.
        var controls = ImGui.GetFrameHeightWithSpacing() * (_canReplaceRaceResult ? 6f : 5f) + convertHeight
                       + ImGui.GetTextLineHeightWithSpacing() * 2f + ImGui.GetTextLineHeight() * 5f + ImGui.GetStyle().ItemSpacing.Y * 2f;
        var size = new Vector2(area.X, Math.Clamp(area.Y - controls, 60f * ImGuiHelpers.GlobalScale, area.X));
        if ((_racePhotoView ??= new LookPhotoView(_previewCache)).Draw(source.FullName, size, "No picture yet"))
            ShowLargePhoto(source.FullName, source.Name);

        ImGui.Spacing();
        DrawRaceResultKind();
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
            DrawShowRaceResult();
        }

        DrawResultOptions();
        DrawAddRaceToPenumbra();
        var problem = _raceConversionInProgress ? "Another look is being converted..." : GetRaceProblem(source);
        if (AlbumUi.Button(GetConvertLabel("Convert", area.X), FontAwesomeIcon.PeopleArrows, problem ?? "Make the converted look. The original stays as it is.",
                new Vector2(area.X, convertHeight), AlbumButton.Primary, problem != null))
            ConvertRace(source, _raceName.Trim());

        AlbumUi.DrawMessage((_raceUseWearer
                                ? "The character keeps their own version of what is not selected."
                                : "What is not selected is not converted, and mods made only for the old race are left out.")
                            + " Faces are not converted, and neither are their ears and horns. Small gaps or clipping are possible, most of all around horns and between genders.");
    }

    private void DrawAddRaceToPenumbra()
    {
        var settings = _dellow.Configuration.RaceConversion;
        var isLoaded = _dellow.IpcManager.PenumbraIsLoaded();
        using (ImRaii.Disabled(!isLoaded))
        {
            var add = settings.AddToPenumbra && isLoaded;
            if (ImGui.Checkbox("Also add it to Penumbra as a mod", ref add))
            {
                settings.AddToPenumbra = add;
                _dellow.Configuration.Save();
            }
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, isLoaded
            ? "Makes a mod of the whole converted look, and adds it to your mods in Penumbra right away. What is in Penumbra already is never replaced."
            : "Penumbra is not running.");
    }

    /// <summary> Makes a mod of a finished look and gives it to Penumbra. </summary>
    /// <returns> What to tell the user, and whether something went wrong. </returns>
    private async Task<(string Text, bool IsProblem)> AddRaceToPenumbraAsync(string path, Action<float> progress)
    {
        var name = Path.GetFileName(path);
        try
        {
            using var target = ModTarget.ToPenumbra(_dellow.IpcManager, ModTarget.GetFileName(name, "Mod"));
            var missing = await _pmpExportManager.WritePmpAsync(path, target.Path, progress).ConfigureAwait(false);
            var text = await target.CompleteAsync().ConfigureAwait(false);
            return missing == null ? (text, false) : ($"{text}\n{missing}", true);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not add '{path}' to Penumbra: {ex}");
            return ($"'{name}' could not be added to Penumbra: {ex.Message}", true);
        }
    }

    /// <summary> At the end of the line that has the last result. </summary>
    private void DrawShowRaceResult()
    {
        const string text = "Show in the album";
        var path = _lastRaceConversion!.ResultPath;
        ImGui.SameLine();
        var room = ImGui.GetContentRegionAvail().X;
        var buttonWidth = AlbumUi.GetButtonWidth(text, FontAwesomeIcon.BookOpen);
        // A small window only has room for the icon.
        var hasRoom = buttonWidth <= room;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, room - (hasRoom ? buttonWidth : ImGui.GetFrameHeight())));
        var tooltip = $"Opens '{Path.GetFileName(path)}'.";
        if ((hasRoom ? AlbumUi.Button(text, FontAwesomeIcon.BookOpen, tooltip) : AlbumUi.IconButton(FontAwesomeIcon.BookOpen, tooltip))
            && Array.Find(_snapshotList, item => item.Value.FullName == path) is { } look)
            ShowInAlbum(look);
    }

    /// <summary> Says what the look is converted to, if there is room for it. </summary>
    private string GetConvertLabel(string text, float width)
    {
        if ((_raceUseWearer ? _raceWearer : (_raceClan, _raceFemale)) is not { } target)
            return $"{text}##ConvertRace";

        // Only the clans of the Hyur have their own models.
        var race = target.Clan.ToRace();
        var full = $"{text} to {(race == Race.Hyur ? target.Clan.ToName() : race.ToName())}, {(target.Female ? "Female" : "Male")}";
        return $"{(AlbumUi.GetButtonWidth(full, FontAwesomeIcon.PeopleArrows) <= width ? full : text)}##ConvertRace";
    }

    private void FindLastRaceResult()
    {
        _raceKnownResult = _lastRaceConversion;
        _raceKnownList = _snapshotList;
        _canReplaceRaceResult = _lastRaceConversion is { } last && last.SourcePath == _racePath && Directory.Exists(last.ResultPath);
        _replaceRaceResult &= _canReplaceRaceResult;
    }

    private void ReadRaceSettings()
    {
        if (_hasRaceSettings)
            return;

        _hasRaceSettings = true;
        var settings = _dellow.Configuration.RaceConversion;
        _raceClan = settings.Clan;
        _raceFemale = settings.Female ?? false;
        _raceFollowsGender = settings.Female == null;
        _raceFollowsCharacter = settings.FollowsCharacter;
        _raceRefine = settings.Refine;
        _raceHair = settings.Hair;
        _raceTail = settings.Tail;
        _raceGear = settings.Gear;
        _raceAccessories = settings.Accessories;
        _raceAnimations = settings.Animations;
        _raceKeepEars = settings.KeepEars;
    }

    /// <summary>
    /// The race stays as it is chosen. If the same look is converted again, that is to change some of the choices, so all of them
    /// come back.
    /// </summary>
    private void PrepareRaceChoices()
    {
        _raceName = _raceSuggestedName = GetFreeRaceName();

        // Another look may have been selected since then, with other choices.
        var last = _lastRaceConversion?.SourcePath == _racePath ? _lastRaceConversion?.Options : null;
        FindLastRaceResult();
        if (last != null)
        {
            (_raceClan, _raceFemale) = (last.Clan, last.Female);
            _raceFollowsCharacter &= ActorService.GetOwnRace() == (last.Clan, last.Female);
            _raceUseWearer = last.WearerPath != null;
            if (_raceUseWearer)
                _raceWearerCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == last.WearerPath));
            _raceHairSlot = last.HairSlot;
            _raceTailSlot = last.TailSlot;
        }

        // These only fit the hair and tail of one look.
        _raceHairAdjustment = last?.Hair ?? PartAdjustment.None;
        _raceTailAdjustment = last?.Tail ?? PartAdjustment.None;
        _replaceRaceResult = false;
    }

    private void DrawRaceAdjustments(float width)
    {
        var parts = GetRaceParts();
        var hasHair = parts.HasFlag(RaceConversionParts.Hair);
        var hasTail = parts.HasFlag(RaceConversionParts.Tail);
        if (!hasHair && !hasTail)
            return;

        ImGui.Spacing();
        var isChanged = hasHair && _raceHairAdjustment != PartAdjustment.None || hasTail && _raceTailAdjustment != PartAdjustment.None;
        using var tree = ImRaii.TreeNode($"Adjust by hand{(isChanged ? " (changed)" : string.Empty)}###RaceAdjustments");
        Im.Tooltip.OnHover(
            "Changes the size and position after the conversion, for example if hair floats above the head or goes into it. Convert once without changes to see if you need this. Ears that hair gets for a Miqo'te stay in place.");
        if (!tree)
            return;

        if (hasHair)
            DrawAdjustment("Hair", ref _raceHairAdjustment, width);
        if (hasTail)
            DrawAdjustment("Tail", ref _raceTailAdjustment, width);
    }

    internal static void DrawAdjustment(string name, ref PartAdjustment adjustment, float width)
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
        // It is not known for a moment while the character is being redrawn.
        var own = ActorService.GetOwnRace();
        if (_raceFollowsCharacter && own is { } race && Clans.Contains(race.Clan))
            (_raceClan, _raceFemale, _raceFollowsGender) = (race.Clan, race.Female, false);

        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##RaceClan", GetClanName(_raceClan)))
        {
            if (combo)
                foreach (var clan in Clans)
                    if (ImGui.Selectable(GetClanName(clan), clan == _raceClan))
                        (_raceClan, _raceFollowsCharacter) = (clan, false);
        }

        if (ImGui.RadioButton("Female", _raceFemale))
            (_raceFemale, _raceFollowsGender, _raceFollowsCharacter) = (true, false, false);
        ImGui.SameLine();
        if (ImGui.RadioButton("Male", !_raceFemale))
            (_raceFemale, _raceFollowsGender, _raceFollowsCharacter) = (false, false, false);

        if (own == null && !_raceFollowsCharacter)
            return;

        ImGui.SameLine();
        ImGui.Checkbox("My character", ref _raceFollowsCharacter);
        Im.Tooltip.OnHover("Always uses the race and gender that your character has right now, also if Glamourer changed them.\n"
            + "Choose another race or gender to turn it off.");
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

    /// <summary> The ears of Miqo'te are a part of the hair, so they would also be there on other races. </summary>
    private void DrawRaceEars()
    {
        if (!CanRemoveEars())
            return;

        ImGui.Checkbox("Keep the cat ears", ref _raceKeepEars);
        Im.Tooltip.OnHover(
            "The ears of a Miqo'te are a part of the hair, or of some tail mods. Turn this off to take them out, so that only the ears or horns of the new race are left.");
    }

    private bool CanRemoveEars()
    {
        if ((_raceUseWearer ? _raceWearer?.Clan : _raceClan) is not { } target || target.ToRace() == Race.Miqote
            || !(ConvertsSeveral
                ? _raceLooks.Any(look => _severalRaces.TryGetValue(look.FullName, out var race) && race.Clan.ToRace() == Race.Miqote)
                : _raceSource?.Clan.ToRace() == Race.Miqote))
            return false;

        var parts = GetRaceParts();
        return parts.HasFlag(RaceConversionParts.Hair) || parts.HasFlag(RaceConversionParts.Tail) && (ConvertsSeveral || HasRaceTailEars());
    }

    /// <summary> Whether the tail of the look has ears. False while it is being read. </summary>
    private bool HasRaceTailEars()
    {
        if (_racePath is not { } path || _raceVersionCombo.Selection is not { } version)
            return false;

        if (_raceTailEarsRead.Path != path || !ReferenceEquals(_raceTailEarsRead.Version, version))
        {
            _raceTailEarsRead = (path, version);
            _raceTailEars = Task.Run(async () =>
            {
                try
                {
                    return await SnapshotRaceConverter.HasTailEarsAsync(GameRaceData.FromGame(), path, version).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    PluginLog.Warning($"Could not look for ears on the tail of '{path}': {ex.Message}");
                    return false;
                }
            });
        }

        return _raceTailEars is { IsCompletedSuccessfully: true, Result: true };
    }

    private void DrawRaceSlots(float width)
    {
        var parts = GetRaceParts();
        var hair = parts.HasFlag(RaceConversionParts.Hair);
        var tail = parts.HasFlag(RaceConversionParts.Tail);
        if (!hair && !tail)
            return;

        ImGui.Spacing();
        if (GetRaceSlots() is not { } slots)
        {
            if (_raceWearerCombo.Selection == null)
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
    /// <param name="setUnreadable"> Learns whether it was read, but has no race. </param>
    private void ReadRace(SnapshotCombo combo, IFileSystemData<Snapshot>? selection,
        Action<(SubRace Clan, bool Female)?> setRace, Action<bool>? setUnreadable = null)
    {
        setRace(null);
        setUnreadable?.Invoke(false);
        if (selection == null)
            return;

        var path = SnapshotPaths.From(selection.Value.FullName).GlamourerHistoryFile;
        _ = Task.Run(async () =>
        {
            (SubRace Clan, bool Female)? race = null;
            try
            {
                var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(path).ConfigureAwait(false);
                if (history?.Entries.LastOrDefault() is { } entry
                    && SnapshotRaceConverter.TryGetRace(entry.GlamourerString, out var clan, out var female))
                    race = (clan, female);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not read the race of '{path}': {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (!ReferenceEquals(combo.Selection, selection))
                    return;

                setRace(race);
                setUnreadable?.Invoke(race == null);
            });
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
        => MakesRaceParts
            ? RacePartsMod.GetConversionParts(GetChosenRaceParts())
            : (_raceHair ? RaceConversionParts.Hair : RaceConversionParts.None)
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

    private string? GetRaceWearerProblem()
        => _raceWearerCombo.Selection == null ? "Select the look of the character first."
            : _raceWearerIsUnreadable ? "The look of the character has no complete Glamourer design. Select another one."
            : _raceWearer == null ? "Reading the look of the character..."
            : null;

    private string? GetRaceProblem(Snapshot? source)
    {
        if (_selectedSnapshotError != null)
            return _selectedSnapshotError;
        if (source == null || _raceSource is not { } race)
            return _raceHistory is { Entries.Count: > 1 } ? "This version has no complete Glamourer design. Choose another one."
                : _raceHistory != null || _selectedSnapshotInfo != null ? "This look has no complete Glamourer design."
                : "Reading the look...";
        if (GetRaceParts() == RaceConversionParts.None)
            return "Select what to convert first.";
        if (_raceUseWearer)
        {
            if (GetRaceWearerProblem() is { } wearerProblem)
                return wearerProblem;
            if (_raceWearerCombo.Selection!.Value.FullName == source.FullName)
                return "Select another look than the one to convert.";
            if (_raceWearer is { } wearer && SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female)
                == SnapshotRaceConverter.GetGenderRace(wearer.Clan, wearer.Female))
                return "Both looks already have the same race and gender. Use mix and match to combine them.";
        }
        else if (SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female)
                 == SnapshotRaceConverter.GetGenderRace(_raceClan, _raceFemale))
        {
            return race.Clan == _raceClan
                ? "The look already has this race and gender."
                : "Both clans use the same models, so nothing has to be converted. You can change the clan in Glamourer.";
        }

        if (MakesRaceParts)
            return null;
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

    private static void NotifyConverted(string name, RaceConversionResult result, (string Text, bool IsProblem)? mod = null)
    {
        var summary =
            $"Created '{name}'. Reshaped {result.ReshapedCount} model(s), and {result.ReusedCount} more fit(s) without changes."
            + (result.RefinedCount > 0 ? $" Refined the fit of {result.RefinedCount}." : string.Empty)
            + (mod is { IsProblem: false } added ? $"\n{added.Text}" : string.Empty);
        var warnings = new List<string>();
        if (mod is { IsProblem: true } failed)
            warnings.Add(failed.Text);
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

    /// <summary> Puts a finished look in the place of the last result, which moves to the recycle bin. </summary>
    /// <returns> Where the new look is. It keeps its own name if the last result could not be replaced. </returns>
    private string ReplaceRaceResult(string lastPath, string newPath)
    {
        RecycledSnapshot? replaced = null;
        try
        {
            if (Directory.Exists(lastPath))
            {
                replaced = SnapshotRecycleBin.MoveToBin(lastPath, DateTime.UtcNow);
                var binPath = replaced.SnapshotPath;
                _dellow.QueueAction(() => _activeSnapshotManager.OnSnapshotMoved(lastPath, binPath));
            }

            Directory.Move(newPath, lastPath);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not replace '{lastPath}': {ex}");
            Notify.Warning($"The last result could not be replaced, so the new look is called '{Path.GetFileName(newPath)}'.\n{ex.Message}");
            if (replaced != null)
                RestoreRaceResult(replaced, Path.GetDirectoryName(lastPath)!);
            return newPath;
        }

        if (replaced != null)
            KeepNote(replaced.SnapshotPath, lastPath);
        return lastPath;
    }

    private void RestoreRaceResult(RecycledSnapshot replaced, string workingDirectory)
    {
        try
        {
            var restoredPath = SnapshotRecycleBin.Restore(workingDirectory, replaced);
            _dellow.QueueAction(() => _activeSnapshotManager.OnSnapshotMoved(replaced.SnapshotPath, restoredPath));
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not restore '{replaced.SnapshotPath}': {ex}");
            Notify.Warning($"'{replaced.Name}' is in the recycle bin now, where you can restore it.\n{ex.Message}");
        }
    }

    private void RememberRaceChoices()
    {
        var settings = _dellow.Configuration.RaceConversion;
        settings.Clan = _raceClan;
        settings.Refine = _raceRefine;
        settings.Hair = _raceHair;
        settings.Tail = _raceTail;
        settings.Gear = _raceGear;
        settings.Accessories = _raceAccessories;
        settings.Animations = _raceAnimations;
        settings.KeepEars = _raceKeepEars;
        // With the character of another look, nobody picked one.
        if (!_raceUseWearer)
        {
            settings.Female = _raceFemale;
            settings.FollowsCharacter = _raceFollowsCharacter;
            _raceFollowsGender = false;
        }

        _dellow.Configuration.Save();
    }

    private RaceConversionOptions GetRaceOptions()
    {
        var slots = GetRaceSlots();
        return new RaceConversionOptions(_raceClan, _raceFemale,
            _raceUseWearer ? _raceWearerCombo.Selection!.Value.FullName : null, GetRaceParts(),
            GetSelectedSlot(_raceHairSlot, slots?.Hairstyles), GetSelectedSlot(_raceTailSlot, slots?.Tails), _raceRefine,
            _raceHairAdjustment, _raceTailAdjustment, _raceKeepEars);
    }

    private void ConvertRace(Snapshot source, string name)
    {
        RememberRaceChoices();
        var replacedPath = _canReplaceRaceResult && _replaceRaceResult ? _lastRaceConversion!.ResultPath : null;
        // It gets the name of the last result as soon as it is finished.
        if (replacedPath != null)
            name = GetFreeLookName(Path.GetFileName(replacedPath));
        var version = _raceVersionCombo.Selection;
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var options = GetRaceOptions();
        var skeletons = _dellow.CreateSkeletonLibrary();
        var useResult = PrepareResult();
        var addsToPenumbra = _dellow.Configuration.RaceConversion.AddToPenumbra && _dellow.IpcManager.PenumbraIsLoaded();
        _raceConversionInProgress = true;
        _dellow.ExecuteTrackedTask("Converting race", async task =>
        {
            try
            {
                RaceConversionResult result;
                var resultPath = Path.Combine(workingDirectory, name);
                using (_snapshotFileService.BlockChanges())
                {
                    result = await SnapshotRaceConverter.CreateAsync(GameRaceData.FromGame(), workingDirectory,
                        source.FullName, name, options, skeletons,
                        value => task.Report(addsToPenumbra ? value * ConvertPart : value), version).ConfigureAwait(false);
                    if (replacedPath != null)
                        resultPath = ReplaceRaceResult(replacedPath, resultPath);
                }

                // The look can be used while its mod is still being made.
                _dellow.InvokeSnapshotsUpdated();
                useResult(resultPath);
                _dellow.QueueAction(() => _lastRaceConversion = new RaceResult(source.FullName, resultPath, options));
                (string, bool)? mod = addsToPenumbra
                    ? await AddRaceToPenumbraAsync(resultPath, value => task.Report(ConvertPart + value * (1f - ConvertPart))).ConfigureAwait(false)
                    : null;
                NotifyConverted(Path.GetFileName(resultPath), result, mod);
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
