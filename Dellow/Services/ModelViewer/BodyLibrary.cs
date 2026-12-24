using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace Dellow.Services.ModelViewer;

/// <summary> A part of a modded body that is on this computer. </summary>
/// <param name="Race"> The race that it is made for. </param>
/// <param name="Source"> Where it is from, to tell the user. </param>
/// <param name="Folder"> The snapshot or mod that has it. Parts of the same one fit together. </param>
internal sealed record StoredBody(EquipSlot Slot, GenderRace Race, string Source, string Folder, string FilePath);

/// <summary>
/// Finds modded bodies without gear. Snapshots only have the models that were in use, and under gear that is not the body. But
/// most characters use one of a few kinds of bodies, so another look or an installed mod often has the same one.
/// </summary>
public sealed partial class BodyLibrary(string snapshotPath, string workingDirectory, string modDirectory)
{
    private const int MaximumThreads = 4;

    // Reading all mods takes a while, and they rarely change.
    private static readonly ConcurrentDictionary<string, (DateTime Changed, StoredBody[] Bodies)> Known =
        new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<StoredBody>? _bodies;

    /// <summary> The bodies for a slot. The ones of the own snapshot are first, then those of the others, and then mods. </summary>
    internal IEnumerable<StoredBody> Find(EquipSlot slot)
        => (_bodies ??= Search()).Where(body => body.Slot == slot);

    private StoredBody[] Search()
    {
        var snapshots = GetFolders(workingDirectory)
            .OrderByDescending(path => string.Equals(path, snapshotPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        return Search(snapshots, FindInSnapshot).Concat(Search(GetFolders(modDirectory), FindInMod))
            .DistinctBy(body => (body.Slot, body.Race, body.FilePath.ToLowerInvariant())).ToArray();
    }

    private static string[] GetFolders(string directory)
        => Directory.Exists(directory) ? Directory.GetDirectories(directory) : [];

    private static StoredBody[] Search(string[] folders, Func<string, IEnumerable<StoredBody>> find)
        => folders.AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads).SelectMany(folder =>
        {
            try
            {
                var changed = Directory.EnumerateFiles(folder, "*.json").Select(File.GetLastWriteTimeUtc)
                    .DefaultIfEmpty().Max();
                if (Known.TryGetValue(folder, out var known) && known.Changed == changed)
                    return known.Bodies;

                var bodies = find(folder).ToArray();
                Known[folder] = (changed, bodies);
                return bodies;
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"[Viewer] No bodies were read from '{folder}': {ex.Message}");
                return [];
            }
        }).ToArray();

    private static IEnumerable<StoredBody> FindInSnapshot(string folder)
    {
        var paths = SnapshotPaths.From(folder);
        if (!File.Exists(paths.SnapshotFile) || File.ReadAllText(paths.SnapshotFile) is not { } text || !MayHaveBody(text)
            || JsonConvert.DeserializeObject<SnapshotInfo>(text) is not { } info)
            yield break;

        // Everything that was ever saved, starting with the newest version.
        foreach (var (gamePath, hash) in new[] { info.FileReplacements }
                     .Concat((info.FileMaps ?? []).AsEnumerable().Reverse().Select(map => map.Changes))
                     .SelectMany(GamePathUtil.NormalizeFileMap))
            if (Parse(gamePath) is var (slot, race) && paths.FindAnyExistingHashedFilePath(hash) is { } file)
                yield return new StoredBody(slot, race, $"the look {Path.GetFileName(folder)}", folder, file);
    }

    private static IEnumerable<StoredBody> FindInMod(string folder)
    {
        // Most mods have nothing to do with bodies, so they do not have to be read in full.
        if (!Directory.EnumerateFiles(folder, "*.json").Any(file => MayHaveBody(File.ReadAllText(file)))
            || InstalledMod.Read(folder) is not { } mod)
            yield break;

        foreach (var container in mod.Containers)
            foreach (var (gamePath, target) in PmpExportPlan.GetPaths(container, "Files"))
                if (Parse(gamePath) is var (slot, race) && mod.GetFilePath(target) is { } file && File.Exists(file))
                    yield return new StoredBody(slot, race, $"the mod {mod.Info.Name}", folder, file);
    }

    private static bool MayHaveBody(string text)
        => text.Contains("e0000_", StringComparison.OrdinalIgnoreCase) || text.Contains("e0279_", StringComparison.OrdinalIgnoreCase);

    private static (EquipSlot Slot, GenderRace Race)? Parse(string gamePath)
        => BodyRegex().Match(gamePath) is { Success: true } match
            ? (match.Groups["slot"].Value.ToLowerInvariant() switch
                {
                    "top" => EquipSlot.Body,
                    "glv" => EquipSlot.Hands,
                    "dwn" => EquipSlot.Legs,
                    _ => EquipSlot.Feet
                }, (GenderRace)ushort.Parse(match.Groups["race"].Value, CultureInfo.InvariantCulture))
            : null;

    // The first set is what characters wear when they wear nothing. The Emperor's New gear cannot be seen, so body mods are in
    // both of them.
    [GeneratedRegex(@"^chara/equipment/e(?<set>0000|0279)/model/c(?<race>\d{4})e\k<set>_(?<slot>top|glv|dwn|sho)\.mdl$",
        RegexOptions.IgnoreCase)]
    private static partial Regex BodyRegex();
}
