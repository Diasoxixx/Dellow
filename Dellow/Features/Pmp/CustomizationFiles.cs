using System.Text.RegularExpressions;
using Dellow.Services.LookTools;

namespace Dellow.Features.Pmp;

/// <summary> Tells the files of a character itself, such as skin, hair and eyes, from the ones of what is worn. </summary>
public static partial class CustomizationFiles
{
    /// <summary> What draws skin, hair, eyes and lashes. Clothes that show skin have materials with these as well. </summary>
    private static readonly HashSet<string> Shaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "skin.shpk", "hair.shpk", "iris.shpk", "charactertattoo.shpk", "characterocclusion.shpk"
    };

    public static bool IsShader(string name)
        => Shaders.Contains(Path.GetFileName(name));

    /// <summary> The kind of a file, such as body, hair or face, or null for one that does not belong to the character. </summary>
    public static string? GetKind(string gamePath)
    {
        if (ObjectRegex().Match(gamePath) is { Success: true } match)
            return match.Groups["kind"].Value.ToLowerInvariant();
        return FaceTextureRegex().IsMatch(gamePath) ? "face" : null;
    }

    /// <summary>
    /// Whether a file is only there for clothes, although its name is one of the body. Body mods and Dellow put such things
    /// there: nails and piercings, or skin that is made for the clothes of a single look.
    /// </summary>
    /// <param name="shaders"> The shaders that the material names. </param>
    public static bool IsMadeForGear(string gamePath, IEnumerable<string> shaders)
        => GetKind(gamePath) == "body" && gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)
           && (SideTextures.IsSeparate(gamePath) || OwnNameRegex().IsMatch(gamePath)
                                                 || (shaders.ToArray() is { Length: > 0 } known && !known.Any(IsShader)));

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/(?<kind>[a-z]+)/", RegexOptions.IgnoreCase)]
    private static partial Regex ObjectRegex();

    // The same files for every race.
    [GeneratedRegex("^chara/common/texture/(eye|decal_face)/", RegexOptions.IgnoreCase)]
    private static partial Regex FaceTextureRegex();

    [GeneratedRegex(@"_dellow\d+\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex OwnNameRegex();
}
