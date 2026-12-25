using Dellow.Services.Bodies;
using Dellow.Services.ClippingFix;
using Penumbra.GameData.Enums;

namespace Dellow.Services.BodySwap;

/// <summary> How the surface of one body has to move to become another one. All positions are in the race of the bodies. </summary>
internal sealed class BodyWarp
{
    // With less of the skin than this in both bodies, they are not of the same kind.
    private const float SmallestShare = 0.3f;
    // Points this close to the middle of the body stay there, so that its two sides stay together.
    private const float Middle = 0.0005f;

    // How much of what the skin slides along itself the clothes do as well. They mostly stay at the same height.
    private const float SlideShare = 0.3f;
    private const int SlideSteps = 6;
    private const float LargestStep = 0.02f;
    private const float LargestSlide = 0.08f;
    private const float SlideTolerance = 0.0002f;
    // The neck, the wrists and the ankles have to fit to the head, the hands and the feet, which are the same for all bodies.
    private const float EndLength = 0.004f;
    private const float EndBlend = 0.03f;
    // Points of the body that are this far away from the skin of the gear are not used in it. Some bodies have the skin twice at
    // the edge of stockings, once pressed in.
    private const float LargestOffset = 0.002f;
    // Clothes lie smoothly over the chest. How much they go along with a smooth surface there, and how much with the skin itself.
    private const float ChestShare = 0.5f;
    private const float ChestReach = 0.02f;
    private const float ChestSoftness = 0.01f;
    // How far from another part of the body a part starts to go along with it.
    private const float SeamWidth = 0.05f;

    /// <param name="Uv"> Its place on the texture. </param>
    /// <param name="Skin"> How far the skin moves. </param>
    /// <param name="Cloth"> How far clothes move that are right on it. </param>
    private readonly record struct Point(Vector2 Uv, Vector3 Position, Vector3 Skin, Vector3 Cloth);

    private readonly IReadOnlyList<Point> _points;
    private readonly Lazy<SkinMap> _skin;
    private readonly Lazy<MoveField> _field;
    private readonly Lazy<(BodySurface Before, BodySurface After)> _surfaces;

    private BodyWarp(IReadOnlyList<Point> points)
    {
        _points = points;
        _skin = new Lazy<SkinMap>(() => new SkinMap(points.Select(point => new SkinPoint(point.Uv, point.Position, point.Skin)).ToArray()));
        _field = new Lazy<MoveField>(() => new MoveField(points.Select(point => new SkinMove(point.Position, point.Cloth))));
        _surfaces = new Lazy<(BodySurface, BodySurface)>(() => (new BodySurface(points.Select(point => (point.Uv, point.Position)), BodySurface.LargestHeight),
            new BodySurface(points.Select(point => (point.Uv, point.Position + point.Skin)), BodySurface.LargestHeight)));
    }

    /// <summary> Null if the bodies have too little in common, such as another layout of the skin texture. </summary>
    public static BodyWarp? Create(KnownBody from, KnownBody to)
    {
        if (from.Kind != to.Kind || from.Slot != to.Slot || from.Race != to.Race)
            return null;

        // Bodies that were not made from each other have their points at other places, so those are searched between them.
        // Points that only one of them has would be compared with places farther away.
        var hasDetails = from.HasDetails && to.HasDetails;
        var (all, others) = hasDetails ? (from.Details, to.Details) : (from.Points, to.Points);
        var (source, target) = (CreateMap(all), CreateMap(others));
        var points = new List<Point>(all.Count);
        foreach (var (key, position) in all)
        {
            var uv = BodyPoints.GetUv(key);
            if (target.Find(uv, position) is not { } found)
                continue;

            var move = found.Value - position;
            if (position.X < Middle)
                move.X = 0f;
            points.Add(new Point(uv, position, move, FindClothMove(source, target, uv, position, move)));
        }

        return points.Count < all.Count * SmallestShare ? null : new BodyWarp(KeepEnds(FollowChest(points, from.FindChestMoves(to)), from.Slot));
    }

    /// <summary> For a part of the body that keeps its shape. </summary>
    public static BodyWarp CreateStill(KnownBody body)
        => new(body.Details.Select(point => new Point(BodyPoints.GetUv(point.Key), point.Value, Vector3.Zero, Vector3.Zero)).ToArray())
        {
            IsStill = true
        };

    /// <summary> Whether nothing moves. </summary>
    public bool IsStill { get; private init; }

    /// <summary>
    /// Puts the parts of the body together. Where they meet, they move the same, so that there is no gap. A part that stays
    /// holds the ones next to it.
    /// </summary>
    public static BodyWarp Combine(IReadOnlyList<BodyWarp> parts)
    {
        if (parts.Count == 1)
            return parts[0];

        var grids = parts.Select(part => new PointGrid(part._points.Select(point => point.Position).ToArray(), SeamWidth)).ToArray();
        return new BodyWarp(parts.SelectMany((part, number) => part.IsStill
            ? part._points
            : part._points.Select(point => Enumerable.Range(0, parts.Count).Where(other => other != number)
                .Aggregate(point, (result, other) => Blend(result, parts[other], grids[other])))).ToArray());
    }

    /// <summary> Uses only what is the same in the body and in the skin that a piece of gear has itself. </summary>
    /// <param name="skin"> The points of that skin, with their places on the texture. </param>
    public BodyWarp FitTo(IEnumerable<(Vector2 Uv, Vector3 Position)> skin)
    {
        var own = new SkinMap(skin.Select(point => (point.Uv, Position: point.Position with { X = MathF.Abs(point.Position.X) }))
            .Select(point => new SkinPoint(point.Uv, point.Position, point.Position)).ToArray());
        var offsets = _points.Select(point => own.Find(point.Uv, point.Position) is { } place
            ? Vector3.Distance(place.Value, point.Position)
            : (float?)null).ToArray();
        var known = offsets.OfType<float>().Order().ToArray();
        if (known.Length == 0)
            return this;

        // The skin of the gear can also be a bit different everywhere.
        var largest = MathF.Max(LargestOffset, 3f * known[known.Length / 2]);
        return new BodyWarp(_points.Where((_, i) => offsets[i] is not { } offset || offset < largest).ToArray()) { IsStill = IsStill };
    }

    private static Point Blend(Point point, BodyWarp other, PointGrid grid)
    {
        var (total, nearest, skin, cloth) = (0f, SeamWidth * SeamWidth, Vector3.Zero, Vector3.Zero);
        grid.Visit(point.Position, (index, distance) =>
        {
            var weight = 1f / (distance + 0.00001f) - 1f / (SeamWidth * SeamWidth + 0.00001f);
            total += weight;
            nearest = MathF.Min(nearest, distance);
            skin += other._points[index].Skin * weight;
            cloth += other._points[index].Cloth * weight;
        });
        if (total <= 0f)
            return point;

        // If both of them move, they meet in the middle.
        var share = (1f - MoveField.Smooth(MathF.Sqrt(nearest) / SeamWidth)) * (other.IsStill ? 1f : 0.5f);
        return point with { Skin = Vector3.Lerp(point.Skin, skin / total, share), Cloth = Vector3.Lerp(point.Cloth, cloth / total, share) };
    }

    /// <summary> Lets the clothes go along with a smooth surface over the chest as well. </summary>
    /// <param name="chest"> How that surface moves, for the side where the first axis is positive. Can be empty. </param>
    private static IReadOnlyCollection<Point> FollowChest(IReadOnlyCollection<Point> points, IReadOnlyList<(Vector3 Position, Vector3 Move)> chest)
    {
        if (chest.Count == 0)
            return points;

        var both = chest.Concat(chest.Where(point => point.Position.X < ChestReach)
            .Select(point => (Position: point.Position with { X = -point.Position.X }, Move: point.Move with { X = -point.Move.X }))).ToArray();
        var grid = new PointGrid(Array.ConvertAll(both, point => point.Position), ChestReach);
        return points.Select(point =>
        {
            var (total, sum) = (0f, Vector3.Zero);
            grid.Visit(point.Position, (index, squared) =>
            {
                var distance = MathF.Sqrt(squared);
                var weight = (1f - distance / ChestReach) / ((distance + ChestSoftness) * (distance + ChestSoftness));
                total += weight;
                sum += both[index].Move * weight;
            });
            return total > 0f ? point with { Cloth = Vector3.Lerp(point.Cloth, sum / total, ChestShare) } : point;
        }).ToArray();
    }

    private static Point[] KeepEnds(IReadOnlyCollection<Point> points, EquipSlot slot)
    {
        var (lowest, highest, widest) = (points.Min(point => point.Position.Y), points.Max(point => point.Position.Y),
            points.Max(point => point.Position.X));
        return points.Select(point =>
        {
            var distance = slot switch
            {
                EquipSlot.Body => MathF.Min(highest - point.Position.Y, widest - point.Position.X),
                EquipSlot.Legs => point.Position.Y - lowest,
                _ => float.MaxValue
            };
            var share = MoveField.Smooth((distance - EndLength) / EndBlend);
            return point with { Skin = point.Skin * share, Cloth = point.Cloth * share };
        }).ToArray();
    }

    /// <summary>
    /// Finds where clothes have to go to be on the other body. That is not the same place of the skin, since a part of the
    /// body can also be higher or lower, and hems and patterns should stay where they are.
    /// </summary>
    private static Vector3 FindClothMove(SkinMap source, SkinMap target, Vector2 uv, Vector3 position, Vector3 move)
    {
        if (source.Find(uv, position) is not { } own || Vector3.Cross(own.Across, own.Down) is var normal && normal.LengthSquared() < 1e-12f)
            return move;

        // Sideways and up along the body. Where it is flat on top or below, up is along the skin instead.
        normal = Vector3.Normalize(normal);
        var upward = Vector3.UnitY - normal * normal.Y * normal.Y * normal.Y;
        upward = Vector3.Normalize(upward);
        var sideways = Vector3.Cross(upward, normal);
        if (sideways.LengthSquared() < 0.01f)
            return move;

        sideways = Vector3.Normalize(sideways);
        var wanted = new Vector2(Vector3.Dot(move, sideways), Vector3.Dot(move, upward)) * SlideShare;
        var place = uv;
        for (var i = 0; i < SlideSteps; ++i)
        {
            if (target.Find(place, position + move) is not { } found)
                return move;

            var result = found.Value - position;
            var missing = wanted - new Vector2(Vector3.Dot(result, sideways), Vector3.Dot(result, upward));
            if (missing.Length() < SlideTolerance)
                return result.Length() <= move.Length() + SlideTolerance ? result : move;

            var (a, b) = (Vector3.Dot(found.Across, sideways), Vector3.Dot(found.Down, sideways));
            var (c, d) = (Vector3.Dot(found.Across, upward), Vector3.Dot(found.Down, upward));
            var size = a * d - b * c;
            if (MathF.Abs(size) < 1e-6f)
                return move;

            var step = new Vector2(missing.X * d - missing.Y * b, missing.Y * a - missing.X * c) / size;
            place += step.Length() > LargestStep ? step * (LargestStep / step.Length()) : step;
            if (Vector2.Distance(place, uv) > LargestSlide)
                return move;
        }

        return move;
    }

    private static SkinMap CreateMap(IReadOnlyDictionary<uint, Vector3> points)
        => new(points.Select(point => new SkinPoint(BodyPoints.GetUv(point.Key), point.Value, point.Value)).ToArray());

    /// <summary> How far a point of the skin moves. </summary>
    /// <param name="uv"> Its place on the skin texture. </param>
    public Vector3 GetSkinMove(Vector2 uv, Vector3 position)
    {
        if (_skin.Value.Find(uv, position) is not { Value: var move })
            return GetMove(position);

        return MathF.Abs(position.X) < Middle ? move with { X = 0f } : position.X < 0f ? move with { X = -move.X } : move;
    }

    /// <summary> How far a point of the clothes moves. </summary>
    public Vector3 GetMove(Vector3 position)
        => _field.Value.GetMove(position);

    /// <summary> What is missing in a move of the clothes, so that they stay above the skin. </summary>
    public Vector3 GetCorrection(Vector3 position, Vector3 move)
        => BodySurface.GetCorrection(_surfaces.Value.Before, _surfaces.Value.After, position, move) ?? Vector3.Zero;
}
