using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.Services.ModelViewer;

/// <summary> An animation that a character can play. </summary>
/// <param name="IsModded"> Whether the snapshot has its own file for it. </param>
/// <param name="Race"> The race that the file is for. Many races share the animations of another one. </param>
/// <param name="IsPoseOrEmote"> False for walking, fighting and the like, which only mods add to the list. </param>
public sealed record AnimationEntry(string Name, string Group, string PapPath, bool IsModded, GenderRace Race, bool IsLoop, bool IsPoseOrEmote = true);

/// <summary> Finds the animations that the character of a look can play. Can be used from any thread. </summary>
internal static partial class AnimationCatalog
{
    public const string PoseGroup = "Poses";
    public const string SnapshotGroup = "In this snapshot";
    private const string EmoteGroup = "Emotes";
    public const string ResidentIdleKey = "resident/idle";
    public const string IdleKey = "normal/idle";

    private static readonly (string Name, string Key)[] Poses =
    [
        ("Standing", ResidentIdleKey),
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
            result.Add(new AnimationEntry(name, SnapshotGroup, path, true, owner, emote?.IsLoop == true || IsLoop(key),
                // Some belong to an emote or a pose without being named by the game, such as how a pose starts.
                emote != null || key.StartsWith("emote", StringComparison.OrdinalIgnoreCase)));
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

    /// <summary> The file that says what happens at which time of an animation, or null for one that has none. </summary>
    public static string? GetTimelinePath(string papPath)
        => PapRegex().Match(papPath) is { Success: true } match
            ? $"chara/action/{(match.Groups["key"].Value is var key && key.Equals(ResidentIdleKey, StringComparison.OrdinalIgnoreCase) ? IdleKey : key)}.tmb"
            : null;

    /// <summary>
    /// The movement that the game plays for a file. Most files only have one, but the one for standing also has others, such
    /// as for being hit, in no order that can be relied on. The timeline of the game names the right one.
    /// </summary>
    /// <param name="names"> The movements in the file. </param>
    /// <param name="read"> Reads a file of the look or the game. </param>
    public static string? ChooseMovement(string papPath, IReadOnlyList<string> names, Func<string, byte[]?> read)
    {
        if (names.Count < 2 || PapRegex().Match(papPath) is not { Success: true } match)
            return names.FirstOrDefault();

        var key = match.Groups["key"].Value;
        var isIdle = key.Equals(ResidentIdleKey, StringComparison.OrdinalIgnoreCase);
        if (read(GetTimelinePath(papPath)!) is { } timeline)
        {
            var named = names.Select(name => (Name: name, Place: FindName(timeline, name))).Where(name => name.Place >= 0)
                .OrderBy(name => name.Place).Select(name => name.Name).FirstOrDefault();
            if (named != null)
                return named;
        }

        return (isIdle ? names.FirstOrDefault(name => IdleNameRegex().IsMatch(name)) : null) ?? names[0];
    }

    /// <summary> Where a whole name is in a file, or -1. Names end with a zero. </summary>
    private static int FindName(ReadOnlySpan<byte> data, string name)
    {
        if (name.Length == 0)
            return -1;

        var wanted = Encoding.ASCII.GetBytes($"{name}\0");
        for (var start = 0; data[start..].IndexOf(wanted) is var offset and >= 0;)
        {
            var place = start + offset;
            if (place == 0 || data[place - 1] is <= (byte)' ' or >= 0x7F)
                return place;
            start = place + 1;
        }

        return -1;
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

    [GeneratedRegex("_id0($|_)", RegexOptions.IgnoreCase)]
    private static partial Regex IdleNameRegex();

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/animation/a\d{4}/(?<stance>[^/]+)/(?<key>.+)\.pap$", RegexOptions.IgnoreCase)]
    private static partial Regex PapRegex();
}
