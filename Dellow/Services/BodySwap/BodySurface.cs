using Dellow.Services.Bodies;
using Dellow.Services.ClippingFix;

namespace Dellow.Services.BodySwap;

/// <summary> The skin of a body, to find out how far above it something is. </summary>
internal sealed class BodySurface
{
    // How far the skin around a point is taken into account.
    private const float Width = 0.007f;
    // Closer than this to the middle of the body, both of its sides decide which way is out.
    private const float MiddleWidth = 0.03f;

    // Clothes that are this close to the skin lie on it.
    private const float TightHeight = 0.005f;
    private const float TightBlend = 0.007f;
    // Loose clothes can come closer to the skin, but not more than this.
    private const float SmallestHeight = 0.003f;
    /// <summary> Clothes that are farther away from the skin than this do not belong to it. </summary>
    public const float LargestHeight = 0.03f;

    private readonly bool _isFolded;
    private readonly (Vector3 Position, Vector3 Normal)[] _points;
    private readonly PointGrid _grid;

    /// <param name="reach"> Everything farther away is not on the skin. </param>
    public BodySurface(KnownBody body, float reach)
        : this(body.Points.Select(point => (BodyPoints.GetUv(point.Key), point.Value)), reach)
    {
    }

    /// <param name="skin"> The points of the skin, with their places on the texture. </param>
    /// <param name="reach"> Everything farther away is not on the skin. </param>
    public BodySurface(IEnumerable<(Vector2 Uv, Vector3 Position)> skin, float reach)
    {
        var map = new SkinMap(skin.Select(point => new SkinPoint(point.Uv, point.Position, point.Position)).ToArray());
        var points = new List<(Vector3 Position, Vector3 Normal, bool IsLeft)>();
        foreach (var (uv, position, _) in map.Points)
            if (map.Find(uv, position) is { } place && Vector3.Cross(place.Across, place.Down) is var normal && normal.LengthSquared() > 1e-12f)
                points.Add((position, Vector3.Normalize(normal), uv.X < 0.5f));

        // The texture is mirrored for one of the sides. Most of the skin faces away from the middle of what is around it.
        var center = points.Aggregate(Vector3.Zero, (sum, point) => sum + point.Position) / Math.Max(points.Count, 1);
        _points = points.GroupBy(point => point.IsLeft).SelectMany(side =>
        {
            var sign = side.Sum(point => Vector3.Dot(point.Normal, (point.Position - center) with { Y = 0f })) < 0f ? -1f : 1f;
            return side.Select(point => (point.Position, point.Normal * sign));
        }).ToArray();
        _grid = new PointGrid(Array.ConvertAll(_points, point => point.Position), reach);
        _isFolded = true;
    }

    /// <summary> The skin of a piece of gear, with both of its sides. </summary>
    /// <param name="indices"> The corners of the triangles. </param>
    public BodySurface(IReadOnlyList<Vector3> positions, IReadOnlyList<int> indices, float reach)
    {
        var normals = new Vector3[positions.Count];
        for (var i = 0; i + 2 < indices.Count; i += 3)
        {
            var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
            var normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            normals[a] += normal;
            normals[b] += normal;
            normals[c] += normal;
        }

        _points = positions.Zip(normals).Where(point => point.Second.LengthSquared() > 1e-20f)
            .Select(point => (point.First, Vector3.Normalize(point.Second))).ToArray();
        _grid = new PointGrid(Array.ConvertAll(_points, point => point.Position), reach);
    }

    /// <summary>
    /// What is missing in a move of the clothes when the skin below them changes. Tight ones stay exactly as far above it as they
    /// were, and loose ones do not go through it. Null if they are not close to it.
    /// </summary>
    public static Vector3? GetCorrection(BodySurface before, BodySurface after, Vector3 position, Vector3 move)
    {
        if (before.GetHeight(position) is not { } old || after.GetHeight(position + move) is not { } current)
            return null;

        var share = 1f - MoveField.Smooth((MathF.Abs(old.Height) - TightHeight) / TightBlend);
        var height = MathF.Max(current.Height + (old.Height - current.Height) * share, MathF.Min(old.Height, SmallestHeight));
        return current.Normal * (height - current.Height);
    }

    // Closer than this to the skin, it shows through.
    private const float ShowingHeight = 0.001f;

    /// <summary> What is missing in a move of clothes that were above the skin before this one changed to another, so that they still are. </summary>
    public Vector3 GetLift(BodySurface after, Vector3 position, Vector3 move)
    {
        if (GetHeight(position) is not { Height: >= 0f and < TightHeight } old || after.GetHeight(position + move) is not { } current)
            return Vector3.Zero;

        var missing = MathF.Min(old.Height, ShowingHeight) - current.Height;
        return missing > 0f ? current.Normal * missing : Vector3.Zero;
    }

    /// <summary> Which way is out of the body around a place. Small creases do not matter, so places next to each other get nearly the same. </summary>
    /// <param name="width"> How much of the skin counts. </param>
    /// <returns> Zero if the place is not close to the skin. </returns>
    public Vector3 GetOutward(Vector3 position, float width)
    {
        var nearest = float.MaxValue;
        // The points are only on one side of the body, and near the middle both sides count.
        var isMirrored = position.X < 0f;
        position.X = MathF.Abs(position.X);
        _grid.Visit(position, (_, distance) => nearest = MathF.Min(nearest, distance));
        var own = Vector3.Zero;
        _grid.Visit(position, (index, distance) => own += _points[index].Normal * GetWeight(distance));
        if (own.LengthSquared() < 1e-8f)
            return Vector3.Zero;

        var result = own;
        var middle = 1f - position.X / MiddleWidth;
        own = Vector3.Normalize(own);
        _grid.Visit(position with { X = -position.X }, (index, distance) =>
        {
            var normal = _points[index].Normal;
            normal.X = -normal.X;
            // The other leg faces this one, and has nothing to do with it, unless the place is right between them.
            result += normal * GetWeight(distance) * Math.Clamp(MathF.Max(Vector3.Dot(normal, own) * 2f, middle), 0f, 1f);
        });
        if (isMirrored)
            result.X = -result.X;
        return result.LengthSquared() > 1e-8f ? Vector3.Normalize(result) : Vector3.Zero;

        float GetWeight(float distance)
            => MathF.Exp((nearest - distance) / (width * width));
    }

    /// <summary> How far something is above the skin, or below it if this is negative, and which way is up. Null if it is not close to it. </summary>
    public (float Height, Vector3 Normal)? GetHeight(Vector3 position)
    {
        var isMirrored = _isFolded && position.X < 0f;
        if (isMirrored)
            position.X = -position.X;
        var nearest = float.MaxValue;
        _grid.Visit(position, (_, distance) => nearest = MathF.Min(nearest, distance));
        if (nearest == float.MaxValue)
            return null;

        var (sum, total, normal) = (0f, 0f, Vector3.Zero);
        _grid.Visit(position, (index, distance) =>
        {
            var weight = MathF.Exp((nearest - distance) / (Width * Width));
            sum += Vector3.Dot(position - _points[index].Position, _points[index].Normal) * weight;
            normal += _points[index].Normal * weight;
            total += weight;
        });
        if (isMirrored)
            normal.X = -normal.X;
        return (sum / total, normal / total);
    }
}
