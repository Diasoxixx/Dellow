using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.LookTools;

/// <summary>
/// Finds something for what a look lacks: files that were never downloaded or are gone, and the skin under gear. Mods for shoes
/// often leave out the feet, and a look only has what was visible, so nothing would be there without the shoes.
/// </summary>
/// <param name="getWorkingDirectory"> The folder with all looks. </param>
/// <param name="getModDirectory"> The folder with all mods. </param>
/// <param name="findSyncedFile"> Finds a file by its hash in the storage of sync plugins. </param>
public sealed partial class LookCompleter(ISnapshotChangedItemService changedItemService, Func<string> getWorkingDirectory, Func<string> getModDirectory,
    Func<string, string?> findSyncedFile)
{
    /// <summary> The one of the plugin, for what creates new looks. Null in tests of single parts. </summary>
    public static LookCompleter? Shared { get; set; }

    // Most of what is missing stays missing, and every load of such a look in the game would read all installed mods again.
    private const long SearchIntervalMs = 10 * 60_000;
    private const int MaximumKept = 200;
    private const int FilesAtOnce = 32;

    /// <param name="Files"> What was found, as game path and hash. </param>
    private sealed record Search(long Time, Dictionary<string, string> Files);

    private readonly ConcurrentDictionary<string, Search> _searches = new();

    /// <summary> Replaces the missing files of a look. </summary>
    /// <param name="files"> The files of the look by game path. What is found gets into it. </param>
    /// <param name="swaps"> The game paths that show another file of the game. </param>
    /// <param name="isWhole"> Whether these are all files of the look, and not only some that were picked. </param>
    /// <returns> How many files were replaced. </returns>
    public int AddMissingFiles(string snapshotPath, IDictionary<string, string> files, IReadOnlyCollection<string> swaps, bool isWhole = true)
    {
        try
        {
            var filesDirectory = SnapshotPaths.From(snapshotPath).FilesDirectory;
            var present = SnapshotBlobUtil.ResolveBlobPaths(filesDirectory, files.AsReadOnly());
            var missing = files.Where(file => !present.ContainsKey(file.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            var substitutes = new SubstituteFiles(GameRaceData.FromGame(), files, present, swaps);
            if (missing.Count == 0)
            {
                if (isWhole)
                    substitutes.AddTextures([], true);
                return 0;
            }

            var count = missing.Count;
            var wanted = missing.Keys.ToArray();
            Find(snapshotPath, files, present, missing);
            foreach (var path in files.Keys.Where(path => !present.ContainsKey(path) && !missing.ContainsKey(path)))
                if (FoundFiles.Find(files[path]) is { } found)
                    present[path] = found;

            var rest = missing.Keys.ToList();
            substitutes.AddMaterials(rest);
            // A model of another mod can need materials that this look never had.
            substitutes.AddMaterials(substitutes.FindNeededMaterials(wanted.Where(path => !missing.ContainsKey(path))));
            substitutes.AddTextures(rest, isWhole);
            PluginLog.Information($"[Complete] Found {count - rest.Count} of {count} missing files for '{Path.GetFileName(snapshotPath)}'.");
            return count - rest.Count;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Complete] The missing files could not be replaced: {ex}");
            return 0;
        }
    }

    /// <summary> Adds the body under the gear, in the kind and shape that the look has. </summary>
    /// <param name="version"> The version of the look, or null for the newest one. </param>
    /// <param name="files"> The files of the look by game path, which get the models. </param>
    /// <param name="settings"> The settings of the look, which get what the models need. </param>
    /// <param name="excluded"> The game paths of the look that someone chose to leave out. The body under left out gear stays out, too. </param>
    /// <param name="isShared"> Whether other mods have to be able to replace the body, see <see cref="SnapshotModelReader.Share"/>. </param>
    /// <returns> The parts of the body that were added. </returns>
    public async Task<IReadOnlyList<EquipSlot>> AddBodyAsync(string snapshotPath, GlamourerHistoryEntry? version, IDictionary<string, string> files, MetaDictionary settings,
        IReadOnlySet<string>? excluded = null, bool isShared = false)
    {
        try
        {
            var (looks, shown) = await SnapshotModelReader.ReadLooksAsync(snapshotPath, version).ConfigureAwait(false);
            // Looks from before there were designs do not say what they wear.
            if (shown == null)
                return [];

            var look = await SnapshotMixer.ReadLookAsync(snapshotPath, version ?? shown).ConfigureAwait(false);
            var isExcluded = excluded == null ? (Func<string, bool>)(_ => false) : excluded.Contains;
            var lost = look.Files.Keys.Where(path => !files.ContainsKey(path) && !isExcluded(path)).Select(GearModel.Parse).OfType<GearModel>()
                .Where(gear => !gear.IsWeapon && gear.Id.Id == 0).Select(gear => gear.Slot).ToHashSet();
            var slots = GetSlotsWithBody(files.Keys.Concat(look.Swaps.Keys.Where(path => !isExcluded(path))), excluded ?? new HashSet<string>());
            if (slots.Count == 0)
                return [];

            // The gear that was left out still says what kind of body the character has.
            var all = files.ToDictionary(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, hash) in look.Files.Where(file => isExcluded(file.Key)))
                all.TryAdd(path, hash);
            look = look with { Files = all };
            var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), changedItemService, look, looks, version ?? shown,
                new BodyLibrary(snapshotPath, getWorkingDirectory(), getModDirectory())).ConfigureAwait(false);
            reader.LostBodies = lost;
            var bodies = reader.GetBodiesWithoutGear(out _).Where(body => slots.Contains(body.Slot) && !all.ContainsKey(body.GamePath)
                                                                        && !look.Swaps.ContainsKey(body.GamePath)
                                                                        && reader.HasSkinMaterials(body, isExcluded))
                .Select(body => isShared ? reader.Share(body) : body).ToArray();
            foreach (var body in bodies)
                files[body.GamePath] = FoundFiles.Add(body.Content, ".mdl");
            reader.AddBodySettings(settings, bodies, isExcluded);
            return [.. bodies.Select(body => body.Slot)];
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Complete] The body under the gear could not be added: {ex}");
            return [];
        }
    }

    /// <summary> Where an export needs the body. With some gear left out, that is only below the rest of it. </summary>
    private static IReadOnlySet<EquipSlot> GetSlotsWithBody(IEnumerable<string> gamePaths, IReadOnlySet<string> excluded)
    {
        var leftOut = GetSlots(excluded);
        if (leftOut.Count == 0)
            return new HashSet<EquipSlot> { EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet };

        var slots = GetSlots(gamePaths);
        // Dresses are worn instead of trousers.
        if (slots.Contains(EquipSlot.Body) && !leftOut.Contains(EquipSlot.Legs))
            slots.Add(EquipSlot.Legs);
        return slots;

        static HashSet<EquipSlot> GetSlots(IEnumerable<string> paths)
            // Gear can use the materials of another piece.
            => paths.Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)).Select(GearModel.Parse).OfType<GearModel>()
                .Where(gear => !gear.IsWeapon && gear.Slot is EquipSlot.Body or EquipSlot.Hands or EquipSlot.Legs or EquipSlot.Feet)
                .Select(gear => gear.Slot).ToHashSet();
    }

    private void Find(string snapshotPath, IDictionary<string, string> files, IReadOnlyDictionary<string, string> present, Dictionary<string, string> missing)
    {
        var key = GetSearchKey(snapshotPath, files, missing.Keys);
        // Files of mods can be gone or changed by now.
        if (_searches.TryGetValue(key, out var known) && Environment.TickCount64 - known.Time < SearchIntervalMs
            && known.Files.Values.All(hash => FoundFiles.Find(hash) != null))
        {
            foreach (var (path, hash) in known.Files)
            {
                files[path] = hash;
                missing.Remove(path);
            }

            return;
        }

        var wanted = missing.Keys.ToArray();
        FindSameFiles(snapshotPath, missing);
        if (missing.Count > 0)
            FindOtherFiles(snapshotPath, files, present, missing);
        if (missing.Keys.Any(IsSkin))
            FindSkinOfOtherRaces(snapshotPath, files, present, missing);
        if (_searches.Count >= MaximumKept)
            _searches.Clear();
        _searches[key] = new Search(Environment.TickCount64,
            wanted.Where(path => !missing.ContainsKey(path)).ToDictionary(path => path, path => files[path], StringComparer.OrdinalIgnoreCase));
    }

    /// <summary> Is another one if the look changes, or if there is another mod or look by now. </summary>
    private string GetSearchKey(string snapshotPath, IDictionary<string, string> files, IEnumerable<string> missing)
    {
        var text = new StringBuilder().AppendLine(snapshotPath);
        foreach (var folder in new[] { getWorkingDirectory(), getModDirectory() })
            text.AppendLine(folder).AppendLine(folder.Length > 0 ? $"{Directory.GetLastWriteTimeUtc(folder).Ticks}" : string.Empty);
        foreach (var (path, hash) in files)
            text.Append(path).Append('|').AppendLine(hash);
        return PluginUtil.GetFileHash(Encoding.UTF8.GetBytes(text.AppendJoin('\n', missing).ToString()));
    }

    /// <summary> The very same files can be in another look, or in the storage of a sync plugin. </summary>
    private void FindSameFiles(string snapshotPath, Dictionary<string, string> missing)
    {
        var folders = GetOtherLooks(snapshotPath);
        // Every save reads the hashes of the mods that are on, so the file of a mod is often known.
        var known = FileHashes.Find(missing.Values);
        foreach (var group in missing.GroupBy(file => file.Value, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var gamePath = group.First().Key;
            var place = folders.Select(folder => SnapshotBlobUtil.GetPreferredBlobPath(folder, group.Key, gamePath)).FirstOrDefault(IsUsable)
                        ?? (findSyncedFile(group.Key) is { Length: > 0 } synced && IsUsable(synced) ? synced : null)
                        ?? (known.GetValueOrDefault(group.Key) is { } path && IsUsable(path) ? path : null);
            if (place == null)
                continue;

            FoundFiles.Add(group.Key, place);
            foreach (var (gamePathOfFile, _) in group)
                missing.Remove(gamePathOfFile);
        }
    }

    /// <summary> Files for the same game paths, from a mod or look that has other files of this look, too. </summary>
    private void FindOtherFiles(string snapshotPath, IDictionary<string, string> files, IReadOnlyDictionary<string, string> present,
        Dictionary<string, string> missing)
    {
        var game = GameRaceData.FromGame();
        var roots = missing.Keys.Select(GetRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var known = present.Keys.Where(path => roots.Contains(GetRoot(path), StringComparer.OrdinalIgnoreCase))
            .ToDictionary(path => path, path => (Hash: files[path], new FileInfo(present[path]).Length), StringComparer.OrdinalIgnoreCase);
        var wanted = missing.Keys.Concat(known.Keys).ToArray();
        var search = new StoredFileSearch(new Regex($"^({string.Join('|', wanted.Select(Regex.Escape))})$", RegexOptions.IgnoreCase), roots);
        var sources = search.Find(snapshotPath, getWorkingDirectory(), getModDirectory()).GroupBy(file => file.Folder, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Any(file => missing.ContainsKey(file.GamePath)))
            .Select(group => (Files: group.ToArray(), Same: group.Where(file => known.TryGetValue(file.GamePath, out var own)
                                                                             // Files can be large, and those of another size need not be read.
                                                                             && new FileInfo(file.FilePath) is { Exists: true, Length: > 0 } info && info.Length == own.Length
                                                                             && FileHashes.Get(file.FilePath).Equals(own.Hash, StringComparison.OrdinalIgnoreCase))
                .Select(file => GetRoot(file.GamePath)).ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(source => source.Same.Count).ToArray();
        foreach (var gamePath in missing.Keys.ToArray())
        {
            // Other mods replace the same files of the game with something else. The own names of a mod are only in that mod.
            var isOfGame = game.FileExists(gamePath) || GameNameRegex().IsMatch(Path.GetFileName(gamePath));
            var found = sources.Where(source => !isOfGame || source.Same.Contains(GetRoot(gamePath)))
                .SelectMany(source => source.Files)
                .FirstOrDefault(file => file.GamePath.Equals(gamePath, StringComparison.OrdinalIgnoreCase) && IsUsable(file.FilePath))
                // The very same file, such as the body of a mod that has nothing else of this look.
                ?? FindSameFile(sources.SelectMany(source => source.Files).Where(file => file.GamePath.Equals(gamePath, StringComparison.OrdinalIgnoreCase)
                    && IsUsable(file.FilePath)), missing[gamePath]);
            if (found == null)
                continue;

            var hash = FileHashes.Get(found.FilePath);
            FoundFiles.Add(hash, found.FilePath);
            files[gamePath] = hash;
            missing.Remove(gamePath);
            PluginLog.Debug($"[Complete] '{gamePath}' is from {found.Source}.");
        }
    }

    /// <summary> Body mods have the same skin, nails and hair for several races, but not always for the one that the look was saved with. </summary>
    private void FindSkinOfOtherRaces(string snapshotPath, IDictionary<string, string> files, IReadOnlyDictionary<string, string> present,
        Dictionary<string, string> missing)
    {
        var own = present.Where(file => IsSkin(file.Key)).DistinctBy(file => files[file.Key], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(file => files[file.Key], file => new FileInfo(file.Value).Length, StringComparer.OrdinalIgnoreCase);
        if (own.Count == 0)
            return;

        // Only a mod that has another skin material of this look is the right one, since all mods use the same names.
        var sources = new StoredFileSearch(SkinRegex(), "/obj/body/b").Find(snapshotPath, getWorkingDirectory(), getModDirectory())
            .Where(file => IsUsable(file.FilePath)).GroupBy(file => file.Folder, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Any(file => own.ContainsValue(new FileInfo(file.FilePath).Length) && own.ContainsKey(FileHashes.Get(file.FilePath))))
            .Select(group => group.ToArray()).ToArray();
        foreach (var gamePath in missing.Keys.Where(IsSkin).ToArray())
        {
            var kind = GetKind(gamePath);
            if (sources.SelectMany(source => source).FirstOrDefault(file => GetKind(file.GamePath).Equals(kind, StringComparison.OrdinalIgnoreCase)) is not { } found)
                continue;

            var hash = FileHashes.Get(found.FilePath);
            FoundFiles.Add(hash, found.FilePath);
            files[gamePath] = hash;
            missing.Remove(gamePath);
            PluginLog.Debug($"[Complete] '{gamePath}' is '{found.GamePath}' from {found.Source}.");
        }

        static string GetKind(string path)
            => SkinRegex().Match(path).Groups["kind"].Value;
    }

    private static bool IsSkin(string gamePath)
        => SkinRegex().IsMatch(gamePath);

    /// <summary> Reads several files at the same time, and remembers their hashes also after a restart. </summary>
    private static StoredFile? FindSameFile(IEnumerable<StoredFile> files, string hash)
    {
        foreach (var some in files.Chunk(FilesAtOnce))
        {
            var hashes = FileHashes.Get(some.Select(file => file.FilePath));
            if (Array.Find(some, file => hash.Equals(hashes.GetValueOrDefault(file.FilePath), StringComparison.OrdinalIgnoreCase)) is { } found)
                return found;
        }

        return null;
    }

    private string[] GetOtherLooks(string snapshotPath)
    {
        var directory = getWorkingDirectory();
        return Directory.Exists(directory)
            ? Directory.EnumerateDirectories(directory).Where(folder => !folder.Equals(snapshotPath, StringComparison.OrdinalIgnoreCase))
                .Select(folder => SnapshotPaths.From(folder).FilesDirectory).Where(Directory.Exists).ToArray()
            : [];
    }

    private static bool IsUsable(string path)
        => new FileInfo(path) is { Exists: true, Length: > 0 };

    /// <summary> The folder of the item, hairstyle and the like that a file belongs to. </summary>
    internal static string GetRoot(string gamePath)
        => RootRegex().Match(gamePath) is { Success: true } match ? match.Value : gamePath[..(gamePath.LastIndexOf('/') + 1)];

    // Also for races and versions that the game has no file for, since mods add those to the items of the game. The skin of the
    // game is always the first one, and the others are for the bodies of mods.
    [GeneratedRegex(@"^(?!mt_c\d{4}b\d{4}_(?!a\.))(mt_|v\d{2}_|--|skl_|phy_)*[cw]\d{4}[a-z]\d{4}(_[a-z]{1,3}\d?|_base|_norm|_mask)*\.[a-z]+$", RegexOptions.IgnoreCase)]
    private static partial Regex GameNameRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/body/b\d{4}/material/(v\d{4}/)?mt_c\d{4}b\d{4}_(?<kind>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinRegex();

    [GeneratedRegex(@"^chara/(equipment/e\d{4}/|accessory/a\d{4}/|weapon/w\d{4}/|human/c\d{4}/obj/[a-z]+/[a-z]\d{4}/)", RegexOptions.IgnoreCase)]
    private static partial Regex RootRegex();
}
