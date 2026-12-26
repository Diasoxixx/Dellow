using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Pmp;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Completes the effects of modded emotes. The animations name them, but the game only loads them once the emote is used, so
/// a look that was saved while the character stood around does not have them.
/// </summary>
public static partial class AnimationEffects
{
    // Files are named after their content, so what is in one never changes.
    private static readonly ConcurrentDictionary<string, string[]> KnownNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Adds the effects that the character has in Penumbra, and their pictures. </summary>
    /// <param name="files"> The files of the look, as game path and hash, which are changed. </param>
    /// <returns> How many were added. </returns>
    public static int AddFrom(IReadOnlyDictionary<string, string> collectionFiles, Dictionary<string, string> files,
        IReadOnlyDictionary<string, string> swaps, SnapshotPaths paths)
    {
        var count = 0;
        var pending = new Queue<(string GamePath, string Hash)>(files.Where(file => NamesEffects(file.Key))
            .DistinctBy(file => file.Value, StringComparer.OrdinalIgnoreCase).Select(file => (file.Key, file.Value)));
        while (pending.TryDequeue(out var file))
            foreach (var name in GetNames(paths, file.GamePath, file.Hash))
            {
                if (files.ContainsKey(name) || swaps.ContainsKey(name) || !collectionFiles.TryGetValue(name, out var source) || !File.Exists(source))
                    continue;

                var hash = files[name] = PluginUtil.GetFileHash(source);
                if (SnapshotBlobUtil.FindAnyExistingBlobPath(paths.FilesDirectory, hash) == null)
                    AnimationSounds.WriteFile(paths.GetPreferredHashedFilePath(hash, name), File.ReadAllBytes(source));
                ++count;
                if (NamesEffects(name))
                    pending.Enqueue((name, hash));
            }

        return count;
    }

    private static bool NamesEffects(string gamePath)
        => EmoteSoundOptions.IsAnimation(gamePath) || gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase);

    private static string[] GetNames(SnapshotPaths paths, string gamePath, string hash)
    {
        var path = paths.ResolveHashedFilePath(hash, gamePath);
        // Empty files were not copied completely.
        return new FileInfo(path) is { Exists: true, Length: > 0 }
            ? KnownNames.GetOrAdd(hash, _ => NameRegex().Matches(Encoding.Latin1.GetString(File.ReadAllBytes(path)))
                .Select(match => GamePathUtil.Normalize(match.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
            : [];
    }

    [GeneratedRegex(@"(vfx|chara|bg|bgcommon|ui|common)/[\x20-\x7e]*?\.(avfx|atex)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
