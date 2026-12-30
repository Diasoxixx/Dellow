namespace Dellow.Common.Utilities;

public static class SnapshotBlobUtil
{
    // What nearly all files of looks have, with the most frequent ones first.
    private static readonly string[] CommonExtensions =
        [".tex", ".mtrl", ".mdl", ".pap", ".tmb", ".avfx", ".atex", ".scd", ".sklb", ".phyb", ".eid", ".skp", Constants.DataFileExtension];

    public static bool TryNormalizeBlobId(string? value, out string blobId)
    {
        blobId = value?.Trim() ?? string.Empty;
        if (blobId.Length is not (40 or 64) || blobId.Any(character => !Uri.IsHexDigit(character)))
        {
            blobId = string.Empty;
            return false;
        }

        return true;
    }

    public static string GetPreferredExtensionFromGamePath(string gamePath)
    {
        var ext = Path.GetExtension(gamePath);
        return NormalizeExtension(ext);
    }

    public static string GetPreferredBlobPath(string filesDirectory, string hash, string gamePath)
    {
        var blobId = RequireBlobId(hash);
        var ext = GetPreferredExtensionFromGamePath(gamePath);
        return Path.Combine(filesDirectory, blobId + ext);
    }

    public static string? FindAnyExistingBlobPath(string filesDirectory, string hash)
    {
        var blobId = RequireBlobId(hash);
        if (UnsavedLookFiles.Find(filesDirectory, blobId) is { } unsavedPath)
            return unsavedPath;
        if (!Directory.Exists(filesDirectory))
            return null;

        // Old snapshots stored blobs without an extension. Keep those snapshots loadable.
        var extensionlessPath = Path.Combine(filesDirectory, blobId);
        if (File.Exists(extensionlessPath))
            return extensionlessPath;

        // Going through the whole folder for each file would take long, as looks can have thousands.
        foreach (var extension in CommonExtensions)
            if (extensionlessPath + extension is var path && File.Exists(path))
                return path;

        return Directory.EnumerateFiles(filesDirectory, blobId + ".*").FirstOrDefault();
    }

    public static IReadOnlyList<string> FindAllExistingBlobPaths(string filesDirectory, string hash)
    {
        var blobId = RequireBlobId(hash);
        if (!Directory.Exists(filesDirectory))
            return [];

        var fullFilesDirectory = Path.GetFullPath(filesDirectory);
        if ((File.GetAttributes(fullFilesDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Snapshot file cleanup will not follow a reparse-point files directory.");

        var paths = new List<string>();
        foreach (var path in Directory.EnumerateFiles(fullFilesDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            if (!IsManagedBlobFileName(fileName, blobId))
                continue;

            var fullPath = Path.GetFullPath(path);
            if (!string.Equals(Path.GetDirectoryName(fullPath), fullFilesDirectory,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            paths.Add(fullPath);
        }

        return paths;
    }

    public static IReadOnlyList<(string BlobId, string Path)> FindAllManagedBlobPaths(string filesDirectory)
    {
        if (!Directory.Exists(filesDirectory))
            return [];

        var fullFilesDirectory = Path.GetFullPath(filesDirectory);
        if ((File.GetAttributes(fullFilesDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Snapshot file cleanup will not follow a reparse-point files directory.");

        var paths = new List<(string BlobId, string Path)>();
        foreach (var path in Directory.EnumerateFiles(fullFilesDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!TryGetManagedBlobId(Path.GetFileName(path), out var blobId))
                continue;

            var fullPath = Path.GetFullPath(path);
            if (!string.Equals(Path.GetDirectoryName(fullPath), fullFilesDirectory,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            paths.Add((blobId, fullPath));
        }

        return paths;
    }

    public static string ResolveBlobPath(string filesDirectory, string hash, string gamePath)
    {
        var preferredPath = GetPreferredBlobPath(filesDirectory, hash, gamePath);
        if (File.Exists(preferredPath))
            return preferredPath;

        var anyExisting = FindAnyExistingBlobPath(filesDirectory, hash);
        return anyExisting ?? FoundFiles.Find(hash) ?? preferredPath;
    }

    /// <summary> Finds the files of a whole look. Looking for each one on its own takes long when there are thousands. </summary>
    /// <returns> The paths by game path. Files that do not exist are left out. </returns>
    public static Dictionary<string, string> ResolveBlobPaths(string filesDirectory, IReadOnlyDictionary<string, string> fileMap)
    {
        var folder = new DirectoryInfo(filesDirectory);
        var names = folder.Exists ? folder.EnumerateFiles().Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        // Materials can name their textures with capital letters.
        var result = new Dictionary<string, string>(fileMap.Count, StringComparer.OrdinalIgnoreCase);
        // Only made if it is needed. Asking the disk for every ending of a file that is gone takes long.
        Dictionary<string, string>? namesById = null;
        foreach (var (gamePath, hash) in fileMap)
        {
            var path = GetPreferredBlobPath(filesDirectory, hash, gamePath);
            if (names.Contains(Path.GetFileName(path)))
            {
                result[gamePath] = path;
                continue;
            }

            // Some are not in the folder at all because the look is not saved, or are stored with another ending.
            var blobId = RequireBlobId(hash);
            if (UnsavedLookFiles.Find(filesDirectory, blobId) is { } unsavedPath)
            {
                result[gamePath] = unsavedPath;
                continue;
            }

            if (namesById == null)
            {
                namesById = new Dictionary<string, string>(names.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                    namesById.TryAdd(name.Split('.', 2)[0], name);
            }

            if (namesById.TryGetValue(blobId, out var stored))
                result[gamePath] = Path.Combine(filesDirectory, stored);
            else if (FoundFiles.Find(blobId) is { } foundPath)
                result[gamePath] = foundPath;
        }

        return result;
    }

    /// <summary>
    /// Leaves out the files that a look does not have anymore, or never had because they were not downloaded yet when it was
    /// saved. Returns a note about them for the user, or null if there are none.
    /// </summary>
    public static string? RemoveMissingFiles(string filesDirectory, IDictionary<string, string> fileMap)
    {
        var found = ResolveBlobPaths(filesDirectory, fileMap.AsReadOnly());
        var missing = fileMap.Keys.Where(path => !found.ContainsKey(path)).ToArray();
        if (missing.Length == 0)
            return null;
        if (missing.Length == fileMap.Count)
            throw new FileNotFoundException("The mod files of this look are missing.");

        foreach (var gamePath in missing)
            fileMap.Remove(gamePath);
        PluginLog.Warning($"Left out missing files: {string.Join(", ", missing.Take(10))}");
        return $"{missing.Length} file(s) were left out, because the look does not have them.";
    }

    private static string RequireBlobId(string value)
    {
        if (TryNormalizeBlobId(value, out var blobId))
            return blobId;

        throw new InvalidDataException("Snapshot blob identifier is not a supported content hash.");
    }

    private static bool IsManagedBlobFileName(string fileName, string blobId)
    {
        return TryGetManagedBlobId(fileName, out var fileBlobId)
               && string.Equals(fileBlobId, blobId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetManagedBlobId(string fileName, out string blobId)
    {
        var separatorIndex = fileName.IndexOf('.');
        var rawBlobId = separatorIndex < 0 ? fileName : fileName[..separatorIndex];
        if (!TryNormalizeBlobId(rawBlobId, out blobId))
            return false;

        if (separatorIndex < 0)
            return true;

        var extension = fileName[(separatorIndex + 1)..];
        return extension.Length is > 0 and <= 15 && !extension.Contains('.');
    }

    private static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return Constants.DataFileExtension;

        var ext = extension.Trim();
        if (!ext.StartsWith(".", StringComparison.Ordinal))
            ext = "." + ext;

        if (ext.Length > 16)
            return Constants.DataFileExtension;

        if (ext.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return Constants.DataFileExtension;

        return ext.ToLowerInvariant();
    }
}
