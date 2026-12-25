using Penumbra.GameData.Enums;

namespace Dellow.Services.Bodies;

internal enum BodyFitness
{
    Fits,
    Close,
    WontFit,
    Unknown
}

/// <summary> How well a piece of gear goes with the body of a character. </summary>
/// <param name="Reason"> What the difference is, for the user. </param>
internal sealed record BodyMatch(BodyFitness Fitness, string Reason)
{
    // Less than this cannot be seen.
    private const float SameDistance = 0.001f;
    // Points of a piece that nothing is known about are compared directly. Clothes press on some of them.
    private const float SameSkinDistance = 0.002f;
    // Bodies with less in common than this do not meet at the edges.
    private const float SmallestShare = 0.25f;

    /// <summary> The worst one says how the whole outfit fits. </summary>
    public static BodyMatch? GetWorst(IEnumerable<BodyMatch> matches)
        => matches.OrderBy(match => match.Fitness switch
        {
            BodyFitness.WontFit => 0,
            BodyFitness.Close => 1,
            BodyFitness.Fits => 2,
            _ => 3
        }).FirstOrDefault();

    public static BodyMatch Compare(GearBody piece, LookBody wearer)
    {
        if (!piece.HasSkin)
            return new BodyMatch(BodyFitness.Unknown, "It shows no skin, so Dellow cannot tell.");
        if (wearer.Pieces.Values.FirstOrDefault(own => own.HasSkin && own.Kind == wearer.Kind) is not { } wearerPiece)
            return new BodyMatch(BodyFitness.Unknown, "The character shows no skin to compare it with.");

        if (IsLalafell(piece.Race) != IsLalafell(wearerPiece.Race) || piece.IsFemale != wearerPiece.IsFemale)
            return new BodyMatch(BodyFitness.WontFit, "It is made for the body of another race or gender. Expect visible seams.");
        if (piece.Kind != wearer.Kind)
        {
            var (made, own) = (BodyKinds.GetName(piece.Kind, piece.IsFemale), BodyKinds.GetName(wearer.Kind, piece.IsFemale));
            // Everyone has the skin of the game, so nothing is missing.
            return piece.Kind == BodyKinds.Game
                ? new BodyMatch(BodyFitness.Close, $"Its skin is for {made}, and the character has {own}. Expect small seams.")
                : new BodyMatch(BodyFitness.WontFit,
                    $"Its skin is for {made} textures, and the character has {own}. Expect wrong skin and visible seams.");
        }

        if (piece.Parts.Count > 0)
            return GetWorst(piece.Parts.Select(part => Compare(part, wearer)))!;

        return wearer.Pieces.TryGetValue(piece.Slot, out var other)
               && BodyRecognizer.Compare(piece.Points, other.Points) is { Share: >= SmallestShare } result
            ? result.Distance <= SameSkinDistance
                ? new BodyMatch(BodyFitness.Fits, "The skin in it has the same shape as the one of the character.")
                : new BodyMatch(BodyFitness.Close, "The same kind of body in another size. Small gaps are possible.")
            : new BodyMatch(BodyFitness.Unknown,
                $"The skin textures fit ({BodyKinds.GetName(piece.Kind, piece.IsFemale)}), but Dellow does not know this body.");
    }

    private static BodyMatch Compare(BodyPart part, LookBody wearer)
    {
        if (wearer.FindPart(part.Slot) is { } own)
        {
            if (part.IsKnown && own.IsKnown && part.Shapes.Intersect(own.Shapes).Any())
                return new BodyMatch(BodyFitness.Fits, part is { IsSizeKnown: true, Shapes.Count: 1 } && own is { IsSizeKnown: true, Shapes.Count: 1 }
                    ? $"Same body and size: {part.Name}."
                    : $"The same body, as far as the skin shows it: {part.Name}.");

            var (share, distance) = BodyRecognizer.Compare(part.Shapes[0].Points, own.Shapes[0].Points);
            // Points for different races are not at the same places.
            if (share < SmallestShare || part.Shapes[0].Race != own.Shapes[0].Race)
                return CreateOther(part, own);
            if (distance <= SameDistance && part.IsSizeKnown && own.IsSizeKnown)
                return new BodyMatch(BodyFitness.Fits, $"Made for {part.Name}, which has nearly the same shape as {own.Name}.");
            return new BodyMatch(BodyFitness.Close,
                $"Made for {part.Name}, and the character has {own.Name}. Small gaps are possible at the {GetEdges(part.Slot)}.");
        }

        // The wearer hides this part, but the body mod of the others usually has all of them.
        var known = wearer.Pieces.Values.Where(piece => piece.Kind == wearer.Kind).SelectMany(piece => piece.Parts).ToArray();
        if (known.Length == 0)
            return new BodyMatch(BodyFitness.Unknown, $"Made for {part.Name}, but Dellow does not know the body of the character.");

        if (known.FirstOrDefault(other => other.Family == part.Family) is not { } relative)
            return CreateOther(part, known[0]);
        var isSame = part.Shapes.Any(shape => known.Any(other => other.Shapes.Any(item => item.Name == shape.Name)));
        return new BodyMatch(BodyFitness.Close, isSame
            ? $"Made for {part.Name}. The character has the same body, but its size is not visible there."
            : $"Made for {part.Name}, and the character has {relative.Name}, which is related. Small gaps are possible.");
    }

    private static BodyMatch CreateOther(BodyPart part, BodyPart own)
        => new(BodyFitness.WontFit,
            $"Made for {part.Name}, and the character has {own.Name}. The skin textures fit, but visible seams are likely at the {GetEdges(part.Slot)}.");

    private static string GetEdges(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Body => "neck, wrists and waist",
            EquipSlot.Legs => "waist and ankles",
            EquipSlot.Hands => "wrists",
            _ => "ankles"
        };

    private static bool IsLalafell(GenderRace race)
        => race is GenderRace.LalafellMale or GenderRace.LalafellFemale;
}
