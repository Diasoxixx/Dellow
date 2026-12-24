using System.Text.RegularExpressions;
using System.Threading;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.MaterialFixes;

/// <summary> Looks for a missing material in everything that is on this computer. </summary>
public static partial class MaterialSearch
{
    private const int MaximumThreads = 4;
    private const int MaximumOffers = 40;

    /// <param name="snapshotPath"> The look that lacks the material. </param>
    /// <param name="workingDirectory"> Where all looks are. </param>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    public static IReadOnlyList<MaterialOffer> Find(MissingMaterial missing, string snapshotPath, string workingDirectory,
        string modDirectory, CancellationToken cancellation)
    {
        var name = GetComparableName(missing.Name);
        // The own older versions are the most likely to fit.
        var snapshots = Directory.Exists(workingDirectory)
            ? Directory.GetDirectories(workingDirectory)
                .OrderByDescending(path => string.Equals(path, snapshotPath, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        var mods = Directory.Exists(modDirectory) ? Directory.GetDirectories(modDirectory) : [];
        return Search(snapshots, path => FindInSnapshot(name, path, path == snapshotPath), cancellation)
            .Concat(Search(mods, path => FindInMod(name, path), cancellation))
            .DistinctBy(offer => PluginUtil.GetFileHash(offer.Content)).Take(MaximumOffers).ToArray();
    }

    private static MaterialOffer[] Search(string[] folders, Func<string, IEnumerable<MaterialOffer>> find,
        CancellationToken cancellation)
        => folders.AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads).WithCancellation(cancellation)
            .SelectMany(folder =>
            {
                try
                {
                    return find(folder).ToArray();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PluginLog.Verbose($"[Materials] Skipped '{folder}': {ex.Message}");
                    return [];
                }
            }).ToArray();

    private static IEnumerable<MaterialOffer> FindInSnapshot(string name, string snapshotPath, bool isOwn)
    {
        var paths = SnapshotPaths.From(snapshotPath);
        if (!File.Exists(paths.SnapshotFile)
            || JsonConvert.DeserializeObject<SnapshotInfo>(File.ReadAllText(paths.SnapshotFile)) is not { } info)
            yield break;

        // Everything that was ever saved, starting with the newest version.
        var files = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, hash) in new[] { info.FileReplacements }.Concat((info.FileMaps ?? []).AsEnumerable().Reverse().Select(map => map.Changes))
                     .SelectMany(GamePathUtil.NormalizeFileMap))
        {
            if (!files.TryGetValue(path, out var hashes))
                files[path] = hashes = [];
            if (!hashes.Contains(hash, StringComparer.OrdinalIgnoreCase))
                hashes.Add(hash);
        }

        var folderName = Path.GetFileName(snapshotPath);
        foreach (var hash in files.Where(file => IsMatch(file.Key, name)).SelectMany(file => file.Value).Distinct())
            if (ReadBlob(hash) is { } content)
                yield return new MaterialOffer(isOwn ? "An older version of this look" : $"Look: {folderName}", content,
                    path => files.GetValueOrDefault(path, []).Select(ReadBlob).FirstOrDefault(data => data != null));

        byte[]? ReadBlob(string hash)
            => paths.FindAnyExistingHashedFilePath(hash) is { } path ? File.ReadAllBytes(path) : null;
    }

    private static IEnumerable<MaterialOffer> FindInMod(string name, string directory)
    {
        if (InstalledMod.Read(directory) is not { } mod)
            yield break;

        var options = mod.Containers.Select(container => (Name: container["Name"]?.ToString(),
            Files: PmpExportPlan.GetPaths(container, "Files").ToLookup(file => file.GamePath, file => file.Target,
                StringComparer.OrdinalIgnoreCase))).ToArray();
        foreach (var option in options)
            foreach (var target in option.Files.Where(file => IsMatch(file.Key, name)).SelectMany(file => file).Distinct())
                if (ReadFile(target) is { } content)
                    yield return new MaterialOffer(
                        string.IsNullOrWhiteSpace(option.Name) ? $"Mod: {mod.Info.Name}" : $"Mod: {mod.Info.Name} ({option.Name})", content,
                        // The colors of the same option first, then what the mod has otherwise.
                        path => options.Prepend(option).SelectMany(other => other.Files[path]).Select(ReadFile)
                            .FirstOrDefault(data => data != null));

        byte[]? ReadFile(string target)
            => mod.GetFilePath(target) is { } path && File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private static bool IsMatch(string gamePath, string name)
        => gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)
           && string.Equals(GetComparableName(gamePath), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The same gear can be there for several races. Mods that have names of their own can also be moved to other gear, but the
    /// names of the game are the same for all gear.
    /// </summary>
    internal static string GetComparableName(string path)
    {
        var name = Path.GetFileName(path);
        return OwnNameRegex().Match(name) is { Success: true } match ? match.Groups["name"].Value : RaceRegex().Replace(name, "mt_c");
    }

    /// <summary> How many letters are different. </summary>
    internal static int GetDifference(string first, string second)
    {
        var row = Enumerable.Range(0, second.Length + 1).ToArray();
        for (var i = 1; i <= first.Length; ++i)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= second.Length; ++j)
            {
                var changed = corner + (char.ToLowerInvariant(first[i - 1]) == char.ToLowerInvariant(second[j - 1]) ? 0 : 1);
                corner = row[j];
                row[j] = Math.Min(changed, Math.Min(row[j], row[j - 1]) + 1);
            }
        }

        return row[second.Length];
    }

    [GeneratedRegex(@"^mt_c\d{4}", RegexOptions.IgnoreCase)]
    private static partial Regex RaceRegex();

    [GeneratedRegex(@"^mt_c\d{4}[a-z]\d{4}(?<name>_[a-z]{3}_.{3,}\.mtrl)$", RegexOptions.IgnoreCase)]
    private static partial Regex OwnNameRegex();
}
