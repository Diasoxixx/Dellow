using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Completes the music and sounds of modded dances. The animations name them, but they do not always come with the look:
/// Penumbra uses files in the music folder of the game only from the default collection and never for a character, so sync
/// plugins do not see them and a loaded look cannot play them.
/// </summary>
/// <param name="files"> The files of the look, as game path and hash, which are changed. </param>
/// <param name="swaps"> The file swaps of the look. </param>
/// <param name="paths"> The look. </param>
/// <param name="isGameFile"> Whether the game itself has a file. </param>
public sealed partial class AnimationSounds(Dictionary<string, string> files, IReadOnlyDictionary<string, string> swaps,
    SnapshotPaths paths, Func<string, bool> isGameFile)
{
    private const string MusicFolder = "music/";
    // As long as the other one, so that everything else in the animation stays where it is.
    private const string SoundFolder = "sound/";

    private sealed record Animation(string FilePath, string Hash, HashSet<string> Sounds);

    /// <summary> A file that could be a missing sound. A higher rank is more certain. </summary>
    private readonly record struct Candidate(string FilePath, int Rank);

    private readonly List<Animation> _animations = ReadAnimations(files, paths);

    public static bool IsSound(string gamePath)
        => gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);

    public static bool IsMusic(string gamePath)
        => gamePath.StartsWith(MusicFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary> The sounds that the animations name and that neither the look nor the game has. </summary>
    public string[] GetMissing()
        => GetNamed().Where(sound => !Has(sound) && !isGameFile(sound)).ToArray();

    /// <summary> Adds the sounds that the character has in Penumbra. </summary>
    public void AddFrom(IReadOnlyDictionary<string, string> collectionFiles)
    {
        foreach (var sound in GetNamed().Where(sound => !Has(sound)))
            if (collectionFiles.TryGetValue(sound, out var source) && File.Exists(source))
                Add(sound, source);
    }

    /// <summary> Looks for the sounds that did not come with the look in the installed mods and in the saved looks. </summary>
    /// <returns> How many were found. </returns>
    public async Task<int> AddFromOwnFilesAsync(string modDirectory, string looksDirectory)
    {
        // Whether a mod replaced a song of the game cannot be seen here, only that the dance uses it.
        var wanted = GetNamed().Where(sound => !Has(sound) && (IsMusic(sound) || !isGameFile(sound)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return 0;

        var found = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(looksDirectory))
            foreach (var folder in Directory.GetDirectories(looksDirectory))
                await FindInLookAsync(folder, wanted, found).ConfigureAwait(false);
        if (Directory.Exists(modDirectory))
            foreach (var folder in Directory.GetDirectories(modDirectory))
                FindInMod(folder, wanted, found);

        foreach (var (sound, candidate) in found)
            Add(sound, candidate.FilePath);
        return found.Count;
    }

    /// <summary> Moves music that the look brings along to the sounds, where Penumbra uses the files of the character. </summary>
    public void MoveMusic()
    {
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var music in GetNamed().Where(sound => IsMusic(sound) && files.ContainsKey(sound)))
        {
            var sound = GetMovedPath(music);
            if (isGameFile(sound) || swaps.ContainsKey(sound)
                                  || (files.TryGetValue(sound, out var other)
                                      && !string.Equals(other, files[music], StringComparison.OrdinalIgnoreCase)))
                continue;

            files[sound] = files[music];
            files.Remove(music);
            moved.Add(music);
        }

        foreach (var animation in _animations.Where(animation => animation.Sounds.Overlaps(moved)))
        {
            var bytes = File.ReadAllBytes(animation.FilePath);
            Rename(bytes, moved);
            var hash = PluginUtil.GetFileHash(bytes);
            foreach (var gamePath in files.Where(file => file.Value.Equals(animation.Hash, StringComparison.OrdinalIgnoreCase)
                                                         && IsAnimation(file.Key)).Select(file => file.Key).ToArray())
            {
                if (SnapshotBlobUtil.FindAnyExistingBlobPath(paths.FilesDirectory, hash) == null)
                    WriteFile(paths.GetPreferredHashedFilePath(hash, gamePath), bytes);
                files[gamePath] = hash;
            }
        }
    }

    private IEnumerable<string> GetNamed()
        => _animations.SelectMany(animation => animation.Sounds).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private bool Has(string gamePath)
        => files.ContainsKey(gamePath) || swaps.ContainsKey(gamePath);

    private void Add(string gamePath, string source)
    {
        var hash = PluginUtil.GetFileHash(source);
        if (SnapshotBlobUtil.FindAnyExistingBlobPath(paths.FilesDirectory, hash) == null)
            WriteFile(paths.GetPreferredHashedFilePath(hash, gamePath), File.ReadAllBytes(source));
        files[gamePath] = hash;
    }

    private async Task FindInLookAsync(string folder, HashSet<string> wanted, Dictionary<string, Candidate> found)
    {
        try
        {
            var look = SnapshotPaths.From(folder);
            if (await JsonUtil.DeserializeStateAsync<SnapshotInfo>(look.SnapshotFile).ConfigureAwait(false) is not { } info)
                return;

            var hashes = info.FileReplacements.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var sound in wanted)
            {
                var hasAnimation = _animations.Any(animation => animation.Sounds.Contains(sound)
                                                                && (hashes.Contains(animation.Hash) || hashes.Contains(GetMovedHash(animation))));
                if ((info.FileReplacements.TryGetValue(sound, out var hash)
                     || (IsMusic(sound) && info.FileReplacements.TryGetValue(GetMovedPath(sound), out hash)))
                    && SnapshotBlobUtil.FindAnyExistingBlobPath(look.FilesDirectory, hash) is { } file)
                    Offer(found, sound, file, hasAnimation ? 2 : 0);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Sounds] Skipped the look in '{folder}': {ex.Message}");
        }
    }

    private void FindInMod(string folder, HashSet<string> wanted, Dictionary<string, Candidate> found)
    {
        try
        {
            if (InstalledMod.Read(folder) is not { } mod)
                return;

            var containers = mod.Containers.Select(container => PmpExportPlan.GetPaths(container, "Files").ToArray()).ToArray();
            if (!containers.Any(container => container.Any(file => wanted.Contains(file.GamePath))))
                return;

            var animations = containers.Select(container => container.Where(file => IsAnimation(file.GamePath))
                .Select(file => mod.GetFilePath(file.Target)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(FindSame).ToHashSet()).ToArray();
            foreach (var (container, own) in containers.Zip(animations))
                foreach (var (gamePath, target) in container)
                    if (wanted.Contains(gamePath) && mod.GetFilePath(target) is { } file && File.Exists(file))
                        // The option with the same dance is more likely the one that was on than another one.
                        Offer(found, gamePath, file, own.Any(animation => animation.Sounds.Contains(gamePath)) ? 3
                            : animations.Any(other => other.Any(animation => animation.Sounds.Contains(gamePath))) ? 2 : 1);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Sounds] Skipped the installed mod in '{folder}': {ex.Message}");
        }
    }

    /// <summary> The animations of the look that have the same content as a file. </summary>
    private IEnumerable<Animation> FindSame(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists)
            return [];

        var similar = _animations.Where(animation => new FileInfo(animation.FilePath).Length == info.Length).ToArray();
        if (similar.Length == 0)
            return [];

        var bytes = File.ReadAllBytes(file);
        var hash = PluginUtil.GetFileHash(bytes);
        return similar.Where(animation => animation.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
    }

    private void Offer(Dictionary<string, Candidate> found, string sound, string file, int rank)
    {
        // Many mods replace the same song of the game, so only the one with the same dance can be the right one.
        if (rank < 2 && isGameFile(sound))
            return;

        if (!found.TryGetValue(sound, out var other) || other.Rank < rank)
            found[sound] = new Candidate(file, rank);
    }

    private static string GetMovedPath(string music)
        => SoundFolder + music[MusicFolder.Length..];

    /// <summary> What the hash of an animation is after its music was moved. </summary>
    private static string GetMovedHash(Animation animation)
    {
        if (!animation.Sounds.Any(IsMusic))
            return animation.Hash;

        var bytes = File.ReadAllBytes(animation.FilePath);
        Rename(bytes, animation.Sounds.Where(IsMusic).ToHashSet(StringComparer.OrdinalIgnoreCase));
        return PluginUtil.GetFileHash(bytes);
    }

    private static void Rename(byte[] bytes, HashSet<string> moved)
    {
        // Latin1 has one character for each byte, so the places are the same.
        foreach (Match match in SoundRegex().Matches(Encoding.Latin1.GetString(bytes)))
            if (moved.Contains(match.Value))
                Encoding.ASCII.GetBytes(SoundFolder).CopyTo(bytes, match.Index);
    }

    // Files are named after their content, so what is in one never changes. Dances are often large, and every save needs all of them.
    private static readonly ConcurrentDictionary<string, HashSet<string>> KnownSounds = new(StringComparer.OrdinalIgnoreCase);

    private static List<Animation> ReadAnimations(IReadOnlyDictionary<string, string> files, SnapshotPaths paths)
    {
        var result = new List<Animation>();
        foreach (var (gamePath, hash) in files.Where(file => IsAnimation(file.Key)).DistinctBy(file => file.Value, StringComparer.OrdinalIgnoreCase))
        {
            var file = paths.ResolveHashedFilePath(hash, gamePath);
            // Empty files were not copied completely.
            if (new FileInfo(file) is not { Exists: true, Length: > 0 })
                continue;

            var sounds = KnownSounds.GetOrAdd(hash, _ => SoundRegex().Matches(Encoding.Latin1.GetString(File.ReadAllBytes(file)))
                .Select(match => match.Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (sounds.Count > 0)
                result.Add(new Animation(file, hash, sounds));
        }

        return result;
    }

    private static bool IsAnimation(string gamePath)
        => EmoteSoundOptions.IsAnimation(gamePath) || gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase);

    internal static void WriteFile(string targetPath, byte[] bytes)
    {
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(targetPath);
        try
        {
            File.WriteAllBytes(temporaryPath, bytes);
            File.Move(temporaryPath, targetPath, true);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    [GeneratedRegex(@"(sound|music|vfx|chara|bg|ui|common|shader)[a-z0-9_]*/[\x20-\x7e]*?\.scd", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SoundRegex();
}
