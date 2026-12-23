using Dellow.Common;
using Dellow.Services.RaceConversion;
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
    private bool _raceOutfit = true;
    private string _raceName = string.Empty;

    private void DrawRaceButton()
    {
        var disabled = _raceConversionInProgress || _selectedSnapshot == null;
        var tooltip = _raceConversionInProgress
            ? "Converting the snapshot..."
            : disabled
                ? "Select a snapshot to convert it to another race"
                : "Convert to another race: make the modded hair and gear of this snapshot show on another race, such as Au Ra.";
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
        {
            _raceWearerCombo.Draw("##RaceWearer", "Select a Snapshot...", width);
            ImGui.Checkbox("Hair", ref _raceHair);
            ImGui.SameLine();
            ImGui.Checkbox("Outfit and accessories", ref _raceOutfit);
        }
        else
        {
            DrawRaceSelection(width);
        }

        ImGui.Spacing();
        Im.Text("Name of the new snapshot"u8);
        ImGui.SetNextItemWidth(width);
        Im.Input.Text("##RaceName", ref _raceName);

        ImGui.Spacing();
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width))
            Im.TextWrapped(
                "Uses the newest state of the snapshot and does not change it. Faces, ears, horns and tails are not converted. Small gaps or clipping are possible, most of all around horns and between genders.");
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
        if (_raceUseWearer)
        {
            if (!_raceHair && !_raceOutfit)
                return "Select what the character should get first.";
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

    private void ConvertRace(Snapshot source, string name)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var options = new RaceConversionOptions(_raceClan, _raceFemale,
            _raceUseWearer ? _raceWearerCombo.Selection!.Value.FullName : null, _raceHair, _raceOutfit);
        _raceConversionInProgress = true;
        _dellow.ExecuteTrackedTask("Converting race", async task =>
        {
            try
            {
                RaceConversionResult result;
                using (_snapshotFileService.BlockChanges())
                    result = await SnapshotRaceConverter.CreateAsync(GameRaceData.FromGame(), workingDirectory,
                        source.FullName, name, options, task.Report).ConfigureAwait(false);

                var summary =
                    $"Created '{name}'. Reshaped {result.ReshapedCount} model(s), and {result.ReusedCount} more fit(s) without changes.";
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
                _dellow.InvokeSnapshotsUpdated();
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
