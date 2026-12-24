namespace Dellow.Common.Utilities;

public static class FileMapUtil
{
    public static Dictionary<string, string> ResolveFileMap(SnapshotInfo snapshotInfo, string? fileMapId)
    {
        if (TryResolveFileMap(snapshotInfo, fileMapId, out var resolved))
            return resolved;

        ValidateFileMap(snapshotInfo.FileReplacements);
        return GamePathUtil.NormalizeFileMap(snapshotInfo.FileReplacements);
    }

    public static Dictionary<string, string> ResolveFileSwaps(SnapshotInfo snapshotInfo, string? fileMapId)
    {
        if (TryResolveFileSwaps(snapshotInfo, fileMapId, out var resolved))
            return resolved;

        var fileSwaps = snapshotInfo.FileSwaps ?? new Dictionary<string, string>();
        ValidateFileSwaps(fileSwaps);
        return GamePathUtil.NormalizeFileSwaps(fileSwaps);
    }

    public static bool TryResolveFileSwaps(SnapshotInfo snapshotInfo, string? fileMapId,
        out Dictionary<string, string> resolved)
    {
        resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetChain(snapshotInfo, fileMapId, out var chain))
            return false;

        // Old looks have their swaps only outside the history.
        var hasHistory = chain.Exists(entry => entry.FileSwapChanges != null);
        var hasChanges = snapshotInfo.FileMaps.Exists(entry => entry.FileSwapChanges?.Count > 0);
        if (!hasHistory || (!hasChanges && snapshotInfo.FileSwaps?.Count > 0))
            return false;

        foreach (var entry in chain)
            if (entry.FileSwapChanges != null)
                ApplyChanges(resolved, entry.FileSwapChanges, true);
        return true;
    }

    public static string ResolveManipulation(SnapshotInfo snapshotInfo, string? fileMapId)
    {
        if (snapshotInfo.FileMaps == null || snapshotInfo.FileMaps.Count == 0 || string.IsNullOrEmpty(fileMapId))
            return snapshotInfo.ManipulationString ?? string.Empty;

        var entry = snapshotInfo.FileMaps.FirstOrDefault(m =>
            string.Equals(m.Id, fileMapId, StringComparison.OrdinalIgnoreCase));
        if (entry?.ManipulationString != null)
            return entry.ManipulationString;

        return snapshotInfo.ManipulationString ?? string.Empty;
    }

    public static bool TryResolveFileMap(
        SnapshotInfo snapshotInfo,
        string? fileMapId,
        out Dictionary<string, string> resolved)
    {
        resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetChain(snapshotInfo, fileMapId, out var chain))
            return false;

        foreach (var entry in chain)
            ApplyChanges(resolved, entry.Changes);
        return true;
    }

    public static Dictionary<string, string> CalculateChanges(
        IReadOnlyDictionary<string, string> currentMap,
        IReadOnlyDictionary<string, string> incoming,
        bool includeRemovals)
    {
        var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (gamePath, hash) in incoming)
            if (!currentMap.TryGetValue(gamePath, out var existing) ||
                !string.Equals(existing, hash, StringComparison.OrdinalIgnoreCase))
                changes[gamePath] = hash;

        if (includeRemovals)
            foreach (var gamePath in currentMap.Keys)
                if (!incoming.ContainsKey(gamePath))
                    changes[gamePath] = string.Empty;

        return changes;
    }

    /// <summary> Creates the first entry of the file-map history. It is empty for a look without mods. </summary>
    public static void CreateBaseMapIfMissing(SnapshotInfo snapshotInfo, IDictionary<string, string> baseMap,
        IDictionary<string, string> baseFileSwaps, DateTime now)
    {
        if (snapshotInfo.FileMaps.Exists(entry =>
                string.Equals(entry.Id, snapshotInfo.CurrentFileMapId, StringComparison.OrdinalIgnoreCase)))
            return;

        var baseId = Guid.NewGuid().ToString("N");
        snapshotInfo.FileMaps.Add(new FileMapEntry
        {
            Id = baseId,
            BaseId = null,
            Changes = new Dictionary<string, string>(baseMap, StringComparer.OrdinalIgnoreCase),
            FileSwapChanges = new Dictionary<string, string>(baseFileSwaps, StringComparer.OrdinalIgnoreCase),
            Timestamp = now.ToString("o", CultureInfo.InvariantCulture),
            ManipulationString = snapshotInfo.ManipulationString
        });
        snapshotInfo.CurrentFileMapId = baseId;
    }

    /// <summary> Gets the entry with the id and all entries that it is based on, with the oldest one first. </summary>
    private static bool TryGetChain(SnapshotInfo snapshotInfo, string? fileMapId, out List<FileMapEntry> chain)
    {
        chain = [];
        if (snapshotInfo.FileMaps == null || snapshotInfo.FileMaps.Count == 0 || string.IsNullOrEmpty(fileMapId))
            return false;

        var mapIndex = snapshotInfo.FileMaps.ToDictionary(m => m.Id, m => m, StringComparer.OrdinalIgnoreCase);
        if (!mapIndex.TryGetValue(fileMapId, out var entry))
            return false;

        var visited = new HashSet<FileMapEntry>();
        while (true)
        {
            if (!visited.Add(entry))
                throw new InvalidDataException("The file-map history is based on itself.");

            chain.Add(entry);
            if (string.IsNullOrEmpty(entry.BaseId))
                break;
            if (!mapIndex.TryGetValue(entry.BaseId, out var baseEntry))
                throw new InvalidDataException($"File-map history base '{entry.BaseId}' is missing.");
            entry = baseEntry;
        }

        chain.Reverse();
        return true;
    }

    private static void ApplyChanges(Dictionary<string, string> target, IReadOnlyDictionary<string, string> changes,
        bool normalizeValues = false)
    {
        foreach (var (rawGamePath, rawValue) in changes)
        {
            var gamePath = GamePathUtil.Normalize(rawGamePath);
            if (string.IsNullOrEmpty(gamePath))
                throw new InvalidDataException($"File-map history contains an invalid game path: '{rawGamePath}'.");

            var value = normalizeValues ? GamePathUtil.Normalize(rawValue) : rawValue?.Trim();
            if (!normalizeValues && !string.IsNullOrEmpty(value)
                                 && !SnapshotBlobUtil.TryNormalizeBlobId(value, out value))
                throw new InvalidDataException($"File-map history contains an invalid content hash for '{gamePath}'.");
            if (normalizeValues && !string.IsNullOrWhiteSpace(rawValue) && string.IsNullOrEmpty(value))
                throw new InvalidDataException($"File-map history contains an invalid swap path for '{gamePath}'.");

            if (string.IsNullOrEmpty(value))
                target.Remove(gamePath);
            else
                target[gamePath] = value;
        }
    }

    private static void ValidateFileMap(IReadOnlyDictionary<string, string> fileMap)
    {
        foreach (var (gamePath, hash) in fileMap)
            if (string.IsNullOrEmpty(GamePathUtil.Normalize(gamePath))
                || !SnapshotBlobUtil.TryNormalizeBlobId(hash, out _))
                throw new InvalidDataException($"Snapshot contains an invalid file mapping for '{gamePath}'.");
    }

    private static void ValidateFileSwaps(IReadOnlyDictionary<string, string> fileSwaps)
    {
        foreach (var (gamePath, swapPath) in fileSwaps)
            if (string.IsNullOrEmpty(GamePathUtil.Normalize(gamePath))
                || string.IsNullOrEmpty(GamePathUtil.Normalize(swapPath)))
                throw new InvalidDataException($"Snapshot contains an invalid file swap for '{gamePath}'.");
    }
}
