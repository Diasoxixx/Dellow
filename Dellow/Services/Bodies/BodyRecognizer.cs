using Penumbra.GameData.Enums;

namespace Dellow.Services.Bodies;

/// <summary> A part of a body that is in a piece of gear. </summary>
/// <param name="Shapes"> The closest ones. More than one if what is left of the skin is the same in all of them. </param>
/// <param name="Distance"> How far the points are from the closest one on average, in meters. </param>
/// <param name="SameShare"> How many of the points are exactly where the closest one has them. </param>
internal sealed record BodyPart(EquipSlot Slot, IReadOnlyList<KnownBody> Shapes, float Distance, float SameShare)
{
    // Creators move some of the skin, for example below tight clothes.
    private const float LargestSizeDistance = 0.0012f;
    // Bodies that were made from each other have about half of their points in common.
    private const float SmallestSameShare = 0.6f;

    /// <summary> Whether it is one of the shapes, and not only a body that was made from the same one. </summary>
    public bool IsKnown
        => IsSizeKnown || SameShare >= SmallestSameShare;

    public bool IsSizeKnown
        => Distance <= LargestSizeDistance;

    public string Family
        => Shapes[0].Family;

    /// <summary> What it is, as far as that is certain. </summary>
    public string Name
    {
        get
        {
            if (!IsKnown)
                return $"a body like {Shapes[0].Name}";

            var names = Shapes.GroupBy(shape => shape.Name).ToArray();
            if (names.Length > 1)
                return names.Length == 2 ? $"{names[0].Key} or {names[1].Key}" : $"{names[0].Key}, {names[1].Key} or similar";
            if (names[0].Count() > 1 || Shapes[0].Size.Length == 0)
                return names[0].Key;

            return IsSizeKnown ? Shapes[0].FullName : $"{names[0].Key} (close to {Shapes[0].Size})";
        }
    }
}

/// <summary> Finds out which body mod the skin in gear is from. </summary>
internal sealed class BodyRecognizer(IReadOnlyList<KnownBody> shapes)
{
    public const int SmallestPointCount = 20;
    // Bodies that were made from another one keep more of its points than this, and others only a few at the edges.
    private const float SmallestShare = 0.25f;
    // One bad point does not count more than this.
    private const float LargestDistance = 0.01f;
    // Bodies with other points are less likely, even if the ones that they have are close.
    private const float MissingDistance = 0.005f;
    // Another kind of body can have some points at the same places on the texture by chance. They are far from each other.
    public const float LargestAverageDistance = 0.006f;
    // The file and other programs round the points.
    private const float SamePointDistance = 0.0003f;
    // Bodies that are closer to each other than this cannot be told apart.
    private const float SameDistance = 0.0001f;

    /// <summary> All bodies that are known. </summary>
    public IReadOnlyList<KnownBody> Shapes
        => shapes;

    /// <summary> Whether there are bodies that were made for a race itself, such as HRBody3 for Roegadyn. </summary>
    public bool HasBodiesFor(GenderRace race)
        => shapes.Any(shape => shape.Race == race);

    /// <summary> The parts of the body in some skin. A dress has more than one. </summary>
    /// <param name="race"> The race that the points are for. Only bodies for the same one are compared. </param>
    public IReadOnlyList<BodyPart> Find(IReadOnlyDictionary<uint, Vector3> points, GenderRace race)
    {
        if (points.Count < SmallestPointCount)
            return [];

        return shapes.Where(shape => shape.Race == race)
            .Select(shape => (Shape: shape, Result: Compare(points, shape.Points)))
            .Where(item => item.Result is { Share: >= SmallestShare, Distance: <= LargestAverageDistance })
            .Select(item => (item.Shape, item.Result, Rating: item.Result.Distance + (1f - item.Result.Share) * MissingDistance))
            .GroupBy(item => item.Shape.Slot)
            .Select(group =>
            {
                var best = group.MinBy(item => item.Rating);
                var closest = group.Where(item => item.Rating <= best.Rating + SameDistance)
                    .OrderBy(item => item.Rating).Select(item => item.Shape).ToArray();
                return new BodyPart(group.Key, closest, best.Result.Distance, GetSameShare(points, best.Shape.Points));
            }).ToArray();
    }

    /// <summary> How many of the points both have, and how far those are from each other on average. </summary>
    public static (float Share, float Distance) Compare(IReadOnlyDictionary<uint, Vector3> first, IReadOnlyDictionary<uint, Vector3> second)
    {
        if (first.Count > second.Count)
            (first, second) = (second, first);
        var (count, sum) = (0, 0f);
        foreach (var (key, position) in first)
        {
            if (!second.TryGetValue(key, out var other))
                continue;

            ++count;
            sum += Math.Min(Vector3.Distance(position, other), LargestDistance);
        }

        return count < SmallestPointCount ? (0f, LargestDistance) : ((float)count / first.Count, sum / count);
    }

    /// <summary> How many of the points that both have are at the same place. </summary>
    private static float GetSameShare(IReadOnlyDictionary<uint, Vector3> points, IReadOnlyDictionary<uint, Vector3> known)
    {
        var (count, same) = (0, 0);
        foreach (var (key, position) in points)
            if (known.TryGetValue(key, out var other))
            {
                ++count;
                if (Vector3.Distance(position, other) <= SamePointDistance)
                    ++same;
            }

        return count == 0 ? 0f : (float)same / count;
    }
}
