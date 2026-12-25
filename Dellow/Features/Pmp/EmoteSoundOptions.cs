using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Dellow.Features.Pmp;

/// <summary>
/// Adds an option for each dance or other emote that turns its music and sounds on and off. Without its file, a sound that
/// only the mod has is silent, and a sound that the mod replaces is the one of the game again.
/// </summary>
/// <param name="files"> All exported files, also those that already belong to other options, as game path and hash. </param>
/// <param name="filesDirectory"> Where the snapshot keeps its files. </param>
public sealed partial class EmoteSoundOptions(IReadOnlyDictionary<string, string> files, string filesDirectory)
{
    private const int MaximumOptionCount = 32;
    private const int MaximumNameCount = 3;

    /// <summary> Sounds that are always on or off together, because an emote uses them all or because emotes share them. </summary>
    private sealed record SoundSet(SortedSet<string> Emotes, HashSet<string> Sounds);

    /// <param name="emoteNames"> The names of the emotes that use an animation, as far as they are known. </param>
    /// <returns> How many options were added. </returns>
    public int AddTo(PmpExportPlan plan, IReadOnlyDictionary<string, IReadOnlyList<string>> emoteNames)
    {
        var free = plan.Files.Keys.Where(path => IsSound(path) && !plan.ClaimedPaths.Contains(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (free.Count == 0)
            return 0;

        var options = FindSets(free, emoteNames).Select(set => CreateOption(plan, set))
            .OrderBy(option => option["Name"]!.ToString(), StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var chunk in options.Chunk(MaximumOptionCount))
            plan.Groups.Add(new JObject
            {
                ["Version"] = 0,
                ["Name"] = "Dance Music",
                ["Description"] = "Turns the music and sounds of each dance or emote on and off.",
                ["Priority"] = 0,
                ["Type"] = "Multi",
                ["DefaultSettings"] = (1ul << chunk.Length) - 1,
                ["Options"] = new JArray(chunk.Cast<object>().ToArray())
            });
        return options.Length;
    }

    private List<SoundSet> FindSets(HashSet<string> free, IReadOnlyDictionary<string, IReadOnlyList<string>> emoteNames)
    {
        var graph = PmpFileDependencyGraph.Build(files, filesDirectory);
        var sets = new List<SoundSet>();
        foreach (var path in files.Keys.Where(IsAnimation))
        {
            var names = emoteNames.GetValueOrDefault(path) ?? [];
            if (names.Count == 0 && !path.Contains("emote", StringComparison.OrdinalIgnoreCase))
                continue;

            var used = graph.ExpandDependencies([path]);
            var sounds = free.Where(used.Contains).ToArray();
            if (sounds.Length > 0)
                Add(names.Count > 0 ? names : [GetFileTitle(path)], sounds);
        }

        // The animation can be the one of the game, so that no file of the look names the sound.
        var found = sets.SelectMany(set => set.Sounds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var sound in free.Where(sound => !found.Contains(sound) && IsMusic(sound)))
            Add([GetFileTitle(sound)], [sound]);
        return sets;

        void Add(IEnumerable<string> names, IEnumerable<string> sounds)
        {
            var set = new SoundSet(new SortedSet<string>(names, StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(sounds, StringComparer.OrdinalIgnoreCase));
            foreach (var other in sets.Where(other => other.Sounds.Overlaps(set.Sounds) || other.Emotes.Overlaps(set.Emotes)).ToArray())
            {
                set.Emotes.UnionWith(other.Emotes);
                set.Sounds.UnionWith(other.Sounds);
                sets.Remove(other);
            }

            sets.Add(set);
        }
    }

    private static JObject CreateOption(PmpExportPlan plan, SoundSet set)
    {
        var name = string.Join(", ", set.Emotes.Take(MaximumNameCount));
        if (set.Emotes.Count > MaximumNameCount)
            name += $" and {set.Emotes.Count - MaximumNameCount} more";

        var sounds = new JObject();
        foreach (var path in set.Sounds.Order(StringComparer.OrdinalIgnoreCase))
        {
            sounds[path] = plan.GetSnapshotFile(plan.Files[path], path);
            plan.Files.Remove(path);
            plan.ClaimedPaths.Add(path);
        }

        return new JObject
        {
            ["Name"] = name,
            ["Description"] = set.Emotes.Count > MaximumNameCount ? string.Join(", ", set.Emotes) : string.Empty,
            ["Priority"] = 0,
            ["Files"] = sounds,
            ["FileSwaps"] = new JObject(),
            ["Manipulations"] = new JArray()
        };
    }

    public static bool IsAnimation(string path)
        => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase);

    private static bool IsSound(string path)
        => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);

    // Voices are not music, even if they are for emotes.
    private static bool IsMusic(string path)
        => !path.StartsWith("sound/voice/", StringComparison.OrdinalIgnoreCase) && MusicRegex().IsMatch(path);

    private static string GetFileTitle(string path)
        => PhaseRegex().Replace(Path.GetFileNameWithoutExtension(path), string.Empty);

    [GeneratedRegex("music|bgm|dance|emote", RegexOptions.IgnoreCase)]
    private static partial Regex MusicRegex();

    [GeneratedRegex("_(start|loop|end)$", RegexOptions.IgnoreCase)]
    private static partial Regex PhaseRegex();
}
