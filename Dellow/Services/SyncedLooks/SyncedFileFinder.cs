namespace Dellow.Services.SyncedLooks;

/// <summary>
/// Finds the files of remembered looks by their hash: where they were, in the folders that the player chose, and with the
/// sync plugins that are loaded. Only reads. Not for the main thread.
/// </summary>
/// <param name="getFolders"> The folders that the player chose. </param>
/// <param name="askSyncPlugins"> Gets the place of a file by its hash, or null. </param>
public sealed class SyncedFileFinder(Func<IReadOnlyList<string>> getFolders, Func<string, string?> askSyncPlugins)
{
    // Reading the names of ten thousands of files takes a moment.
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromMinutes(5);
    private const int Sha1Length = 40;

    private readonly object _lock = new();
    private Dictionary<string, string> _index = [];
    private string _indexedFolders = string.Empty;
    private DateTime _indexedUtc;

    /// <summary> Reads the folders again the next time, for example after more files were downloaded. </summary>
    public void Refresh()
    {
        lock (_lock)
            _indexedUtc = default;
    }

    /// <summary> Finds what is still there of the files of a look, by the hash that the look has for them. </summary>
    /// <param name="isExact"> Also reads the files that are not called after their hash, since those may have changed. </param>
    public Dictionary<string, SyncedFile> Find(SyncedLook look, bool isExact)
    {
        var index = GetIndex();
        var result = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var hash in look.Files.Values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var place = look.Places.GetValueOrDefault(hash);
            var substitute = look.Substitutes.GetValueOrDefault(hash);
            // The place is that of the compressed copy if there is one.
            if ((FindFile(hash, substitute == null ? place : null) ?? (substitute == null ? null : FindFile(substitute, place))) is { } file)
                result[hash] = file;
        }

        return result;

        SyncedFile? FindFile(string hash, string? place)
            => (IsUsable(place, hash, isExact) ?? IsUsable(index.GetValueOrDefault(hash), hash, isExact)
                ?? IsUsable(askSyncPlugins(hash), hash, isExact)) is { } path
                ? new SyncedFile(path, hash)
                : null;
    }

    private static string? IsUsable(string? path, string hash, bool isExact)
    {
        try
        {
            // An empty file was not downloaded completely.
            if (string.IsNullOrEmpty(path) || new FileInfo(path) is not { Exists: true, Length: > 0 })
                return null;

            return !isExact || hash.Length != Sha1Length || IsNamedAfter(path, hash)
                   || string.Equals(PluginUtil.GetFileHash(path), hash, StringComparison.OrdinalIgnoreCase)
                ? path
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsNamedAfter(string path, string hash)
        => string.Equals(Path.GetFileNameWithoutExtension(path), hash, StringComparison.OrdinalIgnoreCase);

    private Dictionary<string, string> GetIndex()
    {
        lock (_lock)
        {
            var folders = getFolders();
            var key = string.Join('|', folders);
            if (key == _indexedFolders && DateTime.UtcNow - _indexedUtc < IndexLifetime)
                return _index;

            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 2 };
            foreach (var folder in folders)
                try
                {
                    if (!Directory.Exists(folder))
                        continue;

                    foreach (var path in Directory.EnumerateFiles(folder, "*", options))
                        if (Path.GetFileNameWithoutExtension(path) is { Length: >= Sha1Length } name && name.All(char.IsAsciiHexDigit))
                            index.TryAdd(name, path);
                }
                catch (Exception ex)
                {
                    PluginLog.Warning($"Could not read the sync folder '{folder}': {ex.Message}");
                }

            (_index, _indexedFolders, _indexedUtc) = (index, key, DateTime.UtcNow);
            return index;
        }
    }
}
