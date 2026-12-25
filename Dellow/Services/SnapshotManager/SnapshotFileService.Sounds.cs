using Dellow.Common;
using Dellow.Features.Pmp;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotFileService
{
    private static bool IsSound(string gamePath)
        => gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Modded dances name their music in their animation files. Adds the sounds that are named there and are not in the
    /// look yet, and returns those that could not be found anywhere.
    /// </summary>
    private static List<string> AddAnimationSounds(SnapshotData data,
        IReadOnlyDictionary<string, string> collectionFiles, SnapshotPaths paths, Func<string, bool> isGameFile)
    {
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, hash) in data.FileReplacements)
        {
            if (!gamePath.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase)
                && !gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
                && !gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                continue;

            if (SnapshotBlobUtil.FindAnyExistingBlobPath(paths.FilesDirectory, hash) is not { } file)
                continue;

            foreach (var name in PmpFileDependencyGraph.NamedFiles(File.ReadAllBytes(file)))
                if (IsSound(name) && name.Contains('/'))
                    named.Add(GamePathUtil.Normalize(name));
        }

        var missing = new List<string>();
        foreach (var sound in named)
        {
            if (data.FileReplacements.ContainsKey(sound) || data.FileSwaps.ContainsKey(sound))
                continue;

            if (collectionFiles.TryGetValue(sound, out var source) && File.Exists(source))
            {
                var hash = PluginUtil.GetFileHash(source);
                if (SnapshotBlobUtil.FindAnyExistingBlobPath(paths.FilesDirectory, hash) == null)
                    CopyFile(source, paths.GetPreferredHashedFilePath(hash, sound));
                data.FileReplacements[sound] = hash;
                continue;
            }

            if (!isGameFile(sound))
                missing.Add(sound);
        }

        return missing;
    }
}
