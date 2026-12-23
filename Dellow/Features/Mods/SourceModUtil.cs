namespace Dellow.Features.Mods;

/// <summary> Keeps track of the mods that the files of a snapshot are from. </summary>
public static class SourceModUtil
{
    /// <summary> Stores the mods of all files that are in the mod folder of Penumbra. </summary>
    /// <param name="info"> The snapshot. </param>
    /// <param name="files"> Where each file is from, by its hash. </param>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    public static void Remember(SnapshotInfo info, IEnumerable<KeyValuePair<string, string>> files, string modDirectory)
    {
        if (!Directory.Exists(modDirectory))
            return;

        foreach (var mod in files.Select(file => (Hash: file.Key, Folder: GetModFolder(modDirectory, file.Value)))
                     .Where(file => file.Folder != null).GroupBy(file => file.Folder!, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (InstalledMod.ReadInfo(Path.Combine(modDirectory, mod.Key)) is { } modInfo)
                    Add(info.SourceMods, modInfo, mod.Select(file => file.Hash));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not read the name of the mod in '{mod.Key}': {ex.Message}");
            }
        }
    }

    /// <summary> Takes over what other snapshots know about the given files. </summary>
    public static List<SourceMod> Collect(IEnumerable<string> hashes, IEnumerable<SnapshotInfo> sources)
    {
        var remaining = hashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceMod>();
        foreach (var mod in sources.SelectMany(source => source.SourceMods))
        {
            var files = mod.Files.Where(remaining.Remove).ToArray();
            if (files.Length > 0)
                Add(result, new ModInfo(mod.Name, mod.Author, mod.Website), files);
        }

        return result;
    }

    private static void Add(List<SourceMod> mods, ModInfo info, IEnumerable<string> hashes)
    {
        var target = mods.Find(mod => mod.Name == info.Name && mod.Author == info.Author);
        if (target == null)
            mods.Add(target = new SourceMod { Name = info.Name, Author = info.Author });

        target.Website = info.Website;
        foreach (var hash in hashes)
        {
            // The newest save knows best which mod a file is from.
            foreach (var other in mods)
                other.Files.Remove(hash);
            target.Files.Add(hash);
        }

        mods.RemoveAll(mod => mod.Files.Count == 0);
    }

    private static string? GetModFolder(string modDirectory, string filePath)
    {
        var relative = Path.GetRelativePath(modDirectory, filePath);
        if (Path.IsPathRooted(relative))
            return null;

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length > 1 && parts[0] != ".." ? parts[0] : null;
    }
}
