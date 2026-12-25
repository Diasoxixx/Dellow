using Luna;
using System.Threading;

namespace Dellow.Common.Utilities;

public static class SnapshotImportUtil
{
    /// <summary> The description of an MCDF can be a whole text, but the name of a folder cannot. </summary>
    private const int MaximumNameLength = 80;

    /// <summary> Far more than any character has. A small file can claim to contain any size. </summary>
    private const long MaximumImportSize = 16L * 1024 * 1024 * 1024;

    private static readonly SemaphoreSlim ImportLock = new(1, 1);

    public static bool TryAcquireImportLock(out IDisposable? lease)
    {
        if (!ImportLock.Wait(0))
        {
            lease = null;
            return false;
        }

        lease = new ImportLockLease();
        return true;
    }

    public static SnapshotInfo BuildSnapshotInfo(string sourceActor, int? sourceWorldId, string manipulationString,
        Dictionary<string, string> fileReplacements, Dictionary<string, string>? fileSwaps = null)
    {
        var normalizedReplacements = GamePathUtil.NormalizeFileMap(fileReplacements);
        var normalizedSwaps = GamePathUtil.NormalizeFileSwaps(fileSwaps
                                                              ?? new Dictionary<string, string>());
        foreach (var gamePath in normalizedSwaps.Keys)
            normalizedReplacements.Remove(gamePath);

        var snapshotInfo = new SnapshotInfo
        {
            SourceActor = sourceActor,
            SourceWorldId = sourceWorldId,
            LastUpdate = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ManipulationString = manipulationString,
            FileReplacements = normalizedReplacements,
            FileSwaps = normalizedSwaps
        };

        if (snapshotInfo.FileReplacements.Any() || snapshotInfo.FileSwaps.Any())
        {
            var baseId = Guid.NewGuid().ToString("N");
            snapshotInfo.FileMaps.Add(new FileMapEntry
            {
                Id = baseId,
                BaseId = null,
                Changes = new Dictionary<string, string>(snapshotInfo.FileReplacements,
                    StringComparer.OrdinalIgnoreCase),
                FileSwapChanges = new Dictionary<string, string>(snapshotInfo.FileSwaps,
                    StringComparer.OrdinalIgnoreCase),
                Timestamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ManipulationString = snapshotInfo.ManipulationString
            });
            snapshotInfo.CurrentFileMapId = baseId;
        }

        return snapshotInfo;
    }

    public static string CreateUniqueSnapshotDirectory(string workingDirectory, string directoryName,
        Action<string>? onConflict = null)
    {
        var sanitizedName = PathSanitizer.SanitizeFileSystemName(
            directoryName,
            $"Snapshot_{DateTime.Now:yyyyMMddHHmmss}");
        if (IsDeviceName(sanitizedName))
            sanitizedName = "_" + sanitizedName;
        var snapshotPath = Path.CombineSafely(workingDirectory, sanitizedName);

        var counter = 1;
        var originalName = sanitizedName;
        while (Directory.Exists(snapshotPath))
        {
            var candidateName = $"{originalName}_{counter}";
            onConflict?.Invoke(candidateName);
            snapshotPath = Path.CombineSafely(workingDirectory, candidateName);
            counter++;
        }

        Directory.CreateDirectory(snapshotPath);
        return snapshotPath;
    }

    /// <summary> Windows keeps these names for devices, also with anything after a dot, and makes no folder with them. </summary>
    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
               || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                                    && char.IsAsciiDigit(stem[3]));
    }

    public static string SanitizeDirectoryName(string? name, string fallbackPrefix)
    {
        var fallback = $"{fallbackPrefix}_{DateTime.Now:yyyyMMddHHmmss}";
        name = name?.Trim();
        if (name?.Length > MaximumNameLength)
            name = name[..(char.IsHighSurrogate(name[MaximumNameLength - 1]) ? MaximumNameLength - 1 : MaximumNameLength)].TrimEnd();
        return PathSanitizer.SanitizeFileSystemName(name, fallback);
    }

    /// <summary> Makes sure that the files of an import fit on the disk, before the first of them is written. </summary>
    /// <param name="sizes"> The sizes of the files, in bytes. </param>
    /// <param name="directory"> Where they go. </param>
    public static void CheckSize(IEnumerable<long> sizes, string directory)
    {
        const double gigabyte = 1024 * 1024 * 1024;
        var size = 0L;
        foreach (var next in sizes)
            if ((size += next) > MaximumImportSize)
                throw new InvalidDataException("The file claims to contain far more than a character can have, so it is not safe to import.");

        long available;
        try
        {
            available = new DriveInfo(FollowLinks(directory)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Not known for network folders.
            return;
        }

        if (size > available)
            throw new IOException(string.Create(CultureInfo.InvariantCulture,
                $"There is not enough space on the disk. It needs {size / gigabyte:0.0} GB, but only {available / gigabyte:0.0} GB are free."));
    }

    /// <summary>
    /// Where the files really end up. A folder can be a link to another disk, but the space is looked up by the drive letter.
    /// </summary>
    private static string FollowLinks(string directory, int depth = 0)
    {
        var path = Path.GetFullPath(directory);
        // Links can point back to themselves.
        for (var current = new DirectoryInfo(path); depth < 8 && current != null; current = current.Parent)
            if (current.LinkTarget != null && current.ResolveLinkTarget(true) is { Exists: true } target)
                return FollowLinks(Path.Combine(target.FullName, Path.GetRelativePath(current.FullName, path)), depth + 1);

        return path;
    }

    /// <summary> What to tell the user about an import that failed. </summary>
    public static string DescribeProblem(Exception exception)
        => exception is EndOfStreamException or JsonException or NullReferenceException
            ? "The file is damaged or not complete. Try to get it again."
            : exception.Message;

    private sealed class ImportLockLease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                ImportLock.Release();
        }
    }
}
