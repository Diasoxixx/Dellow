using Dellow.Common;
using Dellow.Services.LookCards;
using Dellow.Services.MaterialFixes;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.Features.Pmp;

/// <summary>
/// Looks for other versions of the exported gear in all snapshots, and makes them available as options. Every save only has
/// the files that were in use, but someone may have used other options of the same mod in another one.
/// </summary>
public sealed class SavedVersionOptions(PmpExportPlan plan, IReadOnlyDictionary<EquipSlot, WornItem> worn)
{
    private const int MaximumVersionCount = 24;

    private sealed record Save(string Name, SnapshotPaths Paths, bool IsExported, Dictionary<string, string> Files);

    private sealed record Item(GearModel Gear, Dictionary<string, string> Files)
    {
        public readonly List<(string Name, Dictionary<string, string> Files)> Versions = [];
    }

    /// <summary> Adds the options and returns how many versions were found. </summary>
    /// <param name="snapshotPath"> The exported snapshot. </param>
    /// <param name="workingDirectory"> The folder with all snapshots. </param>
    public async Task<int> AddAsync(string snapshotPath, string workingDirectory)
    {
        var exportedPaths = SnapshotPaths.From(snapshotPath);
        var items = FindItems(plan.Files, exportedPaths.FilesDirectory);
        // Files that several items share cannot belong to the options of one of them.
        var shared = items.Values.SelectMany(files => files).GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = items.Values.SelectMany(files => files).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var claimed = plan.ClaimedPaths.Select(ParseItem).ToHashSet();
        shared.UnionWith(plan.ClaimedPaths);

        var exported = items.Where(item => !claimed.Contains(item.Key))
            .Select(item => new Item(item.Key, item.Value.Where(path => !shared.Contains(path))
                .ToDictionary(path => path, path => plan.Files[path], StringComparer.OrdinalIgnoreCase)))
            .Where(item => item.Files.Count > 0).ToArray();
        if (exported.Length == 0)
            return 0;

        var folders = Directory.Exists(workingDirectory)
            ? Directory.EnumerateDirectories(workingDirectory).Where(path => !IsSameFolder(path, snapshotPath)).Order()
            : Enumerable.Empty<string>();
        foreach (var folder in folders.Prepend(snapshotPath))
        {
            // Nothing more would be added.
            if (exported.All(item => item.Versions.Count >= MaximumVersionCount))
                break;

            try
            {
                foreach (var save in await ReadSavesAsync(folder, folder == snapshotPath).ConfigureAwait(false))
                    foreach (var item in exported)
                        FindVersion(item, save, shared, used);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[PMP] Skipped the saves of '{Path.GetFileName(folder)}': {ex.Message}");
            }
        }

        foreach (var item in exported.Where(item => item.Versions.Count > 0))
            AddGroup(item);
        return exported.Sum(item => item.Versions.Count);
    }

    private void FindVersion(Item item, Save save, HashSet<string> shared, HashSet<string> used)
    {
        if (item.Versions.Count >= MaximumVersionCount)
            return;

        // What someone chose not to export must not come back as an option.
        var ownPaths = save.Files.Keys.Where(path => ParseItem(path) == item.Gear && !plan.ExcludedPaths.Contains(path)).ToArray();
        if (ownPaths.Length == 0
            || (ownPaths.All(path => IsSame(item.Files, path, save.Files[path]))
                && item.Files.All(file => IsSame(save.Files, file.Key, file.Value))))
            return;

        // Another mod for the same item would not have any file in common.
        if (!save.IsExported && !item.Files.Any(file => IsSame(save.Files, file.Key, file.Value)))
            return;

        // Only what the item can use, since reading all models of all saves would take long.
        var candidates = save.Files.Where(file => item.Files.ContainsKey(file.Key)
                                                  || (!used.Contains(file.Key) && !IsCharacterFile(file.Key)
                                                                               && !plan.ExcludedPaths.Contains(file.Key)
                                                                               && (ParseItem(file.Key) is not { } gear
                                                                                   || gear == item.Gear)))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.OrdinalIgnoreCase);
        if (!FindItems(candidates, save.Paths.FilesDirectory).TryGetValue(item.Gear, out var paths))
            return;

        var files = paths.Where(path => !shared.Contains(path))
            .Where(path => File.Exists(save.Paths.ResolveHashedFilePath(candidates[path], path)))
            .ToDictionary(path => path, path => candidates[path], StringComparer.OrdinalIgnoreCase);
        var hasModel = files.Keys.Any(IsModel);
        if (files.Count == 0 || hasModel != item.Files.Keys.Any(IsModel) || IsSameVersion(files, item.Files))
            return;

        var filePaths = files.ToDictionary(file => file.Key, file => save.Paths.ResolveHashedFilePath(file.Value, file.Key),
            StringComparer.OrdinalIgnoreCase);
        if (item.Versions.All(version => !IsSameVersion(version.Files, filePaths, Path.GetFileNameWithoutExtension)))
            item.Versions.Add((save.Name, filePaths));
        return;

        static bool IsSame(Dictionary<string, string> files, string path, string hash)
            => files.TryGetValue(path, out var other) && string.Equals(other, hash, StringComparison.OrdinalIgnoreCase);
    }

    private void AddGroup(Item item)
    {
        var current = item.Files.ToDictionary(file => file.Key, file => plan.GetSnapshotFile(file.Value, file.Key),
            StringComparer.OrdinalIgnoreCase);
        var options = new JArray(CreateOption("Version 1 - as exported", current));
        // Without the name of the other character, since the mod may be shared.
        foreach (var (index, (name, files)) in item.Versions.Index())
            options.Add(CreateOption($"Version {index + 2} - {name}", files));

        // No version may show files of another one. What only another version uses can be in the look for something else,
        // such as the skin, so that stays without any option.
        foreach (var path in current.Keys)
            plan.Files.Remove(path);
        plan.ClaimedPaths.UnionWith(current.Keys.Concat(item.Versions.SelectMany(version => version.Files.Keys)));

        plan.Groups.Add(new JObject
        {
            ["Version"] = 0,
            ["Name"] = $"{item.Gear.GetName(worn)} - Saved Versions",
            ["Description"] = "Other versions of this item that Dellow found in your looks.",
            ["Priority"] = 0,
            ["Type"] = "Single",
            ["DefaultSettings"] = 0,
            ["Options"] = options
        });
        return;

        static JObject CreateOption(string name, Dictionary<string, string> files)
            => new()
            {
                ["Name"] = name,
                ["Description"] = string.Empty,
                ["Files"] = new JObject(files.Select(file => new JProperty(file.Key, file.Value))),
                ["FileSwaps"] = new JObject(),
                ["Manipulations"] = new JArray()
            };
    }

    // A pair of weapons shares its materials, so it only has versions as a whole.
    private static GearModel? ParseItem(string path)
        => GearModel.Parse(path)?.GetPartOwner();

    /// <summary>
    /// All items, with the files that belong to them and everything that these use. Clothes also show the skin, but its
    /// textures belong to the character, even if a body mod has them in a folder of its own.
    /// </summary>
    private static Dictionary<GearModel, HashSet<string>> FindItems(
        IReadOnlyDictionary<string, string> files, string filesDirectory)
    {
        var graph = PmpFileDependencyGraph.Build(files.Where(file => !IsCharacterFile(file.Key))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.OrdinalIgnoreCase), filesDirectory);
        return files.Keys.Select(path => (Path: path, Item: ParseItem(path)))
            .Where(file => file.Item != null).GroupBy(file => file.Item!.Value, file => file.Path)
            .ToDictionary(group => group.Key, group => graph.ExpandDependencies(group)
                .Where(path => files.ContainsKey(path) && !IsCharacterFile(path)).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private static async Task<List<Save>> ReadSavesAsync(string folder, bool isExported)
    {
        var paths = SnapshotPaths.From(folder);
        if (!File.Exists(paths.SnapshotFile)
            || await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false) is not { } info)
            return [];

        var history = File.Exists(paths.GlamourerHistoryFile)
            ? await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile).ConfigureAwait(false)
            : null;
        var result = new List<Save>();
        foreach (var map in (info.FileMaps ?? []).AsEnumerable().Reverse())
        {
            var description = history?.Entries.LastOrDefault(entry
                => string.Equals(entry.FileMapId, map.Id, StringComparison.OrdinalIgnoreCase))?.Description;
            if (!isExported || LookVersionNames.IsAutomatic(description))
                description = GetDateName(map.Timestamp);
            result.Add(new Save(description, paths, isExported, ReadFiles(paths, info, map.Id)));
        }

        if (result.Count == 0)
            result.Add(new Save(GetDateName(info.LastUpdate), paths, isExported, ReadFiles(paths, info, null)));
        return result;
    }

    /// <summary> The files of a save as they would be exported, so that it is not another version only because one was replaced. </summary>
    private static Dictionary<string, string> ReadFiles(SnapshotPaths paths, SnapshotInfo info, string? fileMapId)
    {
        var files = FileMapUtil.ResolveFileMap(info, fileMapId);
        var swaps = FileMapUtil.ResolveFileSwaps(info, fileMapId);
        foreach (var gamePath in swaps.Keys)
            files.Remove(gamePath);
        MaterialFixStore.Apply(paths, files, swaps);
        return files;
    }

    private static string GetDateName(string timestamp)
        => DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, out var date) ? $"saved {date:yyyy-MM-dd}" : "saved earlier";

    private static bool IsSameVersion(Dictionary<string, string> left, Dictionary<string, string> right,
        Func<string, string?>? getKey = null)
        => left.Count == right.Count && left.All(file => right.TryGetValue(file.Key, out var other)
                                                         && string.Equals(getKey?.Invoke(file.Value) ?? file.Value,
                                                             getKey?.Invoke(other) ?? other, StringComparison.OrdinalIgnoreCase));

    private static bool IsModel(string path)
        => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);

    private static bool IsCharacterFile(string path)
        => path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameFolder(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
}
