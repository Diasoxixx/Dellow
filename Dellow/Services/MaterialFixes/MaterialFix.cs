using Dellow.Common;

namespace Dellow.Services.MaterialFixes;

/// <summary> What was picked for a material that a snapshot does not have. </summary>
public sealed class MaterialFix
{
    /// <summary> The name of the material in the model. </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary> Where the replacement is from, for people. </summary>
    public string Source { get; set; } = string.Empty;

    /// <summary> The content hash for each game path: the material itself, and textures that the look did not have. </summary>
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Keeps the replacements in a file next to the look, with their files in the same place as the others. What was saved is never
/// changed, so all of it can be undone.
/// </summary>
public static class MaterialFixStore
{
    public static IReadOnlyList<MaterialFix> Read(SnapshotPaths paths)
    {
        try
        {
            return ReadOrThrow(paths);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"The replaced materials of '{Path.GetFileName(paths.RootPath)}' could not be read: {ex.Message}");
            return [];
        }
    }

    /// <summary> For whoever would delete something when there seem to be no replacements. </summary>
    public static IReadOnlyList<MaterialFix> ReadOrThrow(SnapshotPaths paths)
    {
        if (!File.Exists(paths.MaterialFixesFile))
            return [];

        var fixes = JsonConvert.DeserializeObject<List<MaterialFix>>(File.ReadAllText(paths.MaterialFixesFile))
                    ?? throw new JsonSerializationException("The file is empty.");
        return fixes.Where(fix => fix is { Name.Length: > 0, Files.Count: > 0 }).ToArray();
    }

    /// <summary> A damaged file is replaced, but one that is only in use keeps what it has. </summary>
    private static IReadOnlyList<MaterialFix> ReadToChange(SnapshotPaths paths)
    {
        try
        {
            return ReadOrThrow(paths);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary> Adds the replacements to the files of a look, but never instead of a file that is there. </summary>
    public static void Apply(SnapshotPaths paths, Dictionary<string, string> files, IReadOnlyDictionary<string, string> swaps)
    {
        foreach (var (path, hash) in Read(paths).SelectMany(fix => GamePathUtil.NormalizeFileMap(fix.Files)))
            if (!swaps.ContainsKey(path)
                && (!files.TryGetValue(path, out var known) || paths.FindAnyExistingHashedFilePath(known) == null))
                files[path] = hash;
    }

    /// <summary> Adds a replacement, or changes the one for the same material. </summary>
    /// <param name="contents"> The files of it that the snapshot may not have yet, by their game path. </param>
    public static void Save(SnapshotPaths paths, MaterialFix fix, IReadOnlyDictionary<string, byte[]> contents)
    {
        Directory.CreateDirectory(paths.FilesDirectory);
        foreach (var (path, content) in contents)
        {
            var hash = fix.Files[path];
            if (paths.FindAnyExistingHashedFilePath(hash) == null)
                WriteFile(paths.GetPreferredHashedFilePath(hash, path), content);
        }

        Write(paths, [.. ReadToChange(paths).Where(other => !IsSame(other, fix)), fix]);
    }

    /// <summary> The files stay, since others can use them. They go away with the next cleanup of the snapshot. </summary>
    public static void Remove(SnapshotPaths paths, MaterialFix fix)
        => Write(paths, [.. ReadToChange(paths).Where(other => !IsSame(other, fix))]);

    private static void Write(SnapshotPaths paths, IReadOnlyList<MaterialFix> fixes)
    {
        if (fixes.Count == 0)
            File.Delete(paths.MaterialFixesFile);
        else
            WriteFile(paths.MaterialFixesFile, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(fixes, Formatting.Indented)));
    }

    /// <summary> Never leaves a part of a file behind that looks like all of it. </summary>
    private static void WriteFile(string path, byte[] content)
    {
        var temporary = AtomicFileUtil.CreateTemporaryOutputPath(path);
        try
        {
            File.WriteAllBytes(temporary, content);
            AtomicFileUtil.Complete(temporary, path);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporary);
        }
    }

    /// <summary> The looks of a snapshot can have different gear with the same names. </summary>
    private static bool IsSame(MaterialFix fix, MaterialFix other)
        => string.Equals(fix.Name, other.Name, StringComparison.OrdinalIgnoreCase)
           && fix.Files.Keys.Any(path => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) && other.Files.ContainsKey(path));
}
