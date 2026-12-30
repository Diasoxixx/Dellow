using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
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
    /// <summary> Replaces the missing files of a look. </summary>
    /// <param name="files"> The files of the look by game path. What is found gets into it. </param>
    /// <returns> How many files were replaced. </returns>
    public int AddMissingFiles(string snapshotPath, IDictionary<string, string> files)
    {
        try
        {
            var filesDirectory = SnapshotPaths.From(snapshotPath).FilesDirectory;
            var present = SnapshotBlobUtil.ResolveBlobPaths(filesDirectory, files.AsReadOnly());
            var missing = files.Where(file => !present.ContainsKey(file.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            if (missing.Count == 0)
                return 0;

            var count = missing.Count;
            FindSameFiles(snapshotPath, missing);
            if (missing.Count > 0)
                FindOtherFiles(snapshotPath, files, present.Keys, missing);
            PluginLog.Information($"[Complete] Found {count - missing.Count} of {count} missing files for '{Path.GetFileName(snapshotPath)}'.");
            return count - missing.Count;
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
    /// <returns> How many parts of the body were added. </returns>
    public async Task<int> AddBodyAsync(string snapshotPath, GlamourerHistoryEntry? version, IDictionary<string, string> files, MetaDictionary settings)
    {
        try
        {
            var (looks, shown) = await SnapshotModelReader.ReadLooksAsync(snapshotPath, version).ConfigureAwait(false);
            // Looks from before there were designs do not say what they wear.
            if (shown == null)
                return 0;

            var look = await SnapshotMixer.ReadLookAsync(snapshotPath, version ?? shown).ConfigureAwait(false);
            look = look with
            {
                Files = files.ToDictionary(StringComparer.OrdinalIgnoreCase),
                OtherFiles = files.Values.Distinct(StringComparer.OrdinalIgnoreCase).Select(hash => (Hash: hash, Path: FoundFiles.Find(hash)))
                    .Where(file => file.Path != null).ToDictionary(file => file.Hash, file => file.Path!, StringComparer.OrdinalIgnoreCase)
            };
            var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), changedItemService, look, looks, version ?? shown,
                new BodyLibrary(snapshotPath, getWorkingDirectory(), getModDirectory())).ConfigureAwait(false);
            var bodies = reader.GetBodiesWithoutGear(out _).Where(body => !files.ContainsKey(body.GamePath) && !look.Swaps.ContainsKey(body.GamePath)).ToArray();
            foreach (var body in bodies)
                files[body.GamePath] = FoundFiles.Add(body.Content, ".mdl");
            reader.AddBodySettings(settings, bodies);
            return bodies.Length;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Complete] The body under the gear could not be added: {ex}");
            return 0;
        }
    }

    /// <summary> The very same files can be in another look, or in the storage of a sync plugin. </summary>
    private void FindSameFiles(string snapshotPath, Dictionary<string, string> missing)
    {
        var folders = GetOtherLooks(snapshotPath);
        foreach (var group in missing.GroupBy(file => file.Value, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var gamePath = group.First().Key;
            var place = folders.Select(folder => SnapshotBlobUtil.GetPreferredBlobPath(folder, group.Key, gamePath)).FirstOrDefault(IsUsable)
                        ?? (findSyncedFile(group.Key) is { Length: > 0 } synced && IsUsable(synced) ? synced : null);
            if (place == null)
                continue;

            FoundFiles.Add(group.Key, place);
            foreach (var (path, _) in group)
                missing.Remove(path);
        }
    }

    /// <summary> Files for the same game paths, from a mod or look that has other files of this look, too. </summary>
    private void FindOtherFiles(string snapshotPath, IDictionary<string, string> files, IEnumerable<string> present, Dictionary<string, string> missing)
    {
        var game = GameRaceData.FromGame();
        var roots = missing.Keys.Select(GetRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var known = present.Where(path => roots.Contains(GetRoot(path), StringComparer.OrdinalIgnoreCase))
            .ToDictionary(path => path, path => files[path], StringComparer.OrdinalIgnoreCase);
        var wanted = missing.Keys.Concat(known.Keys).ToArray();
        var search = new StoredFileSearch(new Regex($"^({string.Join('|', wanted.Select(Regex.Escape))})$", RegexOptions.IgnoreCase), roots);
        var sources = search.Find(snapshotPath, getWorkingDirectory(), getModDirectory()).GroupBy(file => file.Folder, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Any(file => missing.ContainsKey(file.GamePath)))
            .Select(group => (Files: group.ToArray(), Same: group.Where(file => known.TryGetValue(file.GamePath, out var hash) && IsUsable(file.FilePath)
                                                                             && FileHashes.Get(file.FilePath).Equals(hash, StringComparison.OrdinalIgnoreCase))
                .Select(file => GetRoot(file.GamePath)).ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(source => source.Same.Count).ToArray();
        foreach (var gamePath in missing.Keys.ToArray())
        {
            // Other mods replace the same files of the game with something else. The own names of a mod are only in that mod.
            var isOfGame = game.FileExists(gamePath);
            var found = sources.Where(source => !isOfGame || source.Same.Contains(GetRoot(gamePath)))
                .SelectMany(source => source.Files)
                .FirstOrDefault(file => file.GamePath.Equals(gamePath, StringComparison.OrdinalIgnoreCase) && IsUsable(file.FilePath));
            if (found == null)
                continue;

            var hash = FileHashes.Get(found.FilePath);
            FoundFiles.Add(hash, found.FilePath);
            files[gamePath] = hash;
            missing.Remove(gamePath);
            PluginLog.Debug($"[Complete] '{gamePath}' is from {found.Source}.");
        }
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

    [GeneratedRegex(@"^chara/(equipment/e\d{4}/|accessory/a\d{4}/|weapon/w\d{4}/|human/c\d{4}/obj/[a-z]+/[a-z]\d{4}/)", RegexOptions.IgnoreCase)]
    private static partial Regex RootRegex();
}
