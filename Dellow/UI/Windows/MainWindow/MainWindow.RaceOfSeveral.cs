using System.Threading;
using Dellow.Common;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> Converts all looks that are chosen in the album to another race, one after the other. </summary>
public partial class MainWindow
{
    private const int MaximumListedRaceProblems = 6;

    // Read once for every frame, since the whole album is searched for it.
    private Snapshot[] _raceLooks = [];

    // The races of them. Read again when the list of looks was, since they can have new versions then.
    private Dictionary<string, (SubRace Clan, bool Female)> _severalRaces = [];
    private (string Paths, object? List) _severalRacesSource = (string.Empty, null);

    // Only while several looks are converted.
    private CancellationTokenSource? _severalRacesStop;

    private bool ConvertsSeveral
        => _raceLooks.Length > 1;

    private void DrawSeveralRaceLooks()
    {
        DellowTheme.DrawTitle($"Change the race of {_raceLooks.Length} looks");
        var width = ImGui.GetContentRegionAvail().X;
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
            Im.Text(AlbumUi.Shorten(string.Join(", ", _raceLooks.Select(look => look.Name)), width));
        Im.Tooltip.OnHover(string.Join('\n', _raceLooks.Select(look => look.Name)));
        if (_friendRaceLooks.Length > 0)
        {
            if (AlbumUi.Button("Back to Friends", FontAwesomeIcon.ArrowLeft))
                _page = AlbumPage.Friends;
            return;
        }

        if (_selectedSnapshot is { } selected
            && AlbumUi.Button(AlbumUi.Shorten($"Only '{selected.Name}'", width * 0.8f), null, "Convert one look, and choose only that one in the album."))
        {
            _chosenLooks.Clear();
            _raceLooks = [];
        }
    }

    private void DrawSeveralRaceResults()
    {
        ReadSeveralRaces();
        var area = ImGui.GetContentRegionAvail();
        var convertHeight = 42f * ImGuiHelpers.GlobalScale;
        var footer = convertHeight + ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeight() * 5f + ImGui.GetStyle().ItemSpacing.Y * 3f;
        using (var child = ImRaii.Child("RaceLooks", new Vector2(area.X, area.Y - footer), false))
        {
            if (child)
                DrawChosenPhotos(_raceLooks, GetRaceNote);
        }

        DrawAddRaceToPenumbra();
        var problem = _raceConversionInProgress ? "Other looks are being converted..."
            : GetRaceParts() == RaceConversionParts.None ? "Select what to convert first."
            : _raceUseWearer && GetRaceWearerProblem() is { } wearerProblem ? wearerProblem
            : !_dellow.Configuration.HasLookFolder ? "Choose a folder for your looks in the settings first."
            : Array.TrueForAll(_raceLooks, HasTargetRace) ? "All of these looks have this race and gender already."
            : null;
        if (_severalRacesStop is { } stop)
        {
            var isStopping = stop.IsCancellationRequested;
            if (AlbumUi.Button(isStopping ? "Stopping..." : "Stop", FontAwesomeIcon.Stop,
                    "The look that is being converted now is still finished. The others stay as they are.",
                    new Vector2(area.X, convertHeight), disabled: isStopping))
                stop.Cancel();
        }
        else if (AlbumUi.Button(GetConvertLabel("Convert all", area.X), FontAwesomeIcon.PeopleArrows, problem ?? "Make a converted look of each. The originals stay as they are.",
                new Vector2(area.X, convertHeight), AlbumButton.Primary, problem != null))
            ConvertSeveral(_raceLooks);
        AlbumUi.DrawMessage((_dellow.Configuration.RaceConversion.OnlyParts ? "A mod of only the parts can be made of one look at a time. " : string.Empty)
                            + "The new looks are called like the old ones, with \"converted\" behind it. Looks that have this race and gender already are left out. "
                            + "Faces are not converted, and neither are their ears and horns.");
    }

    private void ReadSeveralRaces()
    {
        var paths = Array.ConvertAll(_raceLooks, look => look.FullName);
        var source = (string.Join('|', paths), _snapshotList);
        if (_severalRacesSource.Paths == source.Item1 && ReferenceEquals(_severalRacesSource.List, source._snapshotList))
            return;

        _severalRacesSource = source;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            var races = new Dictionary<string, (SubRace, bool)>();
            foreach (var path in paths)
                try
                {
                    if (await ReadRaceAsync(path).ConfigureAwait(false) is { } race)
                        races[path] = race;
                }
                catch (Exception ex)
                {
                    PluginLog.Warning($"Could not read the race of '{path}': {ex.Message}");
                }

            _dellow.QueueAction(() =>
            {
                if (_severalRacesSource.Paths == source.Item1)
                    _severalRaces = races;
            });
        });
    }

    private string? GetRaceNote(Snapshot look)
        => !_severalRaces.TryGetValue(look.FullName, out var race) ? null
            : HasTargetRace(look) ? "Stays as it is"
            : $"{race.Clan.ToRace().ToName()}, {(race.Female ? "Female" : "Male")}";

    /// <summary> Whether there is nothing to convert. False as long as that is not known. </summary>
    private bool HasTargetRace(Snapshot look)
        => (_raceUseWearer ? _raceWearer : (_raceClan, _raceFemale)) is { } target && _severalRaces.TryGetValue(look.FullName, out var race)
           && SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female) == SnapshotRaceConverter.GetGenderRace(target.Clan, target.Female);

    private void ConvertSeveral(IReadOnlyList<Snapshot> sources)
    {
        RememberRaceChoices();
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        // The names are looked up now, as the list of looks may only be read on this thread.
        // Long names are shortened, so two of them can end up the same.
        var newNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var looks = sources.Select(source =>
        {
            var newName = GetFreeRaceName(source.Name, newNames);
            newNames.Add(newName);
            return (source.FullName, source.Name, NewName: newName);
        }).ToArray();
        var options = GetRaceOptions();
        var skeletons = _dellow.CreateSkeletonLibrary();
        var addsToPenumbra = _dellow.Configuration.RaceConversion.AddToPenumbra && _dellow.IpcManager.PenumbraIsLoaded();
        _raceConversionInProgress = true;
        var stop = _severalRacesStop = new CancellationTokenSource();
        _dellow.ExecuteTrackedTask($"Converting {looks.Length} looks", async task =>
        {
            var problems = new List<string>();
            var (created, skipped, left, added) = (0, 0, 0, 0);
            try
            {
                var target = options.WearerPath == null ? (options.Clan, options.Female) : await ReadRaceAsync(options.WearerPath).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The look of the character has no complete Glamourer design.");
                foreach (var (index, (path, name, newName)) in looks.Index())
                {
                    if (stop.IsCancellationRequested)
                    {
                        left = looks.Length - index;
                        break;
                    }

                    try
                    {
                        if (await ReadRaceAsync(path).ConfigureAwait(false) is not { } race)
                            throw new InvalidDataException("This look has no complete Glamourer design.");
                        var parts = SnapshotRaceConverter.HasTail(race.Clan) ? options.Parts : options.Parts & ~RaceConversionParts.Tail;
                        if (path == options.WearerPath || parts == RaceConversionParts.None
                            || SnapshotRaceConverter.GetGenderRace(race.Clan, race.Female) == SnapshotRaceConverter.GetGenderRace(target.Clan, target.Female))
                        {
                            ++skipped;
                            continue;
                        }

                        RaceConversionResult result;
                        using (_snapshotFileService.BlockChanges())
                            result = await SnapshotRaceConverter.CreateAsync(GameRaceData.FromGame(), workingDirectory, path, newName,
                                options with { Parts = parts }, skeletons, progress => task.Report((index + (addsToPenumbra ? progress * ConvertPart : progress)) / looks.Length)).ConfigureAwait(false);
                        ++created;
                        if (result.Problems.Count > 0)
                            problems.Add($"{newName}: {result.Problems.Count} model(s) could not be converted.");
                        if (result.MissingFileCount > 0)
                            problems.Add($"{newName}: {result.MissingFileCount} mod file(s) were already missing from the original.");
                        foreach (var problem in result.Problems)
                            PluginLog.Warning($"'{newName}': {problem}");
                        if (!addsToPenumbra)
                            continue;

                        var mod = await AddRaceToPenumbraAsync(Path.Combine(workingDirectory, newName),
                            progress => task.Report((index + ConvertPart + progress * (1f - ConvertPart)) / looks.Length)).ConfigureAwait(false);
                        if (mod.IsProblem)
                            problems.Add(mod.Text);
                        else
                            ++added;
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Error($"Could not convert '{path}': {ex}");
                        problems.Add($"{name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not convert the looks: {ex}");
                problems.Add(ex.Message);
            }
            finally
            {
                _dellow.QueueAction(() => (_raceConversionInProgress, _severalRacesStop) = (false, null));
            }

            if (created > 0)
                _dellow.InvokeSnapshotsUpdated();
            NotifySeveralConverted(created, skipped, left, added, problems);
        });
    }

    private static void NotifySeveralConverted(int created, int skipped, int left, int added, IReadOnlyList<string> problems)
    {
        var text = $"Converted {created} look(s)." + (added > 0 ? $" Penumbra is adding {added} of them to your mods." : string.Empty) + (skipped > 0 ? $" Left out {skipped}, because there was nothing to convert." : string.Empty)
                   + (left > 0 ? $" Stopped before the other {left}." : string.Empty);
        if (problems.Count == 0)
        {
            if (created > 0)
                Notify.Success(text);
            else
                Notify.Info(text);
            return;
        }

        Notify.Warning($"{text}\n{string.Join('\n', problems.Take(MaximumListedRaceProblems))}"
                       + (problems.Count > MaximumListedRaceProblems ? $"\nand {problems.Count - MaximumListedRaceProblems} more" : string.Empty));
    }

    private static async Task<(SubRace Clan, bool Female)?> ReadRaceAsync(string path)
    {
        var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(SnapshotPaths.From(path).GlamourerHistoryFile).ConfigureAwait(false);
        return history?.Entries.LastOrDefault() is { } entry && SnapshotRaceConverter.TryGetRace(entry.GlamourerString, out var clan, out var female)
            ? (clan, female)
            : null;
    }
}
