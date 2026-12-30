using System.Collections.Concurrent;

namespace Dellow.Common.Utilities;

/// <summary>
/// The mod files of looks that are only shown, but not saved. They stay where they are, so that nothing has to be copied.
/// </summary>
public static class UnsavedLookFiles
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Looks = new(StringComparer.OrdinalIgnoreCase);

    // Copies with the name of a person that nobody chose for a file.
    private static readonly ConcurrentDictionary<string, byte> Unnamed = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="files"> The place of each file by its id. </param>
    public static void Add(string snapshotPath, IReadOnlyDictionary<string, string> files)
        => Looks[SnapshotPaths.From(snapshotPath).FilesDirectory] = files;

    public static void Remove(string snapshotPath)
        => Looks.TryRemove(SnapshotPaths.From(snapshotPath).FilesDirectory, out _);

    /// <summary> Whether this look is only shown. </summary>
    public static bool Contains(string snapshotPath)
        => Looks.ContainsKey(SnapshotPaths.From(snapshotPath).FilesDirectory);

    /// <summary> Exported files do not get the name of this look. </summary>
    internal static void HideName(string snapshotPath)
        => Unnamed[SnapshotPaths.From(snapshotPath).FilesDirectory] = 0;

    internal static bool HidesName(string snapshotPath)
        => Contains(snapshotPath) || Unnamed.ContainsKey(SnapshotPaths.From(snapshotPath).FilesDirectory);

    /// <summary>
    /// What a look is called in an exported file. The folder of a look that is only shown has the name of its person, which nobody
    /// chose for the file.
    /// </summary>
    internal static string GetExportName(string snapshotPath, string outputPath)
        => HidesName(snapshotPath) ? Path.GetFileNameWithoutExtension(outputPath) : Path.GetFileName(snapshotPath);

    internal static string? Find(string filesDirectory, string id)
        => Looks.TryGetValue(filesDirectory, out var files) && files.TryGetValue(id, out var path) && File.Exists(path) ? path : null;
}
