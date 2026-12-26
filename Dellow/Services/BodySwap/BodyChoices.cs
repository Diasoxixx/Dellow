using Dellow.Services.Bodies;
using Penumbra.GameData.Enums;

namespace Dellow.Services.BodySwap;

/// <param name="Sizes"> From the smallest to the largest one, as far as their names say it. </param>
/// <param name="IsRelated"> Whether it was made from the same body as the one that is there now. </param>
internal sealed record BodyModChoice(string Name, IReadOnlyList<KnownBody> Sizes, bool IsRelated);

/// <summary> The bodies that one part of a look can get. </summary>
/// <param name="Current"> What the part is made for now, or null if that is not known. </param>
/// <param name="Bodies"> Related ones are first. </param>
internal sealed record BodyPartChoices(EquipSlot Slot, BodyPart? Current, IReadOnlyList<BodyModChoice> Bodies)
{
    /// <summary> Whether there is anything other than what is there now. </summary>
    public bool CanChange { get; } = Bodies.Any(body => body.Sizes.Any(size => !IsExactly(Current, size)));

    public BodyModChoice? FindBody(string name)
        => Bodies.FirstOrDefault(body => body.Name == name);

    public KnownBody? Find(BodyTarget target)
        => FindBody(target.Name)?.Sizes.FirstOrDefault(target.Matches);

    /// <returns> Null if the part has exactly this body, so that nothing has to change. </returns>
    public BodyTarget? CreateTarget(KnownBody shape)
        => IsExactly(Current, shape) ? null : new BodyTarget(Slot, shape.Name, shape.Size);

    /// <summary> Another body in the size that is the closest one to the size that is chosen now. </summary>
    public BodyTarget? ChangeBody(BodyModChoice body, BodyTarget? target)
        => ((target == null ? null : Find(target)) ?? Current?.Shapes[0]) is { } from
            ? CreateTarget(BodySizes.FindClosest(from, body.Sizes))
            : null;

    private static bool IsExactly(BodyPart? part, KnownBody shape)
        => part is { IsSizeKnown: true, Shapes: [var only] } && only == shape;
}

/// <summary> What the gear of a look can be reshaped for. </summary>
/// <param name="Body"> The body of the look before anything is reshaped. </param>
internal sealed record BodyChoices(LookBody Body, IReadOnlyList<BodyPartChoices> Parts)
{
    public static readonly IReadOnlyList<EquipSlot> Slots = [EquipSlot.Body, EquipSlot.Legs, EquipSlot.Hands, EquipSlot.Feet];

    /// <summary> The names of the bodies that every part can get. Nothing if there is only one part. </summary>
    public IReadOnlyList<string> SharedNames { get; } = GetSharedNames(Parts);

    public BodyPartChoices? FindPart(EquipSlot slot)
        => Parts.FirstOrDefault(part => part.Slot == slot);

    /// <summary> Goes through all bodies, so only for the background. </summary>
    public static BodyChoices Create(LookBody body, IReadOnlyList<KnownBody> shapes)
        => new(body, Slots.Select(slot =>
        {
            var current = body.FindPart(slot);
            var bodies = BodySwapper.GetChoices(body, slot, shapes).GroupBy(shape => shape.Name)
                .Select(group => new BodyModChoice(group.Key, BodySizes.Sort(group.DistinctBy(shape => shape.Size)),
                    group.First().Family == current?.Family))
                .OrderByDescending(choice => choice.IsRelated).ThenBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            return new BodyPartChoices(slot, current, bodies);
        }).ToArray());

    /// <summary> What has to change for the gear to have the same body as somebody else. </summary>
    public IReadOnlyList<BodyTarget> GetTargetsFor(LookBody wearer)
        => GetFitProblem(Body, wearer) != null
            ? []
            : Parts.Where(part => !Fits(part.Current, wearer.FindPart(part.Slot)))
                .Select(part => wearer.FindPart(part.Slot) is { IsKnown: true } own
                    ? own.Shapes.Select(shape => new BodyTarget(part.Slot, shape.Name, shape.Size)).FirstOrDefault(target => part.Find(target) != null)
                    : null)
                .OfType<BodyTarget>().ToArray();

    /// <summary> Why a look cannot be reshaped for the body of somebody else, or null if at least a part of it can. </summary>
    public static string? GetFitProblem(LookBody look, LookBody wearer)
    {
        if (GetChangeProblem(look) is { } problem)
            return problem;
        if (look.Kind != wearer.Kind)
            return "The two bodies use different skin textures, so the skin would look wrong.";

        var parts = GetKnownParts(look, wearer);
        return parts.Length == 0 ? "Dellow does not know the body that it would have to fit."
            : parts.All(part => Fits(part.Current, part.Own)) ? "It is made for this body already."
            : parts.All(part => part.Current!.Shapes[0].Race != part.Own!.Shapes[0].Race) ? "The two bodies are for different races or genders."
            : null;
    }

    /// <summary> Whether all parts that are known on both are for the same body. </summary>
    public static bool FitsAlready(LookBody look, LookBody wearer)
        => GetChangeProblem(look) == null && look.Kind == wearer.Kind && GetKnownParts(look, wearer) is { Length: > 0 } parts
           && parts.All(part => Fits(part.Current, part.Own));

    private static (BodyPart? Current, BodyPart? Own)[] GetKnownParts(LookBody look, LookBody wearer)
        => Slots.Select(slot => (Current: look.FindPart(slot), Own: wearer.FindPart(slot)))
            .Where(part => part is { Current.IsKnown: true, Own.IsKnown: true }).ToArray();

    /// <summary> Why nothing about the body of a look can be changed, or null if it can. </summary>
    public static string? GetChangeProblem(LookBody look)
        => look.IsLalafell ? BodySwapper.LalafellProblem
            : Slots.Any(slot => look.FindPart(slot) is { IsKnown: true }) ? null
            : "Dellow does not know the body that this gear is made for.";

    private static bool Fits(BodyPart? part, BodyPart? own)
        => part != null && own != null && part.Shapes.Intersect(own.Shapes).Any();

    private static string[] GetSharedNames(IReadOnlyList<BodyPartChoices> parts)
    {
        var changeable = parts.Where(part => part.CanChange).ToArray();
        return changeable.Length < 2
            ? []
            : changeable[0].Bodies.Select(body => body.Name).Where(name => changeable.All(part => part.FindBody(name) != null)).ToArray();
    }
}
