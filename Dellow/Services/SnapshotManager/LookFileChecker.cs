using System.Collections.Concurrent;
using System.IO.Compression;
using System.Threading;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp;

namespace Dellow.Services.SnapshotManager;

/// <param name="Hash"> What its content has to be, which is also its name in the look. </param>
/// <param name="GamePaths"> What it replaces in the game. </param>
/// <param name="IsDamaged"> Whether it is there, but with another content. </param>
/// <param name="IsInNewest"> Whether the newest version of the look needs it. </param>
public sealed record LookFileProblem(string Hash, IReadOnlyList<string> GamePaths, bool IsDamaged, bool IsInNewest);

/// <param name="Files"> The files that are missing or damaged. </param>
/// <param name="Error"> Why the look cannot be read at all, or null. </param>
public sealed record LookCheckEntry(string SnapshotPath, IReadOnlyList<LookFileProblem> Files, string? Error)
{
    public string Name
        => Path.GetFileName(SnapshotPath);
}

/// <param name="Entries"> Only the looks with problems. </param>
/// <param name="Unused"> The looks with files that no version needs anymore. </param>
public sealed record LookCheckResult(int LookCount, int FileCount, IReadOnlyList<LookCheckEntry> Entries, IReadOnlyList<UnusedLookFiles> Unused);

/// <param name="Size"> How many bytes the files have together. </param>
public sealed record UnusedLookFiles(string SnapshotPath, int Count, long Size);

/// <summary> The places that can have the files that a look has lost. </summary>
/// <param name="ModDirectory"> The folder of Penumbra, or an empty text. </param>
/// <param name="BackupDirectory"> The folder with backups. </param>
/// <param name="SyncFolders"> The folders of sync plugins, whose files have their hash as the name. </param>
public sealed record LookFileSources(string WorkingDirectory, string ModDirectory, string BackupDirectory,
    IReadOnlyList<string> SyncFolders);

/// <summary>
/// Finds files that looks have lost, for example because a disk failed or because they were not downloaded yet when the look was
/// saved. The name of a file is the hash of its content, so a copy from anywhere else is only used if it is exactly the same.
/// </summary>
public static class LookFileChecker
{
    // More at once would only be slower on a hard disk.
    private static readonly int ThreadCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary> Reads every file of every look. Nothing is changed. </summary>
    /// <param name="readUsedFiles"> Gets the paths in the game for each file that any version of a look needs. </param>
    public static LookCheckResult Check(string workingDirectory, Func<string, UsedLookFiles> readUsedFiles, Func<IDisposable> blockChanges,
        Action<float>? progress = null, CancellationToken cancellation = default)
    {
        var looks = Directory.EnumerateDirectories(workingDirectory).Where(path => File.Exists(SnapshotPaths.From(path).SnapshotFile))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var entries = new List<LookCheckEntry>();
        var unused = new List<UnusedLookFiles>();
        var fileCount = 0;
        for (var i = 0; i < looks.Length; ++i)
        {
            cancellation.ThrowIfCancellationRequested();
            var done = i;
            if (CheckLook(looks[i], readUsedFiles, blockChanges, ref fileCount, unused, part => progress?.Invoke((done + part) / looks.Length),
                    cancellation) is { } entry)
                entries.Add(entry);
        }

        return new LookCheckResult(looks.Length, fileCount, entries, unused);
    }

    private static LookCheckEntry? CheckLook(string look, Func<string, UsedLookFiles> readUsedFiles, Func<IDisposable> blockChanges,
        ref int fileCount, List<UnusedLookFiles> unused, Action<float> progress, CancellationToken cancellation)
    {
        // Saving only has to wait for one look at a time.
        using var block = blockChanges();
        // It may have been deleted or renamed while the ones before it were read.
        if (!Directory.Exists(look))
            return null;

        UsedLookFiles used;
        try
        {
            used = readUsedFiles(look);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Check] '{look}' could not be read: {ex.Message}");
            return new LookCheckEntry(look, [], "The list of its files is damaged.");
        }

        fileCount += used.GamePaths.Count;
        if (used.Unused.Count > 0)
            unused.Add(new UnusedLookFiles(look, used.Unused.Count, used.Unused.Sum(path => new FileInfo(path) is { Exists: true } file ? file.Length : 0)));
        var paths = SnapshotPaths.From(look);
        var problems = new ConcurrentBag<LookFileProblem>();
        var count = 0;
        Parallel.ForEach(used.GamePaths, new ParallelOptions { MaxDegreeOfParallelism = ThreadCount, CancellationToken = cancellation }, file =>
        {
            var (hash, gamePaths) = file;
            var path = paths.FindAnyExistingHashedFilePath(hash);
            if (path == null || !HasContent(path, hash))
                problems.Add(new LookFileProblem(hash, gamePaths, path != null, used.Newest.Contains(hash)));
            progress(Interlocked.Increment(ref count) / (float)used.GamePaths.Count);
        });
        return problems.IsEmpty
            ? null
            : new LookCheckEntry(look, problems.OrderBy(file => file.GamePaths[0], StringComparer.OrdinalIgnoreCase).ToArray(), null);
    }

    /// <summary> Looks for the same files everywhere else on this computer, and puts copies of them into the looks. </summary>
    /// <returns> What is still missing or damaged after that. </returns>
    public static LookCheckResult Repair(LookCheckResult check, LookFileSources sources, Func<IDisposable> blockChanges,
        Action<float>? progress = null, CancellationToken cancellation = default)
    {
        var wanted = check.Entries.SelectMany(entry => entry.Files).GroupBy(file => file.Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.SelectMany(file => file.GamePaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        // The quick places come first. Only what is not there has to be looked for in all mods.
        Search(FindInLooks(sources, wanted.Keys.ToArray()), 0f);
        Search(FindInSyncFolders(sources, wanted), 0.25f);
        SearchBackups(0.35f);
        Search(FindInMods(sources, wanted, cancellation), 0.6f);
        progress?.Invoke(1f);
        return check with
        {
            Entries = check.Entries.Select(entry => entry with { Files = entry.Files.Where(file => wanted.ContainsKey(file.Hash)).ToArray() })
                .Where(entry => entry.Files.Count > 0 || entry.Error != null).ToArray()
        };

        void Search(IEnumerable<(string Hash, string Path)> candidates, float done)
        {
            progress?.Invoke(done);
            if (wanted.Count == 0)
                return;

            foreach (var (hash, path) in candidates)
            {
                cancellation.ThrowIfCancellationRequested();
                if (wanted.ContainsKey(hash) && HasContent(path, hash))
                    Use(hash, target => AtomicFileUtil.CopyWritable(path, target));
            }
        }

        void SearchBackups(float done)
        {
            progress?.Invoke(done);
            if (!Directory.Exists(sources.BackupDirectory))
                return;

            foreach (var backup in new DirectoryInfo(sources.BackupDirectory).EnumerateFiles("*.zip").OrderByDescending(file => file.LastWriteTimeUtc)
                         .ToArray())
            {
                if (wanted.Count == 0)
                    return;

                try
                {
                    using var archive = ZipFile.OpenRead(backup.FullName);
                    foreach (var entry in archive.Entries)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var hash = entry.Name.Split('.')[0];
                        if (wanted.ContainsKey(hash))
                            Use(hash, target => entry.ExtractToFile(target));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PluginLog.Warning($"[Check] The backup '{backup.Name}' could not be read: {ex.Message}");
                }
            }
        }

        void Use(string hash, Action<string> write)
        {
            var isEverywhere = true;
            foreach (var entry in check.Entries)
                if (entry.Files.FirstOrDefault(file => file.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)) is { } file)
                    isEverywhere &= Replace(entry.SnapshotPath, hash, file.GamePaths[0], write, blockChanges);
            if (isEverywhere)
                wanted.Remove(hash);
        }
    }

    private static bool Replace(string look, string hash, string gamePath, Action<string> write, Func<IDisposable> blockChanges)
    {
        using var block = blockChanges();
        var paths = SnapshotPaths.From(look);
        // It may be gone or fixed already.
        if (!Directory.Exists(look))
            return false;

        var old = paths.FindAnyExistingHashedFilePath(hash);
        if (old != null && HasContent(old, hash))
            return true;

        var target = old ?? paths.GetPreferredHashedFilePath(hash, gamePath);
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(target);
        try
        {
            write(temporaryPath);
            if (!HasContent(temporaryPath, hash))
                return false;

            if (old != null)
                AtomicFileUtil.MakeWritable(old);
            AtomicFileUtil.Complete(temporaryPath, target);
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Check] '{target}' could not be repaired: {ex.Message}");
            return false;
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    private static IEnumerable<(string Hash, string Path)> FindInLooks(LookFileSources sources, string[] hashes)
    {
        var looks = Directory.EnumerateDirectories(sources.WorkingDirectory).Concat(SnapshotRecycleBin.List(sources.WorkingDirectory)
            .Select(entry => entry.SnapshotPath)).Select(path => SnapshotPaths.From(path)).Where(paths => Directory.Exists(paths.FilesDirectory));
        foreach (var paths in looks.ToArray())
            foreach (var hash in hashes)
                if (paths.FindAnyExistingHashedFilePath(hash) is { } path)
                    yield return (hash, path);
    }

    private static IEnumerable<(string Hash, string Path)> FindInSyncFolders(LookFileSources sources,
        IReadOnlyDictionary<string, string[]> wanted)
        => from folder in sources.SyncFolders.Where(Directory.Exists)
           from file in wanted.ToArray()
           from extension in file.Value.Select(Path.GetExtension).Distinct(StringComparer.OrdinalIgnoreCase)
           let path = Path.Combine(folder, file.Key + extension)
           where File.Exists(path)
           select (file.Key, path);

    /// <summary> Reads the files of mods that replace the same in the game. </summary>
    private static IEnumerable<(string Hash, string Path)> FindInMods(LookFileSources sources,
        IReadOnlyDictionary<string, string[]> wanted, CancellationToken cancellation)
    {
        if (wanted.Count == 0 || !Directory.Exists(sources.ModDirectory))
            return [];

        var gamePaths = wanted.Values.SelectMany(paths => paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.GetDirectories(sources.ModDirectory).AsParallel().WithDegreeOfParallelism(ThreadCount).WithCancellation(cancellation)
            .SelectMany(folder =>
            {
                try
                {
                    return InstalledMod.Read(folder) is { } mod
                        ? mod.Containers.SelectMany(container => PmpExportPlan.GetPaths(container, "Files"))
                            .Where(file => gamePaths.Contains(file.GamePath)).Select(file => mod.GetFilePath(file.Target))
                            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists)
                            .Select(path => (FileHashes.Get(path), path)).ToArray()
                        : [];
                }
                catch (Exception ex)
                {
                    PluginLog.Verbose($"[Check] The mod in '{folder}' could not be read: {ex.Message}");
                    return [];
                }
            }).ToArray();
    }

    internal static bool HasContent(string path, string hash)
    {
        try
        {
            return PluginUtil.GetFileHash(path).Equals(hash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"[Check] '{path}' could not be read: {ex.Message}");
            return false;
        }
    }
}

/// <param name="GamePaths"> The paths in the game by the hash of the file, for all versions together. </param>
/// <param name="Newest"> The hashes that the newest version needs. </param>
/// <param name="Unused"> The files in its folder that no version needs. </param>
public sealed record UsedLookFiles(IReadOnlyDictionary<string, IReadOnlyList<string>> GamePaths, IReadOnlySet<string> Newest,
    IReadOnlyList<string> Unused);
