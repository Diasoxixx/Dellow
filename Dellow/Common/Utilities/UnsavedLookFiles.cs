using System.Collections.Concurrent;

namespace Dellow.Common.Utilities;

/// <summary>
/// The mod files of looks that are only shown, but not saved. They stay where they are, so that nothing has to be copied.
/// </summary>
public static class UnsavedLookFiles
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Looks = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="files"> The place of each file by its id. </param>
    public static void Add(string snapshotPath, IReadOnlyDictionary<string, string> files)
        => Looks[SnapshotPaths.From(snapshotPath).FilesDirectory] = files;

    public static void Remove(string snapshotPath)
        => Looks.TryRemove(SnapshotPaths.From(snapshotPath).FilesDirectory, out _);

    /// <summary> Whether this look is only shown. </summary>
    public static bool Contains(string snapshotPath)
        => Looks.ContainsKey(SnapshotPaths.From(snapshotPath).FilesDirectory);

    internal static string? Find(string filesDirectory, string id)
        => Looks.TryGetValue(filesDirectory, out var files) && files.TryGetValue(id, out var path) && File.Exists(path) ? path : null;
}
