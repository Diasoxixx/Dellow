using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.Services.ModelViewer;

/// <summary> An animation that a character can play. </summary>
/// <param name="IsModded"> Whether the snapshot has its own file for it. </param>
/// <param name="Race"> The race that the file is for. Many races share the animations of another one. </param>
public sealed record AnimationEntry(string Name, string Group, string PapPath, bool IsModded, GenderRace Race, bool IsLoop);

/// <summary> Finds the animations that the character of a look can play. Can be used from any thread. </summary>
internal static partial class AnimationCatalog
{
    public const string PoseGroup = "Poses";
    public const string SnapshotGroup = "In this snapshot";
    private const string EmoteGroup = "Emotes";

    private static readonly (string Name, string Key)[] Poses =
    [
        ("Standing", "resident/idle"),
        .. CreatePoses("Standing pose", "pose", 7, 2), .. CreatePoses("Sitting on a chair", "s_pose", 5, 1),
        .. CreatePoses("Sitting on the ground", "j_pose", 4, 1), .. CreatePoses("Lying down", "l_pose", 3, 1)
    ];

    private static IEnumerable<(string Name, string Key)> CreatePoses(string name, string file, int count, int firstNumber)
        => Enumerable.Range(1, count).Select(i => ($"{name} {i + firstNumber - 1}", $"emote/{file}{i:D2}_loop"));

    /// <summary> The poses come first, then other files of the snapshot, then the emotes. Only has files that exist. </summary>
    public static IReadOnlyList<AnimationEntry> Read(LookFiles files, GenderRace race)
    {
        var races = race.Dependencies().ToArray();
        var emotes = files.Game.GetEmotes();
        var result = new List<AnimationEntry>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, key) in Poses)
            Add(name, PoseGroup, key, true);

        var emotesByKey = emotes.DistinctBy(emote => emote.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(emote => emote.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var path in files.Look.Files.Keys.Concat(files.Look.Swaps.Keys).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (PapRegex().Match(path) is not { Success: true } match || known.Contains(path))
                continue;

            // The game never plays files of races that this one does not share animations with.
            var owner = (GenderRace)ushort.Parse(match.Groups["race"].Value, CultureInfo.InvariantCulture);
            if (!races.Contains(owner))
                continue;

            var key = match.Groups["key"].Value;
            var emote = emotesByKey.GetValueOrDefault(key);
            var stance = match.Groups["stance"].Value;
            var name = emote != null ? GetName(emote) : key;
            if (!stance.Equals("bt_common", StringComparison.OrdinalIgnoreCase))
                name = $"{name} ({stance})";
            known.Add(path);
            result.Add(new AnimationEntry(name, SnapshotGroup, path, true, owner, emote?.IsLoop == true || IsLoop(key)));
        }

        foreach (var emote in emotes)
            Add(GetName(emote), emote.Category.Length > 0 ? emote.Category : EmoteGroup, emote.Key,
                emote.IsLoop || IsLoop(emote.Key));
        return result;

        void Add(string name, string group, string key, bool isLoop)
        {
            foreach (var candidate in races)
            {
                var path = $"chara/human/c{candidate.ToRaceCode()}/animation/a0001/bt_common/{key}.pap";
                if (!files.Exists(path))
                    continue;

                if (known.Add(path))
                    result.Add(new AnimationEntry(name, group, path, files.IsModded(path), candidate, isLoop));
                return;
            }
        }
    }

    private static bool IsLoop(string key)
        => key.EndsWith("_loop", StringComparison.OrdinalIgnoreCase) || key.EndsWith("/idle", StringComparison.OrdinalIgnoreCase);

    /// <summary> Emotes have one movement for each way that a character can be in when they start. </summary>
    private static string GetName(GameRaceData.EmoteAnimation emote)
        => emote.Index switch
        {
            0 => emote.Name,
            1 => $"{emote.Name} (start)",
            2 => $"{emote.Name} (on the ground)",
            3 => $"{emote.Name} (on a chair)",
            4 => $"{emote.Name} (upper body)",
            _ => $"{emote.Name} ({emote.Index + 1})"
        };

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/animation/a\d{4}/(?<stance>[^/]+)/(?<key>.+)\.pap$", RegexOptions.IgnoreCase)]
    private static partial Regex PapRegex();
}
