using Dalamud.Interface.Colors;
using Dellow.Features.Pmp;
using Dellow.Services;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The choice on the race page to make a mod of only the converted parts, instead of a whole look. </summary>
public partial class MainWindow
{
    private const int MaximumModNameLength = 100;

    private static readonly (string Name, RacePartKind[] Kinds)[] RacePartGroups =
    [
        ("Hair and tail", [RacePartKind.Hair, RacePartKind.Tail]),
        ("Gear", [RacePartKind.Gear]),
        ("Accessories", [RacePartKind.Accessories]),
        ("Emotes and other animations", [RacePartKind.Animations])
    ];

    private readonly HashSet<string> _racePartKeys = new(StringComparer.OrdinalIgnoreCase);
    private Task<IReadOnlyList<RacePart>>? _racePartsReading;
    private (string? Path, GlamourerHistoryEntry? Version) _racePartsRead;
    // Empty for the usual name.
    private string _racePartsName = string.Empty;

    /// <summary> Several looks would make many mods at once, so this is only for one. </summary>
    private bool MakesRaceParts
        => _dellow.Configuration.RaceConversion.OnlyParts && !ConvertsSeveral;

    private void DrawRaceResultKind()
    {
        var settings = _dellow.Configuration.RaceConversion;
        if (ImGui.RadioButton("A new look", !settings.OnlyParts))
            Choose(false);
        Im.Tooltip.OnHover("Saves the whole character with the converted parts as another look in your album.");
        ImGui.SameLine();
        if (ImGui.RadioButton("Only the parts, as a mod", settings.OnlyParts))
            Choose(true);
        Im.Tooltip.OnHover("Makes a mod for Penumbra with only the parts that you choose, and nothing else of the look. Your album stays as it is.");
        return;

        void Choose(bool onlyParts)
        {
            settings.OnlyParts = onlyParts;
            _dellow.Configuration.Save();
        }
    }

    /// <summary> Reads the parts of the look again if it is another one or has a new version. </summary>
    /// <returns> Null while they are being read, or if they cannot be read. </returns>
    private IReadOnlyList<RacePart>? GetRacePartList()
    {
        if (_racePartsRead.Path != _racePath)
        {
            _racePartKeys.Clear();
            _racePartsName = string.Empty;
            (_racePartsReading, _racePartsRead) = (null, (_racePath, null));
        }

        if (_racePath is { } path && _raceVersionCombo.Selection is { } version && !ReferenceEquals(_racePartsRead.Version, version))
        {
            _racePartsRead = (path, version);
            _racePartsReading = Task.Run(async () => RacePartsMod.FindParts((await PartsExport.ReadAsync(this, path, version).ConfigureAwait(false)).Items));
        }

        return _racePartsReading is { IsCompletedSuccessfully: true } reading ? reading.Result : null;
    }

    private RacePart[] GetChosenRaceParts()
    {
        var hasTail = GetTailProblem() == null;
        return GetRacePartList()?.Where(part => _racePartKeys.Contains(part.Key) && (hasTail || part.Kind != RacePartKind.Tail)).ToArray() ?? [];
    }

    private void DrawRacePartList(float width)
    {
        if (GetRacePartList() is not { } parts)
        {
            if (_racePartsReading is { IsFaulted: true } failed)
                ImGui.TextWrapped($"The look could not be read.\n{failed.Exception!.InnerException?.Message}");
            else if (_racePartsReading == null && (_selectedSnapshotError != null || _selectedSnapshotInfo != null))
                ImGui.TextWrapped("The parts of this look cannot be read.");
            else
                UiHelpers.DrawLoadingText("Reading the look...");
            return;
        }

        if (GetTailProblem() != null)
            parts = parts.Where(part => part.Kind != RacePartKind.Tail).ToArray();
        if (parts.Count == 0)
        {
            ImGui.TextWrapped("This look has no modded parts that can be converted.");
            return;
        }

        var groups = RacePartGroups.Select(group => (group.Name, Parts: parts.Where(part => group.Kinds.Contains(part.Kind)).ToArray()))
            .Where(group => group.Parts.Length > 0).ToArray();
        const int maximumRows = 12;
        var rows = Math.Min(maximumRows, parts.Count + groups.Length);
        using var list = ImRaii.Child("##RaceParts", new Vector2(width, rows * ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().WindowPadding.Y * 2f), true);
        if (!list)
            return;

        foreach (var (name, items) in groups)
            DrawRacePartGroup(name, items);
    }

    private void DrawRacePartGroup(string name, RacePart[] parts)
    {
        const int allChosen = 0b11;
        const int someChosen = 0b01;

        using var id = ImRaii.PushId(name);
        var count = parts.Count(part => _racePartKeys.Contains(part.Key));
        var state = count == 0 ? 0 : count == parts.Length ? allChosen : someChosen;
        if (ImGui.CheckboxFlags($"{name} ({(count == 0 ? string.Empty : $"{count} of ")}{parts.Length})###All", ref state, allChosen))
            foreach (var part in parts)
                Choose(part, state == allChosen);

        using var indent = ImRaii.PushIndent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X, false);
        foreach (var part in parts)
        {
            var isChosen = _racePartKeys.Contains(part.Key);
            if (ImGui.Checkbox($"{part.Name}##{part.Key}", ref isChosen))
                Choose(part, isChosen);
            if (part.Kind == RacePartKind.Tail)
                Im.Tooltip.OnHover("Many tail mods also contain ears. These are converted together with the tail.");
            if (string.IsNullOrWhiteSpace(part.Detail))
                continue;

            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            Im.Text(part.Detail);
        }

        void Choose(RacePart part, bool isWanted)
        {
            if (isWanted)
                _racePartKeys.Add(part.Key);
            else
                _racePartKeys.Remove(part.Key);
        }
    }

    /// <summary> The right page if only the parts are wanted. </summary>
    private void DrawRacePartsResultPage(Snapshot source)
    {
        var area = ImGui.GetContentRegionAvail();
        var convertHeight = 42f * ImGuiHelpers.GlobalScale;
        // The hint below the buttons takes up to five lines.
        var controls = ImGui.GetFrameHeightWithSpacing() * 3f + convertHeight + ImGui.GetTextLineHeightWithSpacing() * 2f
                       + ImGui.GetTextLineHeight() * 5f + ImGui.GetStyle().ItemSpacing.Y * 3f;
        var size = new Vector2(area.X, Math.Clamp(area.Y - controls, 60f * ImGuiHelpers.GlobalScale, area.X));
        if ((_racePhotoView ??= new LookPhotoView(_previewCache)).Draw(source.FullName, size, "No picture yet"))
            ShowLargePhoto(source.FullName, source.Name);

        ImGui.Spacing();
        DrawRaceResultKind();
        // It may have been turned off just now.
        var parts = MakesRaceParts ? GetChosenRaceParts() : [];
        Im.Text("Name of the mod"u8);
        var usualName = GetUsualRacePartsName(source, parts);
        ImGui.SetNextItemWidth(area.X);
        ImGui.InputTextWithHint("##RacePartsName", usualName, ref _racePartsName, MaximumModNameLength);
        var name = string.IsNullOrWhiteSpace(_racePartsName) ? usualName : _racePartsName.Trim();

        var problem = _raceConversionInProgress ? "Another look is being converted..."
            : IsExportingPmp ? "An export is already in progress..."
            : _raceSource != null && MakesRaceParts && GetRacePartList() == null
                ? _racePartsReading is { IsFaulted: true } ? "The look could not be read." : "Reading the look..."
            : parts.Length == 0 && _raceSource != null ? "Choose at least one part on the left first."
            : GetRaceProblem(source);
        var isLoaded = _dellow.IpcManager.PenumbraIsLoaded();
        if (AlbumUi.Button(isLoaded ? "Convert and add to Penumbra###ConvertParts" : "Convert and save as a mod (.pmp)...###ConvertParts",
                FontAwesomeIcon.PeopleArrows,
                problem ?? (isLoaded ? "Converts only the chosen parts, and adds them to your mods in Penumbra right away."
                    : "Penumbra is not running, so the mod is saved as a file."),
                new Vector2(area.X, convertHeight), AlbumButton.Primary, problem != null))
            ConvertRaceParts(source, name, parts, isLoaded);
        if (_dellow.ModExport.DrawFolderButton("Converts only the chosen parts, and saves them as a mod (.pmp) without asking where.", problem))
            ConvertRaceParts(source, name, parts, false, true);

        AlbumUi.DrawMessage("The mod has only the chosen parts and what belongs to them. The face, the skin and all other gear are not in it. "
                            + "Small gaps or clipping are possible, most of all around horns and between genders.");
    }

    private string GetUsualRacePartsName(Snapshot source, RacePart[] parts)
    {
        var name = parts is [{ Kind: not (RacePartKind.Hair or RacePartKind.Tail) } part] ? part.Name
            : parts.Length == 1 ? $"{source.Name} {parts[0].Name}"
            : source.Name;
        return (_raceUseWearer ? _raceWearer : (_raceClan, _raceFemale)) is { } race ? $"{name} for {GetShortRaceName(race.Clan, race.Female)}" : name;
    }

    /// <summary> Mods for one clan also show on the other one. </summary>
    private static string GetShortRaceName(SubRace clan, bool female)
        => $"{(clan.ToRace() == Race.Hyur ? clan.ToName() : clan.ToRace().ToName())}, {(female ? "Female" : "Male")}";

    private void ConvertRaceParts(Snapshot source, string name, RacePart[] parts, bool intoPenumbra, bool toFolder = false)
    {
        RememberRaceChoices();
        // The choices can change while the window for the file is open.
        var options = GetRaceOptions();
        var version = _raceVersionCombo.Selection;
        _dellow.ModExport.Choose("Save Mod", name, target =>
        {
            if (_raceConversionInProgress)
            {
                target.Dispose();
                Notify.Warning("Another look is being converted. Try it again when that is done.");
                return;
            }

            var skeletons = _dellow.CreateSkeletonLibrary();
            _raceConversionInProgress = true;
            _dellow.ExecuteTrackedTask("Converting parts", task => ConvertRacePartsAsync(target, source.FullName, version, parts, options, skeletons, task.Report));
        }, _dellow.Configuration.WorkingDirectory, toFolder, intoPenumbra);
    }

    private async Task ConvertRacePartsAsync(ModTarget target, string sourcePath, GlamourerHistoryEntry? version, RacePart[] parts,
        RaceConversionOptions options, SkeletonLibrary skeletons, Action<float> progress)
    {
        const float convertPart = 0.8f;
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        using var _ = target;
        try
        {
            RacePartsResult result;
            using (_snapshotFileService.BlockChanges())
                result = await SnapshotRaceConverter.CreatePartsAsync(GameRaceData.FromGame(), folder, sourcePath, parts, options, skeletons,
                    value => progress(value * convertPart), version).ConfigureAwait(false);
            // Another export may have been started in the meantime, and the work should not be lost for that.
            while (_pmpExportManager.IsExporting)
                await Task.Delay(250).ConfigureAwait(false);
            var plan = await _pmpExportManager.WritePartsAsync(result.SnapshotPath, target.Path, result.Files, result.Swaps, result.Manipulations,
                result.Design, value => progress(convertPart + value * (1f - convertPart))).ConfigureAwait(false);
            NotifyRaceParts(await target.CompleteAsync().ConfigureAwait(false), result, plan);
        }
        catch (Exception ex)
        {
            Notify.Error($"Could not make the mod.\n{ex.Message}");
            PluginLog.Error($"Could not convert parts of '{sourcePath}': {ex}");
        }
        finally
        {
            DeleteUnsavedLook(folder);
            _dellow.QueueAction(() => _raceConversionInProgress = false);
        }
    }

    private static void NotifyRaceParts(string saved, RacePartsResult result, PmpExportPlan plan)
    {
        var options = plan.Groups.Sum(group => (group["Options"] as JArray)?.Count ?? 0);
        var lines = new List<string> { options == 0 ? saved : $"{saved} It has {options} option(s) in {plan.Groups.Count} group(s)." };
        if (result.Hairstyle is { } hairstyle)
            lines.Add($"The hair replaces hairstyle {hairstyle}. Choose this one on your character to see it.");
        if (result.Tail is { } tail)
            lines.Add($"The tail replaces tail {tail}. Choose this one on your character to see it.");
        if (result.BoneNote is { } note)
            lines.Add(note);
        lines.AddRange(plan.Notes);

        var warnings = new List<string>();
        if (result.LeftOut.Count > 0)
            warnings.Add($"Could not be converted and not in the mod: {string.Join(", ", result.LeftOut)}.");
        var problems = result.Conversion.Problems;
        warnings.AddRange(problems.Take(5));
        if (problems.Count > 5)
            warnings.Add($"and {problems.Count - 5} more problem(s)");
        if (result.Conversion.MissingFileCount > 0)
            warnings.Add($"{result.Conversion.MissingFileCount} mod file(s) were already missing from the original.");
        warnings.AddRange(plan.Problems);

        var message = string.Join('\n', lines.Concat(warnings));
        if (warnings.Count > 0)
            Notify.Warning(message);
        else
            Notify.Success(message);
    }
}
