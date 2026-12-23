using System.Threading;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;

namespace Dellow.Features.Mods;

/// <summary> A mod that a piece of a look is from. </summary>
/// <param name="Mod"> The mod. </param>
/// <param name="FileCount"> How many files of the piece are from it. </param>
/// <param name="IsSaved"> Whether this was stored with the snapshot, instead of found by comparing files. </param>
/// <param name="Others"> Other mods that have the same files, so that it could be one of them as well. </param>
public sealed record PieceMod(ModInfo Mod, int FileCount, bool IsSaved, IReadOnlyList<ModInfo> Others);

/// <summary> A piece of a look, such as a hairstyle or a pair of shoes. </summary>
public sealed record LookPiece(string Name, string Details, int FileCount, IReadOnlyList<PieceMod> Mods);

/// <summary> Finds out which mods the pieces of a look are from. </summary>
public static class ModFinder
{
    private const int MaximumThreads = 4;

    private sealed record SavedFile(string Path, long Length);

    /// <param name="items"> The pieces of the look. </param>
    /// <param name="files"> The files of the look, as game path and hash. </param>
    /// <param name="filesDirectory"> Where the snapshot keeps its files. </param>
    /// <param name="sourceMods"> The mods that were stored with the snapshot. </param>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    /// <param name="progress"> Is told how many of the installed mods were looked at. </param>
    /// <param name="cancellation"> Stops the search. </param>
    public static IReadOnlyList<LookPiece> Find(SnapshotChangedItemSet items, IReadOnlyDictionary<string, string> files,
        string filesDirectory, IReadOnlyList<SourceMod> sourceMods, string modDirectory, Action<float>? progress,
        CancellationToken cancellation)
    {
        var pieces = items.AllItems.Select(item => (Item: item, Paths: items.GamePathsByItemKey.TryGetValue(item.Key, out var paths)
                ? paths.Where(files.ContainsKey).ToArray()
                : []))
            .Where(piece => piece.Paths.Length > 0).ToArray();

        var modsByPath = new Dictionary<string, HashSet<ModInfo>>(StringComparer.OrdinalIgnoreCase);
        var savedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var savedMods = new Dictionary<string, ModInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in sourceMods)
            foreach (var hash in mod.Files)
                savedMods[hash] = new ModInfo(mod.Name, mod.Author, mod.Website);

        var unknown = new Dictionary<string, SavedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in pieces.SelectMany(piece => piece.Paths).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (savedMods.TryGetValue(files[path], out var mod))
            {
                modsByPath[path] = [mod];
                savedPaths.Add(path);
            }
            else if (new FileInfo(SnapshotBlobUtil.ResolveBlobPath(filesDirectory, files[path], path)) is { Exists: true } file)
            {
                unknown[path] = new SavedFile(file.FullName, file.Length);
            }
        }

        foreach (var (mod, paths) in FindInstalledMods(unknown, modDirectory, progress, cancellation))
            foreach (var path in paths)
            {
                if (!modsByPath.TryGetValue(path, out var mods))
                    modsByPath[path] = mods = [];
                mods.Add(mod);
            }

        var totals = modsByPath.Values.SelectMany(mods => mods).CountBy(mod => mod).ToDictionary();
        return pieces.Select(piece => new LookPiece(piece.Item.Name, piece.Item.AdditionalData, piece.Paths.Length,
            ChooseMods(piece.Paths, modsByPath, savedPaths, totals))).ToArray();
    }

    /// <summary> Compares the files with those that the installed mods have for the same game paths. </summary>
    private static IReadOnlyList<(ModInfo Mod, string[] Paths)> FindInstalledMods(IReadOnlyDictionary<string, SavedFile> files,
        string modDirectory, Action<float>? progress, CancellationToken cancellation)
    {
        if (files.Count == 0 || !Directory.Exists(modDirectory))
            return [];

        var directories = Directory.GetDirectories(modDirectory);
        var done = 0;
        return directories.AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads).WithCancellation(cancellation)
            .Select(directory =>
            {
                try
                {
                    return InstalledMod.Read(directory) is { } mod ? (mod.Info, Paths: GetMatches(mod, files, cancellation)) : default;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PluginLog.Verbose($"[Mods] Skipped the installed mod in '{directory}': {ex.Message}");
                    return default;
                }
                finally
                {
                    progress?.Invoke(Interlocked.Increment(ref done) / (float)directories.Length);
                }
            })
            .Where(match => match.Paths is { Length: > 0 }).ToArray();
    }

    private static string[] GetMatches(InstalledMod mod, IReadOnlyDictionary<string, SavedFile> files, CancellationToken cancellation)
    {
        var root = Path.GetFullPath(mod.Directory) + Path.DirectorySeparatorChar;
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Options often use the same file for several paths.
        var comparisons = new Dictionary<(string, string), bool>();
        foreach (var (gamePath, target) in mod.Containers.SelectMany(container => PmpExportPlan.GetPaths(container, "Files")))
        {
            if (matches.Contains(gamePath) || !files.TryGetValue(gamePath, out var saved))
                continue;

            cancellation.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(Path.Combine(root, target.Replace('\\', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!comparisons.TryGetValue((path, saved.Path), out var isSame))
                comparisons[(path, saved.Path)] = isSame = new FileInfo(path) is { Exists: true } file
                                                           && file.Length == saved.Length && FileContent.IsSame(path, saved.Path);
            if (isSame)
                matches.Add(gamePath);
        }

        return matches.ToArray();
    }

    /// <summary> Finds as few mods as possible that together have all files of a piece, starting with the one that has the most. </summary>
    private static List<PieceMod> ChooseMods(string[] paths, IReadOnlyDictionary<string, HashSet<ModInfo>> modsByPath,
        IReadOnlySet<string> savedPaths, IReadOnlyDictionary<ModInfo, int> totals)
    {
        var result = new List<PieceMod>();
        var remaining = paths.Where(modsByPath.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            // Many mods bring the files of others along, so the one that is used the most in the whole look goes first.
            var candidates = remaining.SelectMany(path => modsByPath[path]).CountBy(mod => mod)
                .OrderByDescending(mod => mod.Value).ThenByDescending(mod => totals[mod.Key])
                .ThenBy(mod => mod.Key.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            var (best, count) = candidates[0];
            var found = remaining.Where(path => modsByPath[path].Contains(best)).ToArray();
            var others = candidates.Skip(1).Select(mod => mod.Key)
                .Where(mod => found.All(path => modsByPath[path].Contains(mod))).ToArray();
            result.Add(new PieceMod(best, count, found.All(savedPaths.Contains), others));
            remaining.ExceptWith(found);
        }

        return result;
    }
}
