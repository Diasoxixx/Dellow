namespace Dellow.Services.SnapshotManager;

public sealed class LiveSnapshotDataBuilder
{
    public SnapshotData Build(SnapshotLiveState state, IReadOnlyDictionary<string, HashSet<string>> resourcePaths,
        Action<float>? progress = null)
    {
        PluginLog.Debug($"Building snapshot from live data for: {state.CharacterName}");
        var newFileReplacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var newFileSwaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resolvedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashes = FileHashes.Get(resourcePaths.Keys, progress);

        foreach (var (resolvedPath, gamePaths) in resourcePaths)
        {
            if (!hashes.TryGetValue(resolvedPath, out var hash))
            {
                if (!Path.IsPathRooted(resolvedPath))
                    foreach (var gamePath in gamePaths)
                        if (!string.Equals(gamePath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                            newFileSwaps[gamePath] = resolvedPath;
                continue;
            }

            resolvedPaths[hash] = resolvedPath;
            foreach (var gamePath in gamePaths) newFileReplacements[gamePath] = hash;
        }

        return new SnapshotData(state.Glamourer, state.Customize, state.Manipulation, newFileReplacements,
            newFileSwaps, resolvedPaths);
    }
}
