namespace Dellow.Services.SnapshotManager;

public sealed class PenumbraCollectionSnapshotDataBuilder
{
    public SnapshotData Build(SnapshotLiveState state, IReadOnlyDictionary<string, string> collectionFiles,
        Action<float>? progress = null)
    {
        PluginLog.Debug($"Building snapshot from Penumbra collection cache for: {state.CharacterName}");

        var newFileReplacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var newFileSwaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resolvedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashes = FileHashes.Get(collectionFiles.Values.Where(path => !string.IsNullOrWhiteSpace(path)), progress);

        foreach (var (gamePath, filePath) in collectionFiles)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                continue;

            if (!hashes.TryGetValue(filePath, out var hash))
            {
                if (!Path.IsPathRooted(filePath)
                    && !string.Equals(gamePath, filePath, StringComparison.OrdinalIgnoreCase))
                    newFileSwaps[gamePath] = filePath;
                continue;
            }

            resolvedPaths[hash] = filePath;
            newFileReplacements[gamePath] = hash;
        }

        return new SnapshotData(state.Glamourer, state.Customize, state.Manipulation, newFileReplacements, newFileSwaps,
            resolvedPaths);
    }
}
