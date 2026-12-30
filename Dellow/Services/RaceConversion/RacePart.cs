using Dellow.Features.Pmp;

namespace Dellow.Services.RaceConversion;

public enum RacePartKind
{
    Hair,
    Tail,
    Gear,
    Accessories,
    Animations
}

/// <summary> A modded part of a look that can be converted to another race on its own. </summary>
/// <param name="Key"> Stays the same when the look is read again. </param>
/// <param name="Detail"> What tells it apart from others, or nothing. </param>
/// <param name="Gear"> The models of gear and accessories. Empty for everything else. </param>
/// <param name="Paths"> The files of the look that belong to it. </param>
public sealed record RacePart(string Key, string Name, string Detail, RacePartKind Kind, IReadOnlySet<GearModel> Gear,
    IReadOnlySet<string> Paths);

/// <summary> The converted parts of a look, ready to become a mod. </summary>
/// <param name="SnapshotPath"> The temporary look with the files. </param>
/// <param name="Files"> Only the files that belong to the chosen parts, as game path and hash. </param>
/// <param name="Manipulations"> Only the changes that belong to the chosen parts, in the format of Penumbra. </param>
/// <param name="Design"> What the converted character looks like. </param>
/// <param name="Hairstyle"> The hairstyle that the hair replaces, or null if there is none. </param>
/// <param name="Tail"> The tail that the tail replaces, or null if there is none. </param>
/// <param name="Made"> The chosen parts that are in it. </param>
/// <param name="LeftOut"> The chosen parts that could not be converted. </param>
/// <param name="BoneNote"> What the user should know about the skeleton, or null. </param>
public sealed record RacePartsResult(string SnapshotPath, IReadOnlyDictionary<string, string> Files,
    IReadOnlyDictionary<string, string> Swaps, string Manipulations, string Design, RaceConversionResult Conversion,
    byte? Hairstyle, byte? Tail, IReadOnlyList<RacePart> Made, IReadOnlyList<string> LeftOut, string? BoneNote);
