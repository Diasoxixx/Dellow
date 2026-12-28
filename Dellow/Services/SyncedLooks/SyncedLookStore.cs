using System.IO.Compression;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.Services.SyncedLooks;

/// <summary> The lists of what synced players wore, with a small folder for each look. Can be used from any thread. </summary>
public sealed class SyncedLookStore(string rootPath)
{
    private const string LookFileName = "look.json.gz";
    // Two looks of the same person will not have the same start of a hash.
    private const int FolderNameLength = 20;
    private const int BackupsToKeep = 3;

    private readonly object _lock = new();
    private volatile SyncedLookEntry[] _entries = [];

    /// <summary> The looks that were worn last come first. Replaced by another list when something changes. </summary>
    public IReadOnlyList<SyncedLookEntry> Entries
        => _entries;

    /// <summary> Reads the folder again. </summary>
    public void Load()
    {
        lock (_lock)
        {
            var looks = new List<(SyncedLookEntry Entry, string Folder)>();
            if (Directory.Exists(rootPath))
                foreach (var person in Directory.EnumerateDirectories(rootPath))
                foreach (var folder in GetFolders(person))
                    try
                    {
                        if (File.Exists(Path.Combine(folder, LookFileName)))
                        {
                            var look = ReadCore(folder);
                            looks.Add((CreateEntry(folder, look), GetFolder(look)));
                        }
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Warning($"Could not read the remembered look in '{folder}': {ex.Message}");
                    }

            SetEntries(looks.Select(look => look.Entry));
            MergeSameLooks(looks);
        }

        // A folder that cannot be opened must not hide the looks of everyone else.
        static string[] GetFolders(string person)
        {
            try
            {
                return Directory.GetDirectories(person);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not read the remembered looks in '{person}': {ex.Message}");
                return [];
            }
        }
    }

    /// <summary>
    /// Versions before 0.53.2 took other weapons or a moved visor for another look. Puts such looks together, and gives the
    /// others the folder that they have now.
    /// </summary>
    /// <param name="looks"> All looks with the folder that they should have. </param>
    private void MergeSameLooks(IReadOnlyCollection<(SyncedLookEntry Entry, string Folder)> looks)
    {
        var groups = looks.GroupBy(item => item.Folder, StringComparer.OrdinalIgnoreCase).ToArray();
        // Putting looks together cannot be undone, so this must not happen without a copy.
        if (groups.Any(group => group.Count() > 1) && !TryBackUp())
            return;

        foreach (var group in groups)
        {
            var entries = group.Select(item => item.Entry).OrderBy(entry => entry.LastSeenUtc).ToArray();
            if (entries.Length == 1 && IsIn(entries[0], group.Key))
                continue;

            try
            {
                Merge(entries, group.Key);
            }
            catch (Exception ex)
            {
                // Nothing is lost, the old ones are only removed at the end.
                PluginLog.Warning($"Could not put the remembered looks in '{group.Key}' together: {ex.Message}");
            }
        }
    }

    /// <summary> Writes all remembered looks to a zip file next to their folder. They only have lists and small pictures. </summary>
    private bool TryBackUp()
    {
        var prefix = $"{Path.GetFullPath(rootPath)} before merging ";
        var file = $"{prefix}{DateTime.UtcNow.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture)}.zip";
        string? temporaryPath = null;
        try
        {
            temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(file);
            ZipFile.CreateFromDirectory(rootPath, temporaryPath, CompressionLevel.Fastest, false);
            AtomicFileUtil.Complete(temporaryPath, file);
            PluginLog.Information($"Some remembered looks are the same and are put together. A copy of the old ones is in '{file}'.");
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Remembered looks that are the same stay as they are, because they could not be backed up: {ex.Message}");
            return false;
        }
        finally
        {
            if (temporaryPath != null)
                AtomicFileUtil.TryDelete(temporaryPath);
        }

        try
        {
            // The names have the time in them, so the oldest ones come first.
            foreach (var old in Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(prefix) + "*.zip").Order(StringComparer.Ordinal)
                         .SkipLast(BackupsToKeep))
                File.Delete(old);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not delete an old copy of the remembered looks: {ex.Message}");
        }

        return true;
    }

    /// <param name="entries"> The one that was worn last comes last. </param>
    private void Merge(SyncedLookEntry[] entries, string folder)
    {
        var look = ReadCore(entries[0].Folder);
        foreach (var entry in entries.Skip(1))
            look.Update(ReadCore(entry.Folder));
        look.FirstSeenUtc = entries.Min(entry => entry.FirstSeenUtc);

        Directory.CreateDirectory(folder);
        // The largest is the one with the most detail, such as a photo from the 3D page.
        var target = SnapshotPaths.From(folder).PreviewFile;
        var picture = entries.Select(entry => new FileInfo(SnapshotPaths.From(entry.Folder).PreviewFile))
            .Where(file => file.Exists).MaxBy(file => file.Length);
        if (picture != null && !string.Equals(picture.FullName, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            picture.CopyTo(target, true);
            LookSidePhotos.TryDelete(folder);
            LookSidePhotos.TryCopy(picture.DirectoryName!, folder);
        }

        var file = Path.Combine(folder, LookFileName);
        Write(file, look);
        File.SetLastWriteTimeUtc(file, entries[^1].LastSeenUtc);

        SetEntries(_entries.Except(entries).Append(CreateEntry(folder, look)));
        foreach (var entry in entries.Where(entry => !IsIn(entry, folder)))
            DeleteFiles(entry.Folder);
    }

    private string GetFolder(SyncedLook look)
        => Path.Combine(rootPath, PathSanitizer.SanitizeFileSystemName(look.FullName, "Unknown"), look.GetId()[..FolderNameLength]);

    public SyncedLook Read(string folder)
    {
        lock (_lock)
            return ReadCore(folder);
    }

    /// <summary> Adds a look, or what is new about one that is already there. </summary>
    public SavedSyncedLook Save(SyncedLook look)
    {
        lock (_lock)
        {
            var folder = GetFolder(look);
            var file = Path.Combine(folder, LookFileName);
            var isNew = !File.Exists(file);
            if (!isNew)
                try
                {
                    var saved = ReadCore(folder);
                    saved.Update(look);
                    look = saved;
                }
                // One that another program only uses for a moment is not damaged, and is tried again.
                catch (Exception ex) when (ex is not IOException or EndOfStreamException)
                {
                    PluginLog.Warning($"The remembered look in '{folder}' is damaged and is replaced: {ex.Message}");
                }

            Directory.CreateDirectory(folder);
            Write(file, look);
            var entry = CreateEntry(folder, look);
            SetEntries(_entries.Where(other => !IsIn(other, folder)).Append(entry));
            return new SavedSyncedLook(entry, look, isNew);
        }
    }

    /// <summary> Writes down where files are that were found later. </summary>
    /// <param name="isWorn"> Whether the person still wears the look. </param>
    public void SaveFiles(string folder, IReadOnlyDictionary<string, SyncedFile> files, bool isWorn = false)
    {
        lock (_lock)
        {
            var file = Path.Combine(folder, LookFileName);
            // It can have been removed in the meantime.
            if (!File.Exists(file))
                return;

            var lastSeen = File.GetLastWriteTimeUtc(file);
            var look = ReadCore(folder);
            if (!look.AddFiles(files))
                return;

            Write(file, look);
            if (!isWorn)
            {
                File.SetLastWriteTimeUtc(file, lastSeen);
                return;
            }

            SetEntries(_entries.Where(other => !IsIn(other, folder)).Append(CreateEntry(folder, look)));
        }
    }

    /// <summary> Writes down since when too many files of a look are missing, or that they are there. </summary>
    public void SetIncomplete(string folder, DateTime? sinceUtc)
    {
        lock (_lock)
        {
            var file = Path.Combine(folder, LookFileName);
            if (!File.Exists(file))
                return;

            var look = ReadCore(folder);
            if (look.IncompleteSinceUtc == sinceUtc)
                return;

            var lastSeen = File.GetLastWriteTimeUtc(file);
            look.IncompleteSinceUtc = sinceUtc;
            Write(file, look);
            File.SetLastWriteTimeUtc(file, lastSeen);
            SetEntries(_entries.Select(entry => IsIn(entry, folder) ? entry with { IncompleteSinceUtc = sinceUtc } : entry));
        }
    }

    /// <summary> Forgets a look. The files that it lists are not touched. </summary>
    public void Delete(string folder)
    {
        lock (_lock)
        {
            DeleteFiles(folder);
            SetEntries(_entries.Where(entry => !IsIn(entry, folder)));
        }
    }

    private static void DeleteFiles(string folder)
    {
        // Only what Dellow put there.
        File.Delete(Path.Combine(folder, LookFileName));
        File.Delete(SnapshotPaths.From(folder).PreviewFile);
        LookSidePhotos.TryDelete(folder);
        foreach (var path in new[] { folder, Path.GetDirectoryName(folder)! })
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
    }

    private static bool IsIn(SyncedLookEntry entry, string folder)
        => string.Equals(entry.Folder, folder, StringComparison.OrdinalIgnoreCase);

    private void SetEntries(IEnumerable<SyncedLookEntry> entries)
        => _entries = entries.OrderByDescending(entry => entry.LastSeenUtc).ToArray();

    private static SyncedLookEntry CreateEntry(string folder, SyncedLook look)
        => new(folder, look.FullName, look.FirstSeenUtc, File.GetLastWriteTimeUtc(Path.Combine(folder, LookFileName)),
            look.Files.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count(), look.Glamourer, look.IncompleteSinceUtc);

    private static SyncedLook ReadCore(string folder)
    {
        using var stream = new GZipStream(File.OpenRead(Path.Combine(folder, LookFileName)), CompressionMode.Decompress);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonConvert.DeserializeObject<SyncedLook>(reader.ReadToEnd())
               ?? throw new InvalidDataException("The list of files is empty.");
    }

    private static void Write(string file, SyncedLook look)
    {
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(file);
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, true))
                    gzip.Write(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(look)));
                stream.Flush(true);
            }

            AtomicFileUtil.Complete(temporaryPath, file);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }
}
