using System.Collections.Concurrent;

namespace Dellow.Services.SyncedLooks;

/// <summary>
/// Finds the files of remembered looks by their hash: where they were, in the folders that the player chose, and with the
/// sync plugins that are loaded. Only reads. Not for the main thread.
/// </summary>
/// <param name="getFolders"> The folders that the player chose. </param>
/// <param name="askSyncPlugins"> Gets the place of a file by its hash, or null. </param>
/// <param name="askForCopy"> Gets the hash of the compressed copy that a sync plugin uses instead of a file, or null. </param>
public sealed class SyncedFileFinder(Func<IReadOnlyList<string>> getFolders, Func<string, string?> askSyncPlugins,
    Func<string, string?> askForCopy)
{
    // Reading the names of ten thousands of files takes a moment.
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromMinutes(5);

    private readonly object _lock = new();
    private Dictionary<string, string> _index = [];
    private string _indexedFolders = string.Empty;
    private DateTime _indexedUtc;
    private bool _isRefreshing;
    private volatile bool _isOutdated;
    // Asking a sync plugin can mean a search in its database, and old looks can have a lot of files that are gone.
    private readonly ConcurrentDictionary<string, DateTime> _unknown = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Reads the folders again the next time, for example after more files were downloaded. </summary>
    public void Refresh()
    {
        _unknown.Clear();
        // Does not wait for the lock, because the folders can be read right now and that can take seconds.
        _isOutdated = true;
    }

    /// <summary> Reads the folders, so that the first search does not have to wait for that. </summary>
    public void Prepare()
        => GetIndex();

    /// <summary> Finds what is still there of the files of a look, by the hash that the look has for them. </summary>
    /// <param name="isExact"> Also reads the files that are not called after their hash, since those may have changed. </param>
    /// <param name="asksAgain"> Asks the sync plugins even if they did not have a file a moment ago. </param>
    public Dictionary<string, SyncedFile> Find(SyncedLook look, bool isExact, bool asksAgain = false)
    {
        var index = GetIndex();
        var folders = getFolders();
        var result = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, extension) in look.Files.DistinctBy(file => file.Value, StringComparer.OrdinalIgnoreCase)
                     .Select(file => (file.Value, Path.GetExtension(file.Key))))
        {
            var place = look.Places.GetValueOrDefault(hash);
            var substitute = look.Substitutes.GetValueOrDefault(hash);
            // The place is that of the compressed copy if there is one.
            var file = FindFile(hash, extension, substitute == null ? place : null);
            if (file is null or { IsReduced: true } && (substitute ?? askForCopy(hash)) is { } copy
                && !string.Equals(copy, hash, StringComparison.OrdinalIgnoreCase))
                file = FindFile(copy, extension, substitute == null ? null : place) ?? file;
            if (file != null)
                result[hash] = file;
        }

        return result;

        SyncedFile? FindFile(string hash, string extension, string? place)
        {
            string? reduced = null;
            foreach (var getPath in new Func<string?>[]
                     {
                         () => place, () => index.GetValueOrDefault(hash), () => FindNew(folders, hash, extension), () => Ask(hash, asksAgain)
                     })
            {
                if (getPath() is not { } path || !IsUsable(path, hash, isExact, look.FirstSeenUtc))
                    continue;
                if (SyncedFileName.GetRank(path) == SyncedFileName.OriginalRank)
                    return new SyncedFile(path, hash);
                if (reduced == null || SyncedFileName.GetRank(path) < SyncedFileName.GetRank(reduced))
                    reduced = path;
            }

            // It is not the file that the hash is for. The album must not mistake it for that one.
            return reduced == null ? null : new SyncedFile(reduced, isExact ? PluginUtil.GetFileHash(reduced) : hash, true);
        }
    }

    /// <summary> Files that were just downloaded are not in the index yet. </summary>
    private static string? FindNew(IReadOnlyList<string> folders, string hash, string extension)
        => folders.Select(folder => Path.Combine(folder, hash + extension)).FirstOrDefault(File.Exists);

    private string? Ask(string hash, bool asksAgain)
    {
        if (!asksAgain && _unknown.TryGetValue(hash, out var time) && DateTime.UtcNow - time < IndexLifetime)
            return null;

        var path = askSyncPlugins(hash);
        if (path == null)
            _unknown[hash] = DateTime.UtcNow;
        else
            _unknown.TryRemove(hash, out _);
        return path;
    }

    private static bool IsUsable(string path, string hash, bool isExact, DateTime seenUtc)
    {
        try
        {
            // An empty file was not downloaded completely.
            if (path.Length == 0 || new FileInfo(path) is not { Exists: true, Length: > 0 } file)
                return false;
            if (!isExact || string.Equals(SyncedFileName.GetHash(path), hash, StringComparison.OrdinalIgnoreCase))
                return true;

            // Dellow cannot calculate the other kind of hash, but a file of a mod that was not changed since then is still the same.
            return hash.Length == SyncedFileName.Sha1Length
                ? string.Equals(PluginUtil.GetFileHash(path), hash, StringComparison.OrdinalIgnoreCase)
                : file.LastWriteTimeUtc <= seenUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private Dictionary<string, string> GetIndex()
    {
        lock (_lock)
        {
            if (_isOutdated)
            {
                // Before the folders are read, so that a change in the meantime is not missed.
                _isOutdated = false;
                _indexedUtc = default;
            }

            var folders = getFolders();
            var key = string.Join('|', folders);
            var isKnown = key == _indexedFolders && _indexedUtc != default;
            if (isKnown && (_isRefreshing || DateTime.UtcNow - _indexedUtc < IndexLifetime))
                return _index;

            if (!isKnown)
            {
                (_index, _indexedFolders, _indexedUtc) = (ReadFolders(folders), key, DateTime.UtcNow);
                return _index;
            }

            // The old one is good enough until then. Whether a file is still there is always checked.
            _isRefreshing = true;
            var oldTime = _indexedUtc;
            _ = Task.Run(() =>
            {
                var index = ReadFolders(folders);
                lock (_lock)
                {
                    _isRefreshing = false;
                    // Something else was asked for in the meantime.
                    if (_indexedFolders == key && _indexedUtc == oldTime)
                        (_index, _indexedUtc) = (index, DateTime.UtcNow);
                }
            });
            return _index;
        }
    }

    private static Dictionary<string, string> ReadFolders(IReadOnlyList<string> folders)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 2 };
        foreach (var folder in folders)
            try
            {
                if (!Directory.Exists(folder))
                    continue;

                foreach (var path in Directory.EnumerateFiles(folder, "*", options))
                    if (SyncedFileName.GetHash(path) is { } hash && (!index.TryGetValue(hash, out var other)
                                                                     || SyncedFileName.GetRank(path) < SyncedFileName.GetRank(other)))
                        index[hash] = path;
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not read the sync folder '{folder}': {ex.Message}");
            }

        return index;
    }
}
