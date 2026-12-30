using System.Collections.Concurrent;
using System.Diagnostics;

namespace Dellow.Common.Utilities;

/// <summary>
/// Files that stand in for what a look lacks, by their hash. They are only for exports, and the look stays as it is.
/// </summary>
public static class FoundFiles
{
    private const string FolderName = "Found";
    private static readonly string Parent = Path.Combine(Path.GetTempPath(), "Dellow");
    private static readonly string Folder = Path.Combine(Parent, $"{FolderName}-{Environment.ProcessId}");
    private static readonly ConcurrentDictionary<string, (string Path, long Length, DateTime Changed)> Files = new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Threading.Lock WriteLock = new();

    /// <summary> Remembers where a file with this hash is. </summary>
    public static void Add(string hash, string path)
    {
        var file = new FileInfo(path);
        Files[hash] = (path, file.Length, file.LastWriteTimeUtc);
    }

    /// <summary> Keeps a file that was made just now until the game closes. </summary>
    /// <returns> Its hash. </returns>
    public static string Add(byte[] content, string extension)
    {
        var hash = PluginUtil.GetFileHash(content);
        // Several exports can make the same file.
        lock (WriteLock)
        {
            if (Find(hash) != null)
                return hash;

            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, hash + extension);
            // Never leaves a part of a file for an export to read.
            var unfinishedPath = $"{path}.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(unfinishedPath, content);
                File.Move(unfinishedPath, path, true);
            }
            finally
            {
                AtomicFileUtil.TryDelete(unfinishedPath);
            }

            Add(hash, path);
            return hash;
        }
    }

    /// <summary> Where a file is, or null if there is none. Those of mods can be gone or changed in the meantime. </summary>
    public static string? Find(string hash)
        => Files.TryGetValue(hash, out var known) && new FileInfo(known.Path) is { Exists: true } file && file.Length == known.Length
           && file.LastWriteTimeUtc == known.Changed ? known.Path : null;

    /// <summary> Deletes the own files, and those of a game that crashed. </summary>
    public static void Clean(bool withOwn)
    {
        try
        {
            if (!Directory.Exists(Parent))
                return;

            foreach (var folder in Directory.GetDirectories(Parent, $"{FolderName}-*"))
                if (folder.Equals(Folder, StringComparison.OrdinalIgnoreCase)
                        ? withOwn
                        : int.TryParse(Path.GetFileName(folder)[(FolderName.Length + 1)..], out var id) && !IsRunning(id))
                    Directory.Delete(folder, true);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Old temporary files could not be deleted: {ex.Message}");
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
