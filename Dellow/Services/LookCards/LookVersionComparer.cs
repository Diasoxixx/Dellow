using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Dellow.Services.LookCards;

/// <summary> One saved version of a look, with everything that can be compared. </summary>
/// <param name="Design"> The look as Glamourer has it, or null if it cannot be read. </param>
/// <param name="Pieces"> The gear that can be seen. </param>
/// <param name="Files"> The content hash of each modded file by its path in the game. </param>
/// <param name="Swaps"> The files of the game that are used for others. </param>
/// <param name="Profile"> The Customize+ profile, or an empty text without one. </param>
public sealed record LookVersion(JObject? Design, IReadOnlyList<LookCardPiece> Pieces, IReadOnlyDictionary<string, string> Files,
    IReadOnlyDictionary<string, string> Swaps, string Profile);

/// <summary> Says in a few lines what is different between two versions of a look. </summary>
public static partial class LookVersionComparer
{
    // The first one that fits decides.
    private static readonly (string Name, Regex Paths)[] ModKinds =
    [
        ("Head", GearRegex("met")), ("Body", GearRegex("top")), ("Hands", GearRegex("glv")), ("Legs", GearRegex("dwn")), ("Feet", GearRegex("sho")),
        ("Accessories", new Regex("^chara/accessory/", RegexOptions.IgnoreCase)),
        ("Other gear", new Regex("^chara/equipment/", RegexOptions.IgnoreCase)),
        ("Weapons", new Regex("^chara/(weapon|demihuman)/", RegexOptions.IgnoreCase)),
        ("Hair", new Regex("^chara/human/c[0-9]{4}/obj/hair/", RegexOptions.IgnoreCase)),
        ("Face", new Regex("^chara/human/c[0-9]{4}/obj/(face|zear)/|^chara/common/texture/(eye|catchlight|decal_face)", RegexOptions.IgnoreCase)),
        ("Tail", new Regex("^chara/human/c[0-9]{4}/obj/tail/", RegexOptions.IgnoreCase)),
        ("Skin", new Regex("^chara/(human/c[0-9]{4}/obj/body|bibo|common/texture)", RegexOptions.IgnoreCase)),
        ("Animations", new Regex("[.](pap|tmb)$|^chara/human/c[0-9]{4}/(animation|skeleton)/", RegexOptions.IgnoreCase)),
        ("Sounds and effects", new Regex("^(sound|vfx|bgcommon|music)/|[.](scd|avfx|atex)$", RegexOptions.IgnoreCase)),
        ("Other files", new Regex(string.Empty))
    ];

    /// <returns> One line for each kind of change. Empty if both versions are the same. </returns>
    public static IReadOnlyList<string> Compare(LookVersion before, LookVersion after)
    {
        var result = new List<string>();
        AddPieces(result, before.Pieces, after.Pieces);
        if (HasChanged(before, after, "Materials"))
            result.Add("Advanced dyes changed.");
        AddCustomizations(result, before, after);
        AddMods(result, before, after);
        if (before.Profile != after.Profile)
            result.Add(before.Profile.Length == 0 ? "Customize+ was turned on."
                : after.Profile.Length == 0 ? "Customize+ was turned off."
                : "The Customize+ profile changed.");
        return result;
    }

    private static void AddPieces(List<string> result, IReadOnlyList<LookCardPiece> before, IReadOnlyList<LookCardPiece> after)
    {
        // Two different rings have the same slot name.
        foreach (var slot in before.Concat(after).Select(piece => piece.Slot).Distinct())
        {
            var (old, current) = (before.Where(piece => piece.Slot == slot).ToList(), after.Where(piece => piece.Slot == slot).ToList());
            foreach (var piece in current.ToArray())
                if (old.FindIndex(other => other.Name == piece.Name && GetDyes(other) == GetDyes(piece)) is var index and >= 0)
                {
                    old.RemoveAt(index);
                    current.Remove(piece);
                }

            for (var i = 0; i < Math.Max(old.Count, current.Count); ++i)
                result.Add(i >= old.Count ? $"{slot}: {current[i].Name} was put on."
                    : i >= current.Count ? $"{slot}: {old[i].Name} was taken off."
                    : old[i].Name == current[i].Name ? $"{slot}: {current[i].Name} was dyed, from {GetDyes(old[i])} to {GetDyes(current[i])}."
                    : $"{slot}: {current[i].Name} instead of {old[i].Name}.");
        }
    }

    private static string GetDyes(LookCardPiece piece)
        => piece.Dyes.Count == 0 ? "no dye" : string.Join(" and ", piece.Dyes.Select(dye => dye.Name));

    private static void AddCustomizations(List<string> result, LookVersion before, LookVersion after)
    {
        if (GetChangedTraits(before, after) is { Count: > 0 } names)
            result.Add($"Character: {string.Join(", ", names)}.");
    }

    /// <summary> What is different about the character itself, such as "hairstyle". </summary>
    internal static IReadOnlyList<string> GetChangedTraits(LookVersion before, LookVersion after)
    {
        if (before.Design?["Customize"] is not JObject old || after.Design?["Customize"] is not JObject current)
            return [];

        var names = old.Properties().Concat(current.Properties()).Select(property => property.Name).Distinct()
            .Where(name => name != "Wetness" && (old[name] ?? current[name]) is JObject && !JToken.DeepEquals(GetValue(old, name), GetValue(current, name)))
            .Select(GetReadableName).ToList();
        if (HasChanged(before, after, "Parameters"))
            names.Add("advanced colors");
        return names.Distinct().ToArray();

        static JToken? GetValue(JObject customize, string name)
            => (customize[name] as JObject)?["Value"];
    }

    /// <summary> "FacialFeature3" is "facial feature". </summary>
    private static string GetReadableName(string name)
        => WordStartRegex().Replace(name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9'), " ").ToLowerInvariant();

    /// <summary> Sorts files by what they change on a character. </summary>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Paths)> GetKinds(IEnumerable<string> gamePaths)
        => gamePaths.GroupBy(path => Array.FindIndex(ModKinds, kind => kind.Paths.IsMatch(path))).OrderBy(group => group.Key)
            .Select(group => (ModKinds[group.Key].Name.ToLowerInvariant(), (IReadOnlyList<string>)group.ToArray())).ToArray();

    private static void AddMods(List<string> result, LookVersion before, LookVersion after)
    {
        var (old, current) = (GetAllFiles(before), GetAllFiles(after));
        var changed = old.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(path => !string.Equals(old.GetValueOrDefault(path), current.GetValueOrDefault(path), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (changed.Length == 0)
            return;

        var kinds = GetKinds(changed).Select(kind => $"{kind.Name} ({GetKindOfChange(kind.Paths)})");
        result.Add($"Mods: {string.Join(", ", kinds)}.");

        string GetKindOfChange(IReadOnlyList<string> paths)
            => paths.All(path => !old.ContainsKey(path)) ? "new" : paths.All(path => !current.ContainsKey(path)) ? "gone" : "changed";
    }

    /// <summary> What every changed path in the game leads to. </summary>
    internal static Dictionary<string, string> GetAllFiles(LookVersion version)
        => version.Swaps.Concat(version.Files).DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);

    internal static bool HasChanged(LookVersion before, LookVersion after, string part)
        => before.Design != null && after.Design != null && !JToken.DeepEquals(before.Design[part] ?? new JObject(), after.Design[part] ?? new JObject());

    private static Regex GearRegex(string slot)
        => new($"^chara/equipment/e[0-9]{{4}}/.*_{slot}[_.]", RegexOptions.IgnoreCase);

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordStartRegex();
}
