using Dellow.Services.LookTools;

namespace Dellow.Services.Bodies;

/// <summary> The layouts of the skin texture, which most body mods share with others. They are at the end of the name of the skin material. </summary>
internal static class BodyKinds
{
    /// <summary> The layout of the game. Older body mods use it as well. </summary>
    public const string Game = "a";

    // Things that body mods add to the skin. They have textures of their own.
    private static readonly string[] Additions = ["pube", "pierc", "nail", "finger", "toe", "hotdog", "accessor"];

    public static bool IsAddition(string kind)
        => Array.Exists(Additions, addition => kind.Contains(addition, StringComparison.OrdinalIgnoreCase))
           // Gen3 and HRBody3 have their hair here.
           || kind.Equals("c", StringComparison.OrdinalIgnoreCase)
           || kind.Equals("h", StringComparison.OrdinalIgnoreCase);

    /// <summary> What players call the bodies with this layout. </summary>
    public static string GetName(string kind, bool isFemale)
        => (kind.ToLowerInvariant(), isFemale) switch
        {
            (Game, _) => "Gen2 or the game's own body",
            ("bibo", _) => "Bibo+",
            ("b", true) => "Gen3",
            ("b", false) => "TBSE or HRBODY",
            ("d", true) => "Bibo+ (old)",
            ("e", _) => "Androfirm",
            var (own, _) when own.EndsWith(SideTextures.Ending, StringComparison.Ordinal)
                => $"{GetName(own[..^SideTextures.Ending.Length], isFemale)}, with a picture on one side",
            _ => $"\"{kind}\""
        };
}
