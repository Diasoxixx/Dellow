using Newtonsoft.Json.Linq;

namespace Dellow.Services.LookCards;

/// <summary> Names saved versions after what is new in them, until someone gives them a name of their own. </summary>
public static class LookVersionNames
{
    private const string First = "First version";
    private const string Other = "New version";
    private const string Start = "New ";
    private const string Outfit = "outfit";
    private const string Dyes = "dyes";
    private const string Character = "character";
    private const string Mods = "mods";
    private const string CustomizePlus = "Customize+";

    // With more new pieces than this, it is another outfit.
    private const int MostPieces = 2;

    private static readonly (string Slot, string Name)[] Pieces =
    [
        ("Head", "head"), ("Body", "body"), ("Hands", "hands"), ("Legs", "legs"), ("Feet", "feet"), ("Ears", "earrings"),
        ("Neck", "necklace"), ("Wrists", "bracelets"), ("RFinger", "ring"), ("LFinger", "ring"), ("MainHand", "weapon"), ("OffHand", "weapon")
    ];

    // Names that older versions of Dellow gave.
    private static readonly string[] OldStarts = ["Glamourer Update - ", "Files Update - ", "Customize+ Update - "];

    private static readonly HashSet<string> KnownParts =
        [.. Pieces.Select(piece => piece.Name), "glasses", Outfit, Dyes, Character, Mods, CustomizePlus];

    /// <param name="before"> The version before, or null for the first one. </param>
    /// <param name="hasNewMods"> Whether other mod files belong to it. </param>
    public static string Create(string? before, string after, bool hasNewMods, bool hasNewProfile)
    {
        if (before == null)
            return First;

        var parts = new List<string>();
        if (GlamourerDesignUtil.TryDecodeDesignJson(before, out var old) && GlamourerDesignUtil.TryDecodeDesignJson(after, out var current)
            && old != null && current != null)
            AddDesign(parts, old, current);
        // Another piece brings its own files.
        if (hasNewMods && !parts.Any(part => part is not (Dyes or Character)))
            parts.Add(Mods);
        if (hasNewProfile)
            parts.Add(CustomizePlus);
        return parts.Count == 0 ? Other
            : parts.Count == 1 ? Start + parts[0]
            : $"{Start}{string.Join(", ", parts.SkipLast(1))} and {parts[^1]}";
    }

    /// <summary> Whether nobody chose this name. </summary>
    public static bool IsAutomatic(string? name)
        => string.IsNullOrWhiteSpace(name) || name is First or Other || OldStarts.Any(start => name.StartsWith(start, StringComparison.Ordinal))
           || (name.StartsWith(Start, StringComparison.Ordinal)
               && name[Start.Length..].Split([", ", " and "], StringSplitOptions.None).All(KnownParts.Contains));

    private static void AddDesign(List<string> parts, JObject old, JObject current)
    {
        var pieces = Pieces.Where(piece => HasChanged($"Equipment.{piece.Slot}.ItemId")).Select(piece => piece.Name).Distinct().ToList();
        if (HasChanged("Bonus.Glasses.BonusId"))
            pieces.Add("glasses");
        parts.AddRange(pieces.Count > MostPieces ? [Outfit] : pieces);
        // New pieces come with other dyes.
        if (pieces.Count == 0 && (HasChanged("Materials") || Pieces.Any(piece => HasChanged($"Equipment.{piece.Slot}.Stain")
                || HasChanged($"Equipment.{piece.Slot}.Stain2"))))
            parts.Add(Dyes);
        if ((old["Customize"] as JObject)?.Properties().Any(property => property.Name != "Wetness" && property.Value is JObject
                && HasChanged($"Customize.{property.Name}.Value")) == true || HasChanged("Parameters"))
            parts.Add(Character);

        bool HasChanged(string path)
            => !JToken.DeepEquals(old.SelectToken(path) ?? JValue.CreateNull(), current.SelectToken(path) ?? JValue.CreateNull());
    }
}
