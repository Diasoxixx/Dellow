using System.IO.Compression;
using System.Threading;
using Dellow.Common;
using Dellow.Services.BodySwap;
using Dellow.Services.LookTools;

namespace Dellow.Services.SnapshotManager;

/// <param name="DamagedNames"> The looks that the backup does not have completely. </param>
/// <param name="Favorites"> The looks with a heart among those that were restored. </param>
public sealed record SnapshotRestoreResult(int RestoredCount, IReadOnlyList<string> SkippedNames, IReadOnlyList<string> DamagedNames,
    IReadOnlyList<string> Favorites);

/// <summary>
/// Writes all snapshots to one zip file, with a folder per snapshot, and restores them from it.
/// </summary>
public static class SnapshotBackupService
{
    public const string AutomaticPrefix = "Dellow Auto Backup ";
    // Next to the folders of the looks. Older backups do not have it.
    private const string FavoritesFileName = "favorites.json";
    private const string ReshapedGearFileName = "reshaped-gear.json";
    private const string ChoicesFileName = "choices.json";
    private const string TimestampFormat = "yyyy-MM-dd HHmmss'Z'";
    private static readonly TimeSpan AutomaticInterval = TimeSpan.FromDays(7);

    /// <summary>
    /// Returns the number of snapshots in the backup. Changes are blocked for one snapshot at a time, so that saving
    /// never has to wait for the whole backup.
    /// </summary>
    /// <param name="names"> The ones to back up, or null for all. </param>
    /// <param name="favorites"> The names of the looks with a heart. </param>
    /// <param name="pictures"> The pictures for the skin that belong into the backup, if any. </param>
    /// <param name="choices"> What else belongs into the backup, if anything. </param>
    public static int Create(string workingDirectory, string outputPath, Func<IDisposable> blockChanges,
        Action<float>? progress = null, CancellationToken cancellation = default, IReadOnlySet<string>? names = null,
        IReadOnlyCollection<string>? favorites = null, KeptPictures? pictures = null, BackedUpChoices? choices = null)
    {
        var fullOutputPath = Path.GetFullPath(outputPath);
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(fullOutputPath);
        var snapshots = EnumerateSnapshots(workingDirectory).Where(path => names?.Contains(Path.GetFileName(path)) != false).ToList();
        if (snapshots.Count == 0)
            throw new InvalidOperationException("There are no snapshots to back up.");

        var totalBytes = Math.Max(1L, snapshots.Sum(GetSize));
        var writtenBytes = 0L;
        var count = 0;
        var savedFavorites = new List<string>();
        var reshaped = new Dictionary<string, IReadOnlyList<BodyTarget>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var archive = new ZipWriter(temporaryPath))
            {
                for (var i = 0; i < snapshots.Count; i++)
                {
                    var snapshot = snapshots[i];
                    using var block = blockChanges();
                    // It may have been deleted or renamed while the previous ones were written.
                    if (!Directory.Exists(snapshot))
                    {
                        if (names == null)
                            snapshots.AddRange(EnumerateSnapshots(workingDirectory)
                                .Except(snapshots, StringComparer.OrdinalIgnoreCase).ToArray());
                        continue;
                    }

                    foreach (var file in EnumerateFiles(snapshot))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var entryName = Path.GetRelativePath(workingDirectory, file.FullName).Replace('\\', '/');
                        archive.AddFile(file.FullName, entryName, CompressionLevel.Fastest);
                        // The files of a look are named after their hash.
                        if (Path.GetFileNameWithoutExtension(file.Name) is var hash && ReshapedGear.Find(hash) is { } bodies)
                            reshaped[hash] = bodies;
                        writtenBytes += file.Length;
                        progress?.Invoke(Math.Min(1f, writtenBytes / (float)totalBytes));
                    }

                    archive.Flush();
                    count++;
                    if (favorites?.Contains(Path.GetFileName(snapshot), StringComparer.OrdinalIgnoreCase) == true)
                        savedFavorites.Add(Path.GetFileName(snapshot));
                }

                if (savedFavorites.Count > 0)
                    archive.AddText(FavoritesFileName, JsonConvert.SerializeObject(savedFavorites));
                if (reshaped.Count > 0)
                    archive.AddText(ReshapedGearFileName, JsonConvert.SerializeObject(reshaped));
                if (choices is { IsEmpty: false })
                    archive.AddText(ChoicesFileName, JsonConvert.SerializeObject(choices));
                pictures?.WriteTo(archive);

                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryPath, fullOutputPath);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }

        return count;

        // Only for the progress, so it does not matter if the snapshot is changed, renamed or deleted meanwhile.
        long GetSize(string snapshot)
        {
            try
            {
                return EnumerateFiles(snapshot).Sum(file => file.Length);
            }
            catch (IOException)
            {
                return 0;
            }
        }

        // The backup may be saved inside a snapshot folder, but must not include itself.
        IEnumerable<FileInfo> EnumerateFiles(string snapshot)
            => new DirectoryInfo(snapshot).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file => !string.Equals(file.FullName, fullOutputPath, StringComparison.OrdinalIgnoreCase)
                               && !string.Equals(file.FullName, temporaryPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> The names and sizes of the looks that there are now. </summary>
    public static IReadOnlyList<(string Name, long Size)> ReadCurrent(string workingDirectory)
        => EnumerateSnapshots(workingDirectory).Order(StringComparer.OrdinalIgnoreCase)
            .Select(path => (Path.GetFileName(path), new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length)))
            .ToArray();

    /// <summary> The names and sizes of the looks in a backup. </summary>
    public static IReadOnlyList<(string Name, long Size)> Read(string backupPath)
    {
        using var archive = ZipFile.OpenRead(backupPath);
        return GetSnapshots(archive).Select(group => (group.Key, group.Sum(item => item.Entry.Length)))
            .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IGrouping<string, (ZipArchiveEntry Entry, string[] Parts)>[] GetSnapshots(ZipArchive archive)
    {
        var snapshots = archive.Entries
            .Select(entry => (Entry: entry, Parts: entry.FullName.Replace('\\', '/').Split('/')))
            .Where(item => item.Parts.Length > 1 && item.Entry.Name.Length > 0)
            .GroupBy(item => item.Parts[0], StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Any(item => item.Parts.Length == 2
                                              && string.Equals(item.Parts[1], Constants.SnapshotFileName,
                                                  StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (snapshots.Length == 0)
            throw new InvalidDataException("This file does not contain any looks.");
        return snapshots;
    }

    /// <summary> Adds the snapshots from a backup. Snapshots whose name already exists are left alone. </summary>
    /// <param name="names"> The ones to restore. </param>
    public static SnapshotRestoreResult Restore(string workingDirectory, string backupPath, IReadOnlySet<string> names,
        Func<IDisposable> blockChanges, Action<float>? progress = null, CancellationToken cancellation = default)
    {
        using var archive = ZipFile.OpenRead(backupPath);
        var snapshots = GetSnapshots(archive).Where(group => names.Contains(group.Key)).ToArray();
        foreach (var part in snapshots.SelectMany(group => group).SelectMany(item => item.Parts))
            if (part != PathSanitizer.SanitizeFileSystemName(part, string.Empty))
                throw new InvalidDataException($"The backup contains an invalid file name: '{part}'.");

        var skippedNames = snapshots.Select(group => group.Key).Where(Exists).ToList();
        var toRestore = snapshots.Where(group => !skippedNames.Contains(group.Key)).ToArray();
        var totalBytes = Math.Max(1L, toRestore.SelectMany(group => group).Sum(item => item.Entry.Length));
        var extractedBytes = 0L;
        var restoredNames = new List<string>();
        var damagedNames = new List<string>();

        var stagingPath = SnapshotStagingUtil.Create(workingDirectory);
        try
        {
            foreach (var group in toRestore)
                try
                {
                    foreach (var item in group)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        // The group key is used because the same folder may be written in different cases.
                        var targetPath = Path.Combine([stagingPath, group.Key, .. item.Parts.Skip(1)]);
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                        ArchiveUtil.ExtractEntry(item.Entry, targetPath);
                        extractedBytes += item.Entry.Length;
                        progress?.Invoke(Math.Min(1f, extractedBytes / (float)totalBytes));
                    }
                }
                catch (InvalidDataException ex)
                {
                    // The others can still be fine.
                    PluginLog.Warning($"'{group.Key}' is damaged in the backup: {ex.Message}");
                    damagedNames.Add(group.Key);
                }

            using var block = blockChanges();
            foreach (var group in toRestore.Where(group => !damagedNames.Contains(group.Key)))
            {
                // Extracting takes a while, so the name may have been taken in the meantime.
                if (Exists(group.Key))
                {
                    skippedNames.Add(group.Key);
                    continue;
                }

                Directory.Move(Path.Combine(stagingPath, group.Key), Path.Combine(workingDirectory, group.Key));
                restoredNames.Add(group.Key);
            }
        }
        finally
        {
            SnapshotStagingUtil.Delete(stagingPath);
        }

        if (restoredNames.Count > 0 && ReadExtra<Dictionary<string, BodyTarget[]>>(archive, ReshapedGearFileName) is { } reshaped)
            ReshapedGear.Remember(reshaped.Select(item => KeyValuePair.Create(item.Key, (IReadOnlyList<BodyTarget>)item.Value)));
        return new SnapshotRestoreResult(restoredNames.Count, skippedNames, damagedNames, ReadFavorites(archive).Intersect(restoredNames, StringComparer.OrdinalIgnoreCase).ToArray());

        bool Exists(string name)
            => Directory.Exists(Path.Combine(workingDirectory, name));
    }

    /// <summary> What the user made with the looks. Empty for older backups and the ones with only some looks. </summary>
    public static BackedUpChoices ReadChoices(string backupPath)
    {
        using var archive = ZipFile.OpenRead(backupPath);
        return ReadExtra<BackedUpChoices>(archive, ChoicesFileName) ?? new BackedUpChoices();
    }

    /// <summary> The looks are what counts, so a damaged list is only left out. </summary>
    private static string[] ReadFavorites(ZipArchive archive)
        => ReadExtra<string[]>(archive, FavoritesFileName) ?? [];

    private static T? ReadExtra<T>(ZipArchive archive, string name) where T : class
        => ArchiveUtil.FindEntry(archive, name) == null ? null : ArchiveUtil.ReadJsonEntry<T>(archive, name, PluginLog.Warning);

    public static bool IsAutomaticBackupDue(string workingDirectory, string backupDirectory, DateTime nowUtc)
        => EnumerateSnapshots(workingDirectory).Any()
           && !EnumerateAutomaticBackups(backupDirectory).Any(backup =>
               // One from the future was made with a wrong clock, and would stop all others until then.
               (nowUtc - backup.CreatedUtc).Duration() < AutomaticInterval);

    public static string GetAutomaticBackupPath(string backupDirectory, DateTime nowUtc)
        => Path.Combine(backupDirectory,
            $"{AutomaticPrefix}{nowUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture)}.zip");

    /// <summary> Deletes the oldest automatic backups. Backups that were made by hand are never touched. </summary>
    public static void DeleteOldAutomaticBackups(string backupDirectory, int copiesToKeep, DateTime nowUtc)
    {
        foreach (var (path, _) in EnumerateAutomaticBackups(backupDirectory)
                     .OrderByDescending(backup => backup.CreatedUtc)
                     .Skip(Math.Max(1, copiesToKeep))
                     .ToArray())
            Delete(path);

        // Unfinished files stay behind when the game closes during a backup.
        foreach (var path in Directory.GetFiles(backupDirectory, $".{AutomaticPrefix}*.tmp"))
            if (nowUtc - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1))
                Delete(path);
        return;

        // The new backup is finished at this point, so a file that is in use must not look like a failure of it.
        static void Delete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not delete an old backup: {ex.Message}");
            }
        }
    }

    private static IEnumerable<string> EnumerateSnapshots(string workingDirectory)
        => Directory.EnumerateDirectories(workingDirectory)
            .Where(path => File.Exists(SnapshotPaths.From(path).SnapshotFile));

    private static IEnumerable<(string Path, DateTime CreatedUtc)> EnumerateAutomaticBackups(string backupDirectory)
    {
        if (!Directory.Exists(backupDirectory))
            yield break;

        foreach (var path in Directory.EnumerateFiles(backupDirectory, AutomaticPrefix + "*.zip"))
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path)[AutomaticPrefix.Length..],
                    TimestampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var createdUtc))
                yield return (path, createdUtc);
    }
}
