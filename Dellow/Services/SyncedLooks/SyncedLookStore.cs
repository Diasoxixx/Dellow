using System.IO.Compression;
using Dellow.Common;

namespace Dellow.Services.SyncedLooks;

/// <summary> The lists of what synced players wore, with a small folder for each look. Can be used from any thread. </summary>
public sealed class SyncedLookStore(string rootPath)
{
    private const string LookFileName = "look.json.gz";
    // Two looks of the same person will not have the same start of a hash.
    private const int FolderNameLength = 20;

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
            var entries = new List<SyncedLookEntry>();
            if (Directory.Exists(rootPath))
                foreach (var person in Directory.EnumerateDirectories(rootPath))
                foreach (var folder in Directory.EnumerateDirectories(person))
                    try
                    {
                        if (File.Exists(Path.Combine(folder, LookFileName)))
                            entries.Add(CreateEntry(folder, ReadCore(folder)));
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Warning($"Could not read the remembered look in '{folder}': {ex.Message}");
                    }

            SetEntries(entries);
        }
    }

    public SyncedLook Read(string folder)
    {
        lock (_lock)
            return ReadCore(folder);
    }

    /// <summary> Adds a look, or what is new about one that is already there. </summary>
    public SyncedLookEntry Save(SyncedLook look)
    {
        lock (_lock)
        {
            var folder = Path.Combine(rootPath, PathSanitizer.SanitizeFileSystemName(look.FullName, "Unknown"),
                look.GetId()[..FolderNameLength]);
            var file = Path.Combine(folder, LookFileName);
            if (File.Exists(file))
                try
                {
                    var saved = ReadCore(folder);
                    saved.Update(look);
                    look = saved;
                }
                catch (Exception ex)
                {
                    PluginLog.Warning($"The remembered look in '{folder}' is damaged and is replaced: {ex.Message}");
                }

            Directory.CreateDirectory(folder);
            Write(file, look);
            var entry = CreateEntry(folder, look);
            SetEntries(_entries.Where(other => !IsIn(other, folder)).Append(entry));
            return entry;
        }
    }

    /// <summary> Writes down compressed copies that were found out later. Does not count as seeing the person again. </summary>
    public void SaveCopies(string folder, IReadOnlyDictionary<string, SyncedFile> files)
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
            File.SetLastWriteTimeUtc(file, lastSeen);
        }
    }

    /// <summary> Forgets a look. The files that it lists are not touched. </summary>
    public void Delete(string folder)
    {
        lock (_lock)
        {
            // Only what Dellow put there.
            File.Delete(Path.Combine(folder, LookFileName));
            File.Delete(SnapshotPaths.From(folder).PreviewFile);
            SetEntries(_entries.Where(entry => !IsIn(entry, folder)));
            foreach (var path in new[] { folder, Path.GetDirectoryName(folder)! })
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                    Directory.Delete(path);
        }
    }

    private static bool IsIn(SyncedLookEntry entry, string folder)
        => string.Equals(entry.Folder, folder, StringComparison.OrdinalIgnoreCase);

    private void SetEntries(IEnumerable<SyncedLookEntry> entries)
        => _entries = entries.OrderByDescending(entry => entry.LastSeenUtc).ToArray();

    private static SyncedLookEntry CreateEntry(string folder, SyncedLook look)
        => new(folder, look.FullName, look.FirstSeenUtc, File.GetLastWriteTimeUtc(Path.Combine(folder, LookFileName)),
            look.Files.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count(), look.Glamourer);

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
                using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true))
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
