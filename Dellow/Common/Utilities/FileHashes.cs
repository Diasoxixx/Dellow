using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Dellow.Common.Utilities;

/// <summary>
/// The hashes of mod files. A save needs those of all mods that are on, which can be several gigabytes, and nearly all of them
/// are the same as at the last save. So they are remembered until the game closes, for as long as the file does not change.
/// </summary>
public static class FileHashes
{
    // More at once would only be slower on a hard disk.
    private const int LargestThreadCount = 4;

    private readonly record struct Entry(long Length, DateTime ChangedUtc, DateTime CreatedUtc, string Hash);

    private static readonly ConcurrentDictionary<string, Entry> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Can be used from every thread. </summary>
    public static string Get(string path)
    {
        var file = new FileInfo(path);
        var (length, changed, created) = (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        if (Known.TryGetValue(path, out var known) && known.Length == length && known.ChangedUtc == changed && known.CreatedUtc == created)
            return known.Hash;

        // The times are from before, so a file that changes while it is read is read again the next time.
        var hash = PluginUtil.GetFileHash(path);
        Known[path] = new Entry(length, changed, created, hash);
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

        return result;
    }
}
