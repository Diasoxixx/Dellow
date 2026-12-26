using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

public sealed record RecycledSnapshot(string EntryPath, string SnapshotPath, DateTime DeletedUtc)
{
    public string Name => Path.GetFileName(SnapshotPath);
}

/// <summary>
/// Keeps deleted snapshots in a subfolder of the working directory until they expire. Every deletion gets its own
/// entry folder, named after the deletion time, that contains the untouched snapshot folder.
/// </summary>
public static class SnapshotRecycleBin
{
    public const int RetentionDays = 30;
    public const string DirectoryName = ".dellow_recycle_bin";
    // An empty file next to the look. Favorites go by name, and a new look can get the name of a deleted one.
    private const string FavoriteFileName = "favorite";
    private const string TimestampFormat = "yyyyMMdd'T'HHmmss'Z'";

    /// <returns> The new entry, to restore it if needed. </returns>
    public static RecycledSnapshot MoveToBin(string snapshotPath, DateTime nowUtc)
    {
        var workingDirectory = Path.GetDirectoryName(Path.GetFullPath(snapshotPath))!;
        var timestamp = nowUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        var entryPath = Path.Combine(workingDirectory, DirectoryName, $"{timestamp}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(entryPath);
        try
        {
            var recycledPath = Path.Combine(entryPath, Path.GetFileName(snapshotPath));
            Directory.Move(snapshotPath, recycledPath);
            return new RecycledSnapshot(entryPath, recycledPath, nowUtc);
        }
        catch
        {
            // Not recursive, so this can only ever remove the empty entry folder.
            Directory.Delete(entryPath);
            throw;
        }
    }

    public static void KeepFavorite(RecycledSnapshot entry)
        => File.WriteAllBytes(Path.Combine(entry.EntryPath, FavoriteFileName), []);

    /// <summary> Whether it was a favorite. Has to be asked before it is restored. </summary>
    public static bool IsFavorite(RecycledSnapshot entry)
        => File.Exists(Path.Combine(entry.EntryPath, FavoriteFileName));

    /// <summary> Lists all restorable snapshots, most recently deleted first. </summary>
    public static IReadOnlyList<RecycledSnapshot> List(string workingDirectory)
    {
        var result = new List<RecycledSnapshot>();
        foreach (var (entryPath, deletedUtc) in EnumerateEntries(workingDirectory))
        {
            var snapshotPath = Directory.EnumerateDirectories(entryPath)
                .FirstOrDefault(path => File.Exists(SnapshotPaths.From(path).SnapshotFile));
            if (snapshotPath != null)
                result.Add(new RecycledSnapshot(entryPath, snapshotPath, deletedUtc));
        }

        return result.OrderByDescending(entry => entry.DeletedUtc).ToArray();
    }

    /// <summary> Moves a snapshot back and returns its path, which gets a number if the name is taken. </summary>
    public static string Restore(string workingDirectory, RecycledSnapshot entry)
    {
        var targetPath = Path.Combine(workingDirectory, entry.Name);
        for (var number = 2; Directory.Exists(targetPath) || File.Exists(targetPath); number++)
            targetPath = Path.Combine(workingDirectory, $"{entry.Name} ({number})");

        Directory.Move(entry.SnapshotPath, targetPath);
        try
        {
            File.Delete(Path.Combine(entry.EntryPath, FavoriteFileName));
            if (!Directory.EnumerateFileSystemEntries(entry.EntryPath).Any())
                Directory.Delete(entry.EntryPath);
        }
        catch (Exception ex)
        {
            // The look is back. What is left is an entry without a look, which expires like the others.
            PluginLog.Warning($"Could not remove an empty entry of the recycle bin: {ex.Message}");
        }

        return targetPath;
    }

    public static void DeletePermanently(RecycledSnapshot entry)
        => AtomicFileUtil.DeleteDirectory(entry.EntryPath);

    /// <summary> Permanently deletes entries that are older than the retention time and returns their number. </summary>
    public static int DeleteExpired(string workingDirectory, DateTime nowUtc)
    {
        var deleted = 0;
        foreach (var (entryPath, deletedUtc) in EnumerateEntries(workingDirectory).ToArray())
        {
            if (nowUtc - deletedUtc < TimeSpan.FromDays(RetentionDays))
                continue;

            try
            {
                AtomicFileUtil.DeleteDirectory(entryPath);
                deleted++;
            }
            catch (Exception ex)
            {
                // It is tried again at the next start, and must not keep the others from being deleted.
                PluginLog.Warning($"Could not remove an expired snapshot from the recycle bin: {ex.Message}");
            }
        }

        return deleted;
    }

    private static IEnumerable<(string Path, DateTime DeletedUtc)> EnumerateEntries(string workingDirectory)
    {
        var binPath = Path.Combine(workingDirectory, DirectoryName);
        if (!Directory.Exists(binPath))
            yield break;

        foreach (var entryPath in Directory.EnumerateDirectories(binPath))
        {
            // Folders that were not created by the recycle bin are never listed or deleted.
            var parts = Path.GetFileName(entryPath).Split('-');
            if (parts.Length == 2
                && Guid.TryParseExact(parts[1], "N", out _)
                && DateTime.TryParseExact(parts[0], TimestampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deletedUtc))
                yield return (entryPath, deletedUtc);
        }
    }
}
