namespace Dellow.Features.Mods;

/// <summary> Keeps track of the mods that the files of a snapshot are from. </summary>
public static class SourceModUtil
{
    private const char Separator = ':';

    /// <summary> How a file is stored in <see cref="SourceMod.Files"/>. </summary>
    public static string GetKey(string hash, string gamePath)
        => $"{hash}{Separator}{gamePath}";

    public static string GetHash(string key)
        => key.Split(Separator, 2)[0];

    /// <summary> Stores the mods of all files that are in the mod folder of Penumbra. </summary>
    /// <param name="info"> The snapshot. </param>
    /// <param name="files"> The files of the look, as game path and hash. </param>
    /// <param name="sources"> Where each file was, by its game path. </param>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    public static void Remember(SnapshotInfo info, IReadOnlyDictionary<string, string> files,
        IEnumerable<KeyValuePair<string, string>> sources, string modDirectory)
    {
        if (!Directory.Exists(modDirectory))
            return;

        var keysByFolder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawGamePath, filePath) in sources)
        {
            var gamePath = GamePathUtil.Normalize(rawGamePath);
            if (!files.TryGetValue(gamePath, out var hash) || GetModFolder(modDirectory, filePath) is not { } folder)
                continue;

            if (!keysByFolder.TryGetValue(folder, out var keys))
                keysByFolder[folder] = keys = [];
            keys.Add(GetKey(hash, gamePath));
        }

        var found = new List<(ModInfo Mod, List<string> Keys)>();
        foreach (var (folder, keys) in keysByFolder)
        {
            try
            {
                if (InstalledMod.ReadInfo(Path.Combine(modDirectory, folder)) is { } modInfo)
                    found.Add((modInfo, keys));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not read the name of the mod in '{folder}': {ex.Message}");
            }
        }

        // The newest save knows best which mod a file is from. Without a new name, the old one stays.
        var replaced = found.SelectMany(mod => mod.Keys).SelectMany(key => new[] { key, GetHash(key) }).ToArray();
        foreach (var mod in info.SourceMods)
            mod.Files.ExceptWith(replaced);
        foreach (var (mod, keys) in found)
            Add(info.SourceMods, mod, keys);
        info.SourceMods.RemoveAll(mod => mod.Files.Count == 0);
    }

    /// <summary> Takes over what other snapshots know about the files with the given hashes. </summary>
    /// <param name="originals"> The files that changed ones were made from, which know the mod. </param>
    public static List<SourceMod> Collect(IEnumerable<string> hashes, IEnumerable<SnapshotInfo> sources,
        IReadOnlyDictionary<string, string> originals)
    {
        var used = hashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = originals.Where(item => used.Contains(item.Key)).ToLookup(item => item.Value, item => item.Key,
            StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceMod>();
        foreach (var mod in sources.SelectMany(source => source.SourceMods))
        {
            var files = mod.Files.Where(key => used.Contains(GetHash(key)))
                .Concat(mod.Files.SelectMany(key => changed[GetHash(key)])).Where(known.Add).ToArray();
            if (files.Length > 0)
                Add(result, new ModInfo(mod.Name, mod.Author, mod.Website), files);
        }

        return result;
    }

    private static void Add(List<SourceMod> mods, ModInfo info, IEnumerable<string> keys)
    {
        var target = mods.Find(mod => mod.Name == info.Name && mod.Author == info.Author);
        if (target == null)
            mods.Add(target = new SourceMod { Name = info.Name, Author = info.Author });

        target.Website = info.Website;
        target.Files.UnionWith(keys);
    }

    private static string? GetModFolder(string modDirectory, string filePath)
    {
        // Swaps are paths of the game.
        if (!Path.IsPathRooted(filePath))
            return null;

        var relative = Path.GetRelativePath(modDirectory, filePath);
        if (Path.IsPathRooted(relative))
            return null;

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length > 1 && parts[0] != ".." ? parts[0] : null;
    }
}
