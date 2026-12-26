using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp;

namespace Dellow.Services.SnapshotManager;

/// <summary> A file on this computer that replaces one of the game. </summary>
/// <param name="GamePath"> What it replaces. </param>
/// <param name="Source"> Where it is from, to tell the user. </param>
/// <param name="Folder"> The snapshot or mod that has it. Files of the same one fit together. </param>
/// <param name="ModName"> The name of the installed mod, or null if it is from a snapshot. </param>
internal sealed record StoredFile(string GamePath, string Source, string Folder, string FilePath, string? ModName = null);

/// <summary>
/// Finds files in all snapshots and installed mods. Reading all of them takes a while, and they rarely change, so what was
/// found in each one is kept until then.
/// </summary>
/// <param name="gamePaths"> The files to find. </param>
/// <param name="marks"> Texts that are in the paths of all of these files. Whatever has none of them is not read in full. </param>
internal sealed class StoredFileSearch(Regex gamePaths, params string[] marks)
{
    private const int MaximumThreads = 4;
    // Photos of many looks ask for the same again and again, and there can be thousands of folders to check.
    private const long CheckIntervalMs = 60_000;

    private readonly ConcurrentDictionary<string, (DateTime Changed, StoredFile[] Files, long CheckedAt)> _known =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The files of the first snapshot come first, then those of the others, and then mods. </summary>
    /// <param name="firstSnapshot"> The path of the snapshot that this is for, or null for none. </param>
    public StoredFile[] Find(string? firstSnapshot, string workingDirectory, string modDirectory)
    {
        var snapshots = GetFolders(workingDirectory)
            .OrderByDescending(path => string.Equals(path, firstSnapshot, StringComparison.OrdinalIgnoreCase)).ToArray();
        // The look that this is for can have been saved just now.
        if (firstSnapshot != null && _known.TryGetValue(firstSnapshot, out var known))
            _known[firstSnapshot] = known with { CheckedAt = long.MinValue };
        return Find(snapshots, FindInSnapshot).Concat(Find(GetFolders(modDirectory), FindInMod))
            .DistinctBy(file => (file.GamePath.ToLowerInvariant(), file.FilePath.ToLowerInvariant())).ToArray();
    }

    private static string[] GetFolders(string directory)
        => Directory.Exists(directory) ? Directory.GetDirectories(directory) : [];

    private StoredFile[] Find(string[] folders, Func<string, IEnumerable<StoredFile>> find)
        => folders.AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads).SelectMany(folder =>
        {
            try
            {
                var now = Environment.TickCount64;
                if (_known.TryGetValue(folder, out var known) && now < known.CheckedAt + CheckIntervalMs)
                    return known.Files;

                var changed = Directory.EnumerateFiles(folder, "*.json").Select(File.GetLastWriteTimeUtc)
                    .DefaultIfEmpty().Max();
                if (known.Files != null && known.Changed == changed)
                {
                    _known[folder] = known with { CheckedAt = now };
                    return known.Files;
                }

                var files = find(folder).ToArray();
                _known[folder] = (changed, files, now);
                return files;
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"No files were found in '{folder}': {ex.Message}");
                return [];
            }
        }).ToArray();

    private IEnumerable<StoredFile> FindInSnapshot(string folder)
    {
        var paths = SnapshotPaths.From(folder);
        if (!File.Exists(paths.SnapshotFile) || File.ReadAllText(paths.SnapshotFile) is not { } text || !MayHaveFiles(text)
            || JsonConvert.DeserializeObject<SnapshotInfo>(text) is not { } info)
            yield break;

        // Everything that was ever saved, starting with the newest version.
        foreach (var (gamePath, hash) in new[] { info.FileReplacements }
                     .Concat((info.FileMaps ?? []).AsEnumerable().Reverse().Select(map => map.Changes))
                     .SelectMany(GamePathUtil.NormalizeFileMap))
            if (gamePaths.IsMatch(gamePath) && paths.FindAnyExistingHashedFilePath(hash) is { } file)
                yield return new StoredFile(gamePath, $"the look {Path.GetFileName(folder)}", folder, file);
    }

    private IEnumerable<StoredFile> FindInMod(string folder)
    {
        if (!Directory.EnumerateFiles(folder, "*.json").Any(file => MayHaveFiles(File.ReadAllText(file)))
            || InstalledMod.Read(folder) is not { } mod)
            yield break;

        foreach (var container in mod.Containers)
            foreach (var (gamePath, target) in PmpExportPlan.GetPaths(container, "Files"))
                if (gamePaths.IsMatch(gamePath) && mod.GetFilePath(target) is { } file && File.Exists(file))
                    yield return new StoredFile(gamePath, $"the mod {mod.Info.Name}", folder, file, mod.Info.Name);
    }

    private bool MayHaveFiles(string text)
        => Array.Exists(marks, mark => text.Contains(mark, StringComparison.OrdinalIgnoreCase));
}
