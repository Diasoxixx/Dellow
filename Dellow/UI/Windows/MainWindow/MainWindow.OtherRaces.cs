using System.Threading;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The choice of more races for a mod of converted parts. </summary>
public partial class MainWindow
{
    private const string OtherRacesPopupId = "OtherRaces";

    // Only while parts are converted for several races.
    private CancellationTokenSource? _racePartsStop;

    /// <summary> The races that the mod is for. The chosen one is the first. Empty as long as that is not known. </summary>
    private IReadOnlyList<RacePartsTarget> GetRacePartsTargets(RacePart[] parts)
    {
        if (!MakesRaceParts || parts.Length == 0 || _raceSource is not { } source || GetRaceProblem(_selectedSnapshot) != null
            || (_raceUseWearer ? _raceWearer : (_raceClan, _raceFemale)) is not { } race)
            return [];

        var options = GetRaceOptions();
        // The chosen numbers and the changes by hand only fit one race.
        var others = options with { WearerPath = null, HairSlot = null, TailSlot = null, Hair = null, Tail = null };
        var result = new List<RacePartsTarget> { new(race.Clan, race.Female, options) };
        result.AddRange(ModelRaces.Where(other => CanAlsoConvertTo(other, parts) && IsOtherRaceChosen(other))
            .Select(other => new RacePartsTarget(other.Clan, other.Female, others with { Clan = other.Clan, Female = other.Female })));
        if (_dellow.Configuration.RaceConversion.KeepOriginalRace)
            result.Add(new RacePartsTarget(source.Clan, source.Female, null));
        return result;
    }

    private bool IsOtherRaceChosen((SubRace Clan, bool Female) race)
        => _dellow.Configuration.RaceConversion.OtherRaces.Contains(SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female));

    /// <summary> Not the race of the look, not the one that is chosen already, and none that has no place for the parts. </summary>
    private bool CanAlsoConvertTo((SubRace Clan, bool Female) race, RacePart[] parts)
    {
        var model = SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female);
        return !IsSame(_raceSource) && !IsSame(_raceUseWearer ? _raceWearer : (_raceClan, _raceFemale))
                                    && (SnapshotRaceConverter.HasTail(race.Clan) || parts.Length == 0 || parts.Any(part => part.Kind != RacePartKind.Tail));

        bool IsSame((SubRace Clan, bool Female)? other)
            => other is { } value && SnapshotRaceConverter.GetGenderRace(value.Clan, value.Female) == model;
    }

    private void DrawOtherRaces()
    {
        var settings = _dellow.Configuration.RaceConversion;
        var parts = GetChosenRaceParts();
        var count = ModelRaces.Count(race => CanAlsoConvertTo(race, parts) && IsOtherRaceChosen(race)) + (settings.KeepOriginalRace ? 1 : 0);
        if (AlbumUi.Button($"{(count == 0 ? "Also for other races..." : $"Also for {count} other race(s)...")}###OtherRacesButton", FontAwesomeIcon.Users,
                "Puts the same parts for several races into one mod."))
            ImGui.OpenPopup(OtherRacesPopupId);

        using var popup = ImRaii.Popup(OtherRacesPopupId);
        if (!popup)
            return;

        Im.Text("Also convert the parts for"u8);
        using (var table = ImRaii.Table("##OtherRaces", 3, ImGuiTableFlags.SizingFixedFit))
        {
            if (table)
                foreach (var races in ModelRaces.GroupBy(race => race.Clan))
                {
                    if (!races.Any(race => CanAlsoConvertTo(race, parts)))
                        continue;

                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    Im.Text(RacePartsTarget.GetName(races.Key));
                    foreach (var race in races)
                    {
                        ImGui.TableNextColumn();
                        if (CanAlsoConvertTo(race, parts))
                            DrawOtherRace(race);
                    }
                }
        }

        if (_raceSource is { } source)
        {
            var keeps = settings.KeepOriginalRace;
            if (ImGui.Checkbox($"Also keep it for {GetShortRaceName(source.Clan, source.Female)}", ref keeps))
            {
                settings.KeepOriginalRace = keeps;
                _dellow.Configuration.Save();
            }

            Im.Tooltip.OnHover("Adds the original parts, so that the mod also works for the race of the look.");
        }

        if (parts.Any(part => part.Kind is RacePartKind.Hair or RacePartKind.Tail))
            ImGui.TextDisabled("What you replace or adjust by hand is only for the first race.\nThe others replace an automatic hairstyle or tail.");
    }

    private void DrawOtherRace((SubRace Clan, bool Female) race)
    {
        var isChosen = IsOtherRaceChosen(race);
        if (!ImGui.Checkbox($"{(race.Female ? "Female" : "Male")}##{race.Clan}", ref isChosen))
            return;

        var model = SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female);
        var chosen = _dellow.Configuration.RaceConversion.OtherRaces;
        chosen.RemoveAll(other => other == model);
        if (isChosen)
            chosen.Add(model);
        _dellow.Configuration.Save();
    }

    /// <summary> The names of some races, which are shorter if both genders are there. </summary>
    private static string JoinRaces(IEnumerable<RacePartsTarget> races)
        => string.Join(", ", races.GroupBy(race => RacePartsTarget.GetName(race.Clan))
            .Select(group => group.DistinctBy(race => race.Female).Count() > 1 ? group.Key : group.First().Name));
}
