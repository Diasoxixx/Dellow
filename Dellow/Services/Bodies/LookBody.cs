using Dalamud.Utility;
using Penumbra.GameData.Enums;

namespace Dellow.Services.Bodies;

/// <summary> The body in one piece of gear, or the bare body if nothing is worn there. </summary>
/// <param name="Kind"> The layout of its skin texture, or nothing if it shows no skin. See <see cref="BodyKinds"/>. </param>
/// <param name="PointCount"> How much of the skin is visible. </param>
/// <param name="Points"> Only there if none of the parts is known. See <see cref="BodyPoints"/>. </param>
/// <param name="Parts"> The parts of the body that Dellow knows. </param>
internal sealed record GearBody(EquipSlot Slot, string PieceName, GenderRace Race, bool IsFemale, string Kind,
    int PointCount, IReadOnlyDictionary<uint, Vector3> Points, IReadOnlyList<BodyPart> Parts)
{
    public bool HasSkin
        => Kind.Length > 0 && PointCount >= BodyRecognizer.SmallestPointCount;

    /// <summary> The body and its size, as far as they are known. </summary>
    public string Description
        => !HasSkin ? "Shows no skin"
            : Parts.Count == 0 ? $"Unknown, made for {BodyKinds.GetName(Kind, IsFemale)} textures"
            : string.Join(", ", OrderedParts.Select(part => part.Name).Distinct()).FirstCharToUpper();

    /// <summary> The part that belongs to the slot is first. </summary>
    private IEnumerable<BodyPart> OrderedParts
        => Parts.OrderBy(part => part.Slot != Slot).ThenBy(part => part.Slot);
}

/// <summary> The body of a character, from all that it wears. </summary>
internal sealed record LookBody(IReadOnlyDictionary<EquipSlot, GearBody> Pieces)
{
    /// <summary> The layout of most of the skin. The game's own one only counts if there is no other. </summary>
    public string Kind { get; } = Pieces.Values.Where(piece => piece.HasSkin).GroupBy(piece => piece.Kind)
        .OrderBy(group => group.Key == BodyKinds.Game).ThenByDescending(group => group.Sum(piece => piece.PointCount))
        .FirstOrDefault()?.Key ?? string.Empty;

    /// <summary> Whether the character is a Lalafell. Their bodies and gear are never reshaped. </summary>
    public bool IsLalafell
        => Pieces.Values.Any(piece => piece.Race is GenderRace.LalafellMale or GenderRace.LalafellFemale);

    /// <summary> The body for a slot. If the piece there does not show it, a dress may have it. </summary>
    public BodyPart? FindPart(EquipSlot slot)
        => Pieces.Values.Where(piece => piece.Kind == Kind).OrderBy(piece => piece.Slot != slot)
            .SelectMany(piece => piece.Parts).FirstOrDefault(part => part.Slot == slot);

    public string Description
    {
        get
        {
            var parts = new[] { FindPart(EquipSlot.Body), FindPart(EquipSlot.Legs) }.OfType<BodyPart>().ToArray();
            return parts.Length > 0 ? string.Join(" and ", parts.Select(part => part.Name).Distinct())
                : Pieces.Values.FirstOrDefault(piece => piece.HasSkin && piece.Kind == Kind) is { } piece
                    ? $"an unknown body for {BodyKinds.GetName(piece.Kind, piece.IsFemale)} textures"
                    : "no visible skin";
        }
    }
}
