namespace Dellow.Services.SnapshotManager;

/// <summary> Finds out how much space looks need on the disk, with all of their versions and photos. </summary>
public sealed class LookSizes
{
    // Adding up all files takes a moment, so only looks that changed are read again. Only used by one task at a time.
    private readonly Dictionary<string, (DateTime Changed, long Bytes)> _known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Not for the main thread. Looks that could not be read are left out. </summary>
    public IReadOnlyDictionary<string, long> Read(IEnumerable<Snapshot> looks)
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var look in looks)
        {
            try
            {
                var changed = GetChangedTime(look);
                if (!_known.TryGetValue(look.FullName, out var known) || known.Changed != changed)
                    _known[look.FullName] = known = (changed, AddUp(look.FullName));
                sizes[look.FullName] = known.Bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PluginLog.Debug($"The size of '{look.FullName}' could not be read: {ex.Message}");
            }
        }

        return sizes;
    }

    /// <summary> Such as "35.2 MB". </summary>
    public static string Describe(long bytes)
        => bytes < 1L << 30 ? $"{bytes / (1024f * 1024f):0.#} MB" : $"{bytes / (1024f * 1024f * 1024f):0.##} GB";

    /// <summary> A folder gets a new time when a file is added to it or deleted from it. </summary>
    private static DateTime GetChangedTime(Snapshot look)
    {
        var changed = look.ModifiedUtc;
        foreach (var folder in Directory.EnumerateDirectories(look.FullName).Prepend(look.FullName))
        {
            var time = Directory.GetLastWriteTimeUtc(folder);
            if (time > changed)
                changed = time;
        }

        return changed;
    }

    private static long AddUp(string folder)
        => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
}
