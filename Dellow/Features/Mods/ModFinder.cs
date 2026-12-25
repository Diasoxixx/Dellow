using System.Text.RegularExpressions;
using System.Threading;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;

namespace Dellow.Features.Mods;

/// <summary> A mod that a piece of a look has files from. </summary>
/// <param name="Mod"> The mod. </param>
/// <param name="FileCount"> How many files of the piece are from it. </param>
/// <param name="ResavedCount"> How many of them have the same content in another form, such as smaller textures. </param>
/// <param name="IsSaved"> Whether this was stored with the snapshot, instead of found by comparing files. </param>
/// <param name="IsOnlyShared"> Whether it only has files that other pieces use as well, such as the skin. </param>
/// <param name="Others"> Other mods that have the same files, so that it could be one of them as well. </param>
public sealed record PieceMod(ModInfo Mod, int FileCount, int ResavedCount, bool IsSaved, bool IsOnlyShared,
    IReadOnlyList<ModInfo> Others);

/// <summary> A piece of a look, such as a hairstyle or a pair of shoes. </summary>
/// <param name="IsFound"> Whether the mod of the piece itself is known, and not only the one of its skin or the like. </param>
/// <param name="Probably"> If it is not known, an installed mod that the piece could be another version of. </param>
public sealed record LookPiece(string Name, string Details, int FileCount, bool IsFound, IReadOnlyList<PieceMod> Mods,
    ModInfo? Probably);

/// <param name="UnreadableMods"> The folders of mods that could not be compared completely. </param>
public sealed record ModSearchResult(IReadOnlyList<LookPiece> Pieces, IReadOnlyList<string> UnreadableMods)
{
    public static readonly ModSearchResult Empty = new([], []);
}

/// <summary> Finds out which mods the pieces of a look are from. </summary>
/// <param name="gameFileExists"> Whether the game itself has a file. </param>
public sealed partial class ModFinder(Func<string, bool> gameFileExists)
{
    private const int MaximumThreads = 4;

    /// <summary> What an installed mod has for the files of the look. </summary>
    private sealed record Candidate(string Folder, ModInfo? Mod, IReadOnlyDictionary<string, FileMatch> Matches,
        IReadOnlySet<string> Declared, bool IsUnreadable);

    /// <summary> What is known about the files of the look, by their game path. </summary>
    private sealed class Evidence
    {
        public readonly Dictionary<string, HashSet<ModInfo>> Mods = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, HashSet<ModInfo>> Declared = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Saved = new(StringComparer.OrdinalIgnoreCase);
        /// <summary> Which mods only have a file in another form. Mods can write the same path with other capitals. </summary>
        public readonly Dictionary<string, HashSet<ModInfo>> Resaved = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<ModInfo, int> Totals = [];

        /// <summary> In how many pieces a file is. </summary>
        public Dictionary<string, int> Uses = new(StringComparer.OrdinalIgnoreCase);

        public bool Has(string path, ModInfo mod)
            => Mods.TryGetValue(path, out var mods) && mods.Contains(mod);

        public bool IsResaved(string path, ModInfo mod)
            => Resaved.TryGetValue(path, out var mods) && mods.Contains(mod);
    }

    /// <param name="items"> The pieces of the look. </param>
    /// <param name="files"> The files of the look, as game path and hash. </param>
    /// <param name="filesDirectory"> Where the snapshot keeps its files. </param>
    /// <param name="sourceMods"> The mods that were stored with the snapshot. </param>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    /// <param name="progress"> Is told how many of the installed mods were looked at. </param>
    /// <param name="cancellation"> Stops the search. </param>
    public ModSearchResult Find(SnapshotChangedItemSet items, IReadOnlyDictionary<string, string> files,
        string filesDirectory, IReadOnlyList<SourceMod> sourceMods, string modDirectory, Action<float>? progress,
        CancellationToken cancellation)
    {
        var pieces = items.AllItems.Select(item => (Item: item, Paths: items.GamePathsByItemKey.TryGetValue(item.Key, out var paths)
                ? paths.Where(files.ContainsKey).ToArray()
                : []))
            .Where(piece => piece.Paths.Length > 0).ToArray();

        var evidence = new Evidence
        {
            Uses = pieces.SelectMany(piece => piece.Paths).CountBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(StringComparer.OrdinalIgnoreCase)
        };
        var guesses = ReadSavedMods(evidence, files, sourceMods);

        var unknown = evidence.Uses.Keys.Where(path => !evidence.Saved.Contains(path)).ToDictionary(path => path,
            path => SnapshotBlobUtil.ResolveBlobPath(filesDirectory, files[path], path), StringComparer.OrdinalIgnoreCase);
        var candidates = FindInstalledMods(unknown, modDirectory, progress, cancellation);
        foreach (var candidate in candidates)
            if (candidate.Mod is { } mod)
            {
                foreach (var (path, match) in candidate.Matches)
                {
                    AddTo(evidence.Mods, path, mod);
                    if (match == FileMatch.Resaved)
                        AddTo(evidence.Resaved, path, mod);
                }

                foreach (var path in candidate.Declared)
                    AddTo(evidence.Declared, path, mod);
            }

        KeepBestMatches(evidence, guesses);
        UseSameFiles(evidence, files);

        evidence.Totals = evidence.Mods.Values.SelectMany(mods => mods).CountBy(mod => mod).ToDictionary();
        return new ModSearchResult(
            pieces.Select(piece => CreatePiece(piece.Item, piece.Paths, evidence)).ToArray(),
            candidates.Where(candidate => candidate.IsUnreadable).Select(candidate => candidate.Folder).ToArray());
    }

    private static void AddTo(Dictionary<string, HashSet<ModInfo>> target, string path, ModInfo mod)
    {
        if (!target.TryGetValue(path, out var mods))
            target[path] = mods = [];
        mods.Add(mod);
    }

    /// <summary>
    /// Uses the names that are stored for exactly these files. Returns those that are only known for the same content, for
    /// example because a conversion moved the file, so that they are used if there is nothing better.
    /// </summary>
    private static Dictionary<string, HashSet<ModInfo>> ReadSavedMods(Evidence evidence,
        IReadOnlyDictionary<string, string> files, IReadOnlyList<SourceMod> sourceMods)
    {
        var byKey = new Dictionary<string, ModInfo>(StringComparer.OrdinalIgnoreCase);
        var byHash = new Dictionary<string, HashSet<ModInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sourceMods)
        {
            var mod = new ModInfo(source.Name, source.Author, source.Website);
            foreach (var key in source.Files)
            {
                byKey[key] = mod;
                AddTo(byHash, SourceModUtil.GetHash(key), mod);
            }
        }

        var guesses = new Dictionary<string, HashSet<ModInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in evidence.Uses.Keys)
        {
            if (byKey.TryGetValue(SourceModUtil.GetKey(files[path], path), out var mod))
            {
                evidence.Mods[path] = [mod];
                evidence.Saved.Add(path);
            }
            else if (byHash.TryGetValue(files[path], out var mods))
            {
                guesses[path] = mods;
            }
        }

        return guesses;
    }

    /// <summary> The same file says more than one that was saved again, and a stored name says more than both. </summary>
    private static void KeepBestMatches(Evidence evidence, Dictionary<string, HashSet<ModInfo>> guesses)
    {
        foreach (var (path, mods) in evidence.Mods)
            if (mods.Any(mod => !evidence.IsResaved(path, mod)))
                mods.RemoveWhere(mod => evidence.IsResaved(path, mod));

        foreach (var (path, stored) in guesses)
        {
            // If several names are stored for the content, the installed mods can tell which of them has it at this path.
            var installed = evidence.Mods.GetValueOrDefault(path, []).Where(stored.Contains).ToHashSet();
            evidence.Mods[path] = installed.Count > 0 ? installed : stored;
            evidence.Resaved.Remove(path);
            evidence.Saved.Add(path);
        }
    }

    /// <summary> A file that is used in several places is from the same mod everywhere. </summary>
    private static void UseSameFiles(Evidence evidence, IReadOnlyDictionary<string, string> files)
    {
        var modsByHash = new Dictionary<string, HashSet<ModInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, mods) in evidence.Mods)
            foreach (var mod in mods.Where(mod => !evidence.IsResaved(path, mod)))
                AddTo(modsByHash, files[path], mod);

        foreach (var path in evidence.Uses.Keys)
            if (!evidence.Mods.ContainsKey(path) && modsByHash.TryGetValue(files[path], out var mods))
                evidence.Mods[path] = mods;
    }

    /// <summary> Compares the files with those that the installed mods have for the same game paths. </summary>
    private static IReadOnlyList<Candidate> FindInstalledMods(IReadOnlyDictionary<string, string> files,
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
                    return InstalledMod.Read(directory) is { } mod ? Compare(mod, files, cancellation) : null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PluginLog.Verbose($"[Mods] Skipped the installed mod in '{directory}': {ex.Message}");
                    return new Candidate(Path.GetFileName(directory), null, new Dictionary<string, FileMatch>(),
                        new HashSet<string>(), true);
                }
                finally
                {
                    progress?.Invoke(Interlocked.Increment(ref done) / (float)directories.Length);
                }
            })
            .OfType<Candidate>().Where(candidate => candidate.IsUnreadable || candidate.Declared.Count > 0).ToArray();
    }

    private static Candidate Compare(InstalledMod mod, IReadOnlyDictionary<string, string> files, CancellationToken cancellation)
    {
        var matches = new Dictionary<string, FileMatch>(StringComparer.OrdinalIgnoreCase);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Options often use the same file for several paths.
        var comparisons = new Dictionary<(string, string), FileMatch>();
        var isUnreadable = false;
        foreach (var (gamePath, target) in mod.Containers.SelectMany(container => PmpExportPlan.GetPaths(container, "Files")))
        {
            if (!files.TryGetValue(gamePath, out var saved))
                continue;

            declared.Add(gamePath);
            if (matches.GetValueOrDefault(gamePath) == FileMatch.Same || mod.GetFilePath(target) is not { } path)
                continue;

            cancellation.ThrowIfCancellationRequested();
            if (!comparisons.TryGetValue((path, saved), out var match))
            {
                try
                {
                    match = ModFileComparer.Compare(path, saved);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    PluginLog.Verbose($"[Mods] Could not compare '{path}': {ex.Message}");
                    isUnreadable = true;
                }

                comparisons[(path, saved)] = match;
            }

            if (match > matches.GetValueOrDefault(gamePath))
                matches[gamePath] = match;
        }

        return new Candidate(Path.GetFileName(mod.Directory), mod.Info, matches, declared, isUnreadable);
    }

    private LookPiece CreatePiece(SnapshotChangedItem item, string[] paths, Evidence evidence)
    {
        // Clothes come with the skin that they show, which says nothing about where they are from.
        var own = FirstNotEmpty(paths.Where(path => (evidence.Uses[path] == 1 || IsModel(path)) && !BodyPathRegex().IsMatch(path)),
            paths.Where(path => !BodyPathRegex().IsMatch(path)), paths);
        // The model says the most. Textures are often replaced by yet another mod.
        var main = FirstNotEmpty(own.Where(IsModel), own);

        var mods = ChooseMods(paths, own, main, evidence);
        var foundCount = main.Count(evidence.Mods.ContainsKey);
        var isFound = main.Any(IsModel) ? foundCount > 0 : foundCount * 2 >= main.Length;
        return new LookPiece(item.Name, item.AdditionalData, paths.Length, isFound, mods,
            isFound ? null : FindOtherVersion(own, evidence));

        static bool IsModel(string path)
            => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);

        static string[] FirstNotEmpty(params IEnumerable<string>[] choices)
            => choices.Select(choice => choice.ToArray()).FirstOrDefault(choice => choice.Length > 0) ?? [];
    }

    /// <summary> Finds as few mods as possible that together have all files of a piece, starting with the one that says the most about it. </summary>
    private static List<PieceMod> ChooseMods(string[] paths, string[] own, string[] main, Evidence evidence)
    {
        var result = new List<PieceMod>();
        var remaining = paths.Where(evidence.Mods.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            // Many mods bring the files of others along, so the one that is used the most in the whole look goes first.
            var candidates = remaining.SelectMany(path => evidence.Mods[path]).Distinct()
                .OrderByDescending(mod => CountRemaining(main, mod)).ThenByDescending(mod => CountRemaining(own, mod))
                .ThenByDescending(mod => CountRemaining(paths, mod)).ThenByDescending(mod => evidence.Totals[mod])
                .ThenBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            var best = candidates[0];
            var found = remaining.Where(path => evidence.Has(path, best)).ToArray();
            var others = candidates.Skip(1).Where(mod => found.All(path => evidence.Has(path, mod))).ToArray();
            result.Add(new PieceMod(best, found.Length, found.Count(path => evidence.IsResaved(path, best)),
                found.All(evidence.Saved.Contains), !own.Any(path => evidence.Has(path, best)), others));
            remaining.ExceptWith(found);
        }

        return result;

        int CountRemaining(string[] from, ModInfo mod)
            => from.Count(path => remaining.Contains(path) && evidence.Has(path, mod));
    }

    /// <summary>
    /// Finds the only installed mod that uses the same made-up paths. Paths that look like those of the game are not made up
    /// by one creator alone, so a single one of them is not enough.
    /// </summary>
    private ModInfo? FindOtherVersion(string[] own, Evidence evidence)
    {
        const int enoughPaths = 2;
        return own.Where(path => !path.StartsWith("chara/dellow/", StringComparison.OrdinalIgnoreCase)
                                 && evidence.Declared.TryGetValue(path, out var mods) && mods.Count == 1 && !gameFileExists(path))
            .GroupBy(path => evidence.Declared[path].Single())
            .Select(mod => (Mod: mod.Key, Weight: mod.Sum(path => GamePathRegex().IsMatch(path) ? 1 : enoughPaths)))
            .Where(mod => mod.Weight >= enoughPaths).OrderByDescending(mod => mod.Weight)
            .Select(mod => mod.Mod).FirstOrDefault();
    }

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/body/", RegexOptions.IgnoreCase)]
    private static partial Regex BodyPathRegex();

    [GeneratedRegex(@"^(chara/(equipment|accessory|weapon|human|monster|demihuman|common|action|minion|xls)|vfx|sound|shader|bgcommon|bg|ui)/",
        RegexOptions.IgnoreCase)]
    private static partial Regex GamePathRegex();
}
