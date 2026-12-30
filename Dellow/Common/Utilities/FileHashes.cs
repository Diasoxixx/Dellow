using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Dellow.Common.Utilities;

/// <summary>
/// The hashes of mod files. A save needs those of all mods that are on, which can be several gigabytes, and nearly all of them
/// are the same as at the last save. So they are remembered, also after a restart, for as long as the file does not change.
/// </summary>
public static class FileHashes
{
    // More at once would only be slower on a hard disk.
    private const int LargestThreadCount = 4;

    private const int FileVersion = 1;
    // Mods that were removed or updated are not asked for anymore.
    private const int DaysToKeep = 60;
    private const int MaximumKept = 300_000;

    private readonly record struct Entry(long Length, DateTime ChangedUtc, DateTime CreatedUtc, string Hash, int LastDay);

    private static readonly ConcurrentDictionary<string, Entry> Known = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Threading.Lock FileLock = new();
    private static string? _file;
    private static volatile bool _isChanged;

    private static int Today
        => (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerDay);

    /// <summary> Reads the hashes from before the last restart. </summary>
    public static void Load(string file)
    {
        lock (FileLock)
        {
            _file = file;
            try
            {
                if (!File.Exists(file))
                    return;

                using var reader = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 16));
                if (reader.ReadInt32() != FileVersion)
                    return;

                var oldestDay = Today - DaysToKeep;
                for (var count = reader.ReadInt32(); count > 0; --count)
                {
                    var path = reader.ReadString();
                    var entry = new Entry(reader.ReadInt64(), new DateTime(reader.ReadInt64(), DateTimeKind.Utc),
                        new DateTime(reader.ReadInt64(), DateTimeKind.Utc), Convert.ToHexString(reader.ReadBytes(20)), reader.ReadInt32());
                    if (entry.Hash.Length == 40 && entry.LastDay >= oldestDay)
                        Known.TryAdd(path, entry);
                }
            }
            catch (Exception ex)
            {
                // The files are only read again.
                PluginLog.Warning($"[Save] The remembered hashes could not be read: {ex.Message}");
            }
        }
    }

    /// <summary> Keeps the hashes for the next start. </summary>
    private static void Save()
    {
        lock (FileLock)
        {
            if (_file == null || !_isChanged)
                return;

            _isChanged = false;
            var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(_file);
            try
            {
                var entries = Known.Where(entry => entry.Value.Hash.Length == 40).OrderByDescending(entry => entry.Value.LastDay).Take(MaximumKept).ToArray();
                using (var writer = new BinaryWriter(new BufferedStream(File.Create(temporaryPath), 1 << 16)))
                {
                    writer.Write(FileVersion);
                    writer.Write(entries.Length);
                    foreach (var (path, entry) in entries)
                    {
                        writer.Write(path);
                        writer.Write(entry.Length);
                        writer.Write(entry.ChangedUtc.Ticks);
                        writer.Write(entry.CreatedUtc.Ticks);
                        writer.Write(Convert.FromHexString(entry.Hash));
                        writer.Write(entry.LastDay);
                    }
                }

                File.Move(temporaryPath, _file, true);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Save] The hashes could not be remembered: {ex.Message}");
            }
            finally
            {
                AtomicFileUtil.TryDelete(temporaryPath);
            }
        }
    }

    /// <summary> Finds files that are known to have some hashes and did not change since then, without reading any of them. </summary>
    /// <returns> The paths by hash. </returns>
    public static IReadOnlyDictionary<string, string> Find(IEnumerable<string> hashes)
    {
        var wanted = hashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, entry) in Known)
            if (wanted.Contains(entry.Hash) && !result.ContainsKey(entry.Hash) && new FileInfo(path) is { Exists: true } file
                && file.Length == entry.Length && file.LastWriteTimeUtc == entry.ChangedUtc && file.CreationTimeUtc == entry.CreatedUtc)
                result[entry.Hash] = path;
        return result;
    }

    /// <summary> Can be used from every thread. </summary>
    public static string Get(string path)
    {
        var file = new FileInfo(path);
        var (length, changed, created) = (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        if (Known.TryGetValue(path, out var known) && known.Length == length && known.ChangedUtc == changed && known.CreatedUtc == created)
        {
            if (known.LastDay != Today)
            {
                Known[path] = known with { LastDay = Today };
                _isChanged = true;
            }

            return known.Hash;
        }

        // The times are from before, so a file that changes while it is read is read again the next time.
        var hash = PluginUtil.GetFileHash(path);
        Known[path] = new Entry(length, changed, created, hash, Today);
        _isChanged = true;
        return hash;
    }

    /// <summary> Reads several files at the same time. </summary>
    /// <returns> The hashes by path. Files that do not exist are left out. </returns>
    public static IReadOnlyDictionary<string, string> Get(IEnumerable<string> paths, Action<float>? progress = null)
    {
        var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        try
        {
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, LargestThreadCount) },
                path =>
                {
                    if (File.Exists(path))
                        result[path] = Get(path);
                    progress?.Invoke(System.Threading.Interlocked.Increment(ref count) / (float)files.Length);
                });
        }
        catch (AggregateException ex)
        {
            // The message is shown to the user.
            ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }

        // Nobody has to wait for that.
        if (_isChanged)
            Task.Run(Save);
        return result;
    }
}
