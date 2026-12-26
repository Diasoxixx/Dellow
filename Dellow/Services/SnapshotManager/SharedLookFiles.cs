using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Dellow.Common;
using Microsoft.Win32.SafeHandles;

namespace Dellow.Services.SnapshotManager;

/// <param name="Count"> How many files are shared now that were not before. </param>
/// <param name="Size"> How many bytes that frees. </param>
public sealed record SharedFilesResult(int Count, long Size);

/// <summary>
/// Lets looks have the same file without a second copy of it. Windows can show one file in several folders, and only deletes it
/// with the last one. That is safe for the files of looks, because they are named after their content and never change.
/// Files of mods are never shared, because their creators and other programs write into them.
/// </summary>
public static partial class SharedLookFiles
{
    // The looks before the last ones have little in common with a new one, and reading all folders would take long.
    private const int LooksToSearch = 40;
    private const int ThreadCount = 4;

    /// <summary> Takes the files that a look still needs from the looks that were saved last. </summary>
    /// <param name="wanted"> The hashes with a path in the game. </param>
    /// <param name="sources"> Where the same files are outside of looks, if they are known. </param>
    /// <returns> The hashes of the files that the look has now. </returns>
    public static IReadOnlyCollection<string> AddTo(SnapshotPaths paths, IReadOnlyDictionary<string, string> wanted,
        IReadOnlyDictionary<string, string> sources, string workingDirectory)
    {
        var result = new ConcurrentBag<string>();
        try
        {
            if (wanted.Count == 0 || !Directory.Exists(workingDirectory))
                return result;

            var open = new HashSet<string>(wanted.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var look in new DirectoryInfo(workingDirectory).EnumerateDirectories().OrderByDescending(folder => folder.LastWriteTimeUtc)
                         .Select(folder => SnapshotPaths.From(folder.FullName))
                         .Where(look => !IsSame(look.FilesDirectory, paths.FilesDirectory) && Directory.Exists(look.FilesDirectory)).Take(LooksToSearch))
            {
                if (open.Count == 0)
                    break;

                var found = new DirectoryInfo(look.FilesDirectory).EnumerateFiles()
                    .Select(file => (Hash: Path.GetFileNameWithoutExtension(file.Name), File: file)).Where(file => open.Contains(file.Hash)).ToArray();
                var added = new ConcurrentBag<string>();
                Parallel.ForEach(found, new ParallelOptions { MaxDegreeOfParallelism = ThreadCount }, file =>
                {
                    if (IsIntact(file.File, file.Hash, sources) && TryShare(file.File.FullName, paths.GetPreferredHashedFilePath(file.Hash, wanted[file.Hash])))
                        added.Add(file.Hash);
                });
                foreach (var hash in added)
                {
                    result.Add(hash);
                    open.Remove(hash);
                }
            }
        }
        catch (Exception ex)
        {
            // They are copied then, as without this.
            PluginLog.Warning($"[Save] Files of other looks could not be used: {ex.Message}");
        }

        return result;
    }

    private static bool IsSame(string first, string second)
        => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    /// <summary> A damaged file must not get into a second look. </summary>
    private static bool IsIntact(FileInfo file, string hash, IReadOnlyDictionary<string, string> sources)
        => sources.TryGetValue(hash, out var source) && new FileInfo(source) is { Exists: true } original
            ? file.Length == original.Length
            : file.Length > 0 && string.Equals(FileHashes.Get(file.FullName), hash, StringComparison.OrdinalIgnoreCase);

    /// <summary> Shows a file in a second place. False if that is not possible, for example because it is on another disk. </summary>
    public static bool TryShare(string source, string target)
        => OperatingSystem.IsWindows() && (CreateHardLink(target, source, 0) || File.Exists(target));

    /// <summary> Goes through all looks and keeps only one copy of files that several of them have. </summary>
    public static SharedFilesResult ShareAll(string workingDirectory, Func<IDisposable> blockChanges, Action<float>? progress = null,
        CancellationToken cancellation = default)
    {
        var groups = Directory.EnumerateDirectories(workingDirectory).Select(path => SnapshotPaths.From(path))
            .Where(paths => File.Exists(paths.SnapshotFile))
            .SelectMany(paths => SnapshotBlobUtil.FindAllManagedBlobPaths(paths.FilesDirectory)).GroupBy(file => file.BlobId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Skip(1).Any()).Select(group => (Hash: group.Key, Paths: group.Select(file => file.Path).ToArray())).ToArray();
        var (count, size) = (0, 0L);
        foreach (var (index, (hash, files)) in groups.Index())
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Invoke(index / (float)groups.Length);
            // Saving only has to wait for one file at a time.
            using var block = blockChanges();
            var entries = files.Select(path => (Path: path, Id: GetId(path))).Where(file => file.Id != null).ToArray();
            foreach (var disk in entries.GroupBy(file => file.Id!.Value.Disk))
            {
                if (disk.DistinctBy(file => file.Id!.Value.Number).Count() < 2)
                    continue;

                var kept = disk.FirstOrDefault(file => LookFileChecker.HasContent(file.Path, hash));
                if (kept.Path == null)
                    continue;

                var freed = new HashSet<ulong>();
                foreach (var file in disk.Where(file => file.Id!.Value.Number != kept.Id!.Value.Number))
                {
                    if (!Replace(kept.Path, file.Path))
                        continue;

                    ++count;
                    // Another program can show the same file somewhere else. It stays then.
                    if (freed.Add(file.Id!.Value.Number) && file.Id.Value.PlaceCount <= disk.Count(other => other.Id!.Value.Number == file.Id.Value.Number))
                        size += file.Id.Value.Length;
                }
            }
        }

        return new SharedFilesResult(count, size);
    }

    private static bool Replace(string source, string target)
    {
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(target);
        try
        {
            if (!TryShare(source, temporaryPath))
                return false;

            AtomicFileUtil.MakeWritable(target);
            File.Move(temporaryPath, target, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is in use, or it was deleted in the meantime.
            PluginLog.Verbose($"[Storage] '{target}' stays as it is: {ex.Message}");
            return false;
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    private readonly record struct FileId(uint Disk, ulong Number, uint PlaceCount, long Length);

    private static FileId? GetId(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path);
            return GetFileInformationByHandle(handle, out var information)
                ? new FileId(information.Disk, (ulong)information.NumberHigh << 32 | information.NumberLow, information.PlaceCount, RandomAccess.GetLength(handle))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created;
        public long Accessed;
        public long Written;
        public uint Disk;
        public uint LengthHigh;
        public uint LengthLow;
        public uint PlaceCount;
        public uint NumberHigh;
        public uint NumberLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string target, string source, nint security);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
