using System.Threading;
using Penumbra.GameData.Enums;

namespace Dellow.Services.RaceConversion;

/// <summary> A race that gets the parts of a look. </summary>
/// <param name="Options"> How to convert the parts, or null to keep them as they are for the race of the look. </param>
public sealed record RacePartsTarget(SubRace Clan, bool Female, RaceConversionOptions? Options)
{
    public string Name
        => $"{GetName(Clan)} ({(Female ? "female" : "male")})";

    /// <summary> The clans of a race share their models, except for those of the Hyur. </summary>
    public static string GetName(SubRace clan)
        => clan.ToRace() == Race.Hyur ? clan.ToName() : clan.ToRace().ToName();
}

/// <summary> Converts the same parts of a look to several races, one after the other. </summary>
/// <param name="createFolder"> Gives a new temporary folder for each conversion. The caller deletes them. </param>
/// <param name="blockChanges"> Keeps others from changing the look for as long as one race is converted. </param>
internal sealed class RacePartsBatch(GameRaceData game, string sourcePath, GlamourerHistoryEntry? version, IReadOnlyCollection<RacePart> parts,
    SkeletonLibrary? skeletons, Func<string> createFolder, Func<IDisposable> blockChanges)
{
    /// <summary> Races that cannot be converted are left out, unless it is the only one. </summary>
    /// <returns> The results in the order of the races, and why the others are missing. </returns>
    /// <exception cref="InvalidOperationException"> No race could be converted. </exception>
    public async Task<(IReadOnlyList<(RacePartsTarget Target, RacePartsResult Result)> Results, IReadOnlyList<string> Failed)> ConvertAsync(
        IReadOnlyList<RacePartsTarget> targets, Action<float> progress, CancellationToken stop)
    {
        var results = new List<(RacePartsTarget Target, RacePartsResult Result)>();
        var failed = new List<string>();
        foreach (var (index, target) in targets.Index())
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                results.Add((target, await ConvertAsync(target, value => progress((index + value) / targets.Count)).ConfigureAwait(false)));
            }
            catch (Exception ex) when (targets.Count > 1)
            {
                PluginLog.Error($"Could not convert parts of '{sourcePath}' for {target.Name}: {ex}");
                failed.Add($"{target.Name}: {ex.Message}");
            }
        }

        if (results.TrueForAll(item => item.Target.Options == null))
            throw new InvalidOperationException(string.Join('\n', failed));

        // The game can fit gear to several races, but not if these need something else of it. They get models of their own then.
        foreach (var index in RacePartsMerger.FindSharedGear(game, results.ConvertAll(item => (item.Target.Name, item.Result))))
        {
            stop.ThrowIfCancellationRequested();
            if (results[index].Target is not { Options: { } options } target)
                continue;

            try
            {
                results[index] = (target, await ConvertAsync(target with { Options = options with { OwnGear = true } }, _ => { }).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                // The user can still choose the race in the mod.
                PluginLog.Warning($"Could not make own models of the gear for {target.Name}: {ex}");
            }
        }

        stop.ThrowIfCancellationRequested();
        return (results, failed);
    }

    private async Task<RacePartsResult> ConvertAsync(RacePartsTarget target, Action<float> progress)
    {
        using var _ = blockChanges();
        return target.Options is { } options
            ? await SnapshotRaceConverter.CreatePartsAsync(game, createFolder(), sourcePath, parts, options, skeletons, progress, version).ConfigureAwait(false)
            : await SnapshotRaceConverter.KeepPartsAsync(game, createFolder(), sourcePath, parts, progress, version).ConfigureAwait(false);
    }
}
