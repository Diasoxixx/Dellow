namespace Dellow.Services.BodySwap;

/// <param name="Uv"> Its place on the texture, from zero to one. </param>
/// <param name="Position"> Where it is, on the side where the first axis is positive. </param>
/// <param name="Value"> What is known about it. </param>
internal readonly record struct SkinPoint(Vector2 Uv, Vector3 Position, Vector3 Value);

/// <param name="Value"> What is known about a place on the skin. </param>
/// <param name="Across"> How much that changes over the width of the texture. Both are zero if it is not known. </param>
/// <param name="Down"> The same for its height. </param>
internal readonly record struct SkinPlace(Vector3 Value, Vector3 Across, Vector3 Down);

/// <summary>
/// Knows something about some places of the skin, and finds out what it is between them. The skin is flat on its texture, so
/// what is next to each other there is next to each other on the body as well, as long as no seam is in between.
/// </summary>
internal sealed class SkinMap
{
    private const int CellCount = 64;
    // How many cells away points on the texture can be used. Where there are only a few, such as on the thighs, it is more.
    private const int Reach = 2;
    private const int LargestReach = 4;
    // Points are often a lot closer to each other in one direction, so some are taken from all sides.
    private const int DirectionCount = 8;
    private const int NeighborCount = 2 * DirectionCount;
    private const int SmallestNeighborCount = 4;
    private const int EnoughNeighbors = 10;
    // Places with nothing known this close are not on the same part of the skin.
    private const float LargestGap = 0.02f;
    // The skin next to a place cannot be farther away than this on the body for each cell that it is away on the texture.
    private const float LargestDistance = 0.025f;
    // The other body can be a lot larger or smaller, but the same place on it is not somewhere else.
    private const float LargestDifference = 0.12f;
    // Two points at the same place on the texture. They are rounded to the 4096th part of it.
    private const float SamePlace = 0.0002f;
    // Points on the other side of the body that are this close to the place that they should have are the same.
    private const float SideTolerance = 0.003f;
    private const float SmallestSideShare = 0.7f;

    private readonly SkinPoint[] _points;
    private readonly List<int>?[] _cells = new List<int>?[CellCount * CellCount];

    public SkinMap(IReadOnlyList<SkinPoint> points)
    {
        _points = [.. points];
        Fill(0);
        if (!HasSides())
            return;

        // The left and the right side are the same, but not all points are known on both of them.
        _points = [.. points, .. points.Select(point => point with { Uv = Mirror(point.Uv) }).Where(point => !IsKnown(point.Uv))];
        Fill(points.Count);
    }

    /// <summary> All points, also the ones that are only known from the other side of the body. </summary>
    public IReadOnlyList<SkinPoint> Points
        => _points;

    /// <summary> The value for a place on the skin, or null if nothing around it is known. </summary>
    /// <param name="near"> Where it is about, so that another part with the same place on the texture is not used. </param>
    public SkinPlace? Find(Vector2 uv, Vector3 near)
    {
        uv = new Vector2(uv.X - MathF.Floor(uv.X), uv.Y - MathF.Floor(uv.Y));
        near.X = MathF.Abs(near.X);
        Span<int> nearest = stackalloc int[NeighborCount];
        Span<float> distances = stackalloc float[NeighborCount];
        var count = FindNearest(uv, near, Reach, nearest, distances);
        if (count < EnoughNeighbors)
            count = FindNearest(uv, near, LargestReach, nearest, distances);
        if (count == 0 || distances[0] > LargestGap * LargestGap)
            return null;

        var result = count < SmallestNeighborCount
            ? new SkinPlace(_points[nearest[0]].Value, Vector3.Zero, Vector3.Zero)
            : Interpolate(uv, nearest[..count], distances[..count]);
        return distances[0] < SamePlace * SamePlace ? result with { Value = _points[nearest[0]].Value } : result;
    }

    /// <summary> Finds the nearest points in each direction, sorted by how far away they are. </summary>
    private int FindNearest(Vector2 uv, Vector3 near, int reach, Span<int> nearest, Span<float> distances)
    {
        const int size = NeighborCount / DirectionCount;
        var largest = (float)reach / CellCount;
        distances.Fill(float.MaxValue);
        var (x, y) = GetCell(uv);
        for (var i = Math.Max(x - reach, 0); i <= Math.Min(x + reach, CellCount - 1); ++i)
            for (var j = Math.Max(y - reach, 0); j <= Math.Min(y + reach, CellCount - 1); ++j)
                foreach (var number in _cells[i * CellCount + j] ?? [])
                {
                    var offset = _points[number].Uv - uv;
                    var distance = offset.LengthSquared();
                    // One number for each eighth of the circle.
                    var first = ((offset.X < 0f ? 4 : 0) + (offset.Y < 0f ? 2 : 0) + (MathF.Abs(offset.X) < MathF.Abs(offset.Y) ? 1 : 0)) * size;
                    if (distance > largest * largest || distance >= distances[first + size - 1]
                        || Vector3.DistanceSquared(_points[number].Position, near) > LargestDifference * LargestDifference)
                        continue;

                    var place = first + size - 1;
                    for (; place > first && distances[place - 1] > distance; --place)
                        (nearest[place], distances[place]) = (nearest[place - 1], distances[place - 1]);
                    (nearest[place], distances[place]) = (number, distance);
                }

        distances.Sort(nearest);
        var count = distances.IndexOf(float.MaxValue);
        if (count < 0)
            count = distances.Length;
        if (count == 0)
            return 0;

        // On the other side of a seam, the skin can be next to this on the texture and far away on the body.
        var closest = _points[nearest[0]].Position;
        var kept = 0;
        for (var i = 0; i < count; ++i)
            if (Vector3.Distance(_points[nearest[i]].Position, closest) < LargestDistance * reach)
                (nearest[kept], distances[kept++]) = (nearest[i], distances[i]);
        return kept;
    }

    /// <summary> Puts a curved surface through the points, which counts more for the closer ones. </summary>
    private SkinPlace Interpolate(Vector2 uv, ReadOnlySpan<int> nearest, ReadOnlySpan<float> distances)
    {
        const int size = 6;
        var end = MathF.Sqrt(distances[^1]) * 1.05f;
        var sums = new LeastSquares(stackalloc double[size * size], stackalloc Vector3[size]);
        Span<float> row = stackalloc float[size];
        for (var i = 0; i < nearest.Length; ++i)
        {
            var point = _points[nearest[i]];
            var share = 1f - MathF.Sqrt(distances[i]) / end;
            var offset = (point.Uv - uv) / end;
            (row[0], row[1], row[2], row[3], row[4], row[5]) =
                (1f, offset.X, offset.Y, offset.X * offset.X, offset.Y * offset.Y, offset.X * offset.Y);
            sums.Add(row, point.Value, share * share / (distances[i] / (end * end) + 0.0001f));
        }

        // With few points on one side, a flat surface is safer than one that bends away.
        Span<Vector3> result = stackalloc Vector3[3];
        sums.Solve([0f, 0.0001f, 0.0001f, 0.003f, 0.003f, 0.003f], result);
        return new SkinPlace(result[0], result[1] / end, result[2] / end);
    }

    private void Fill(int start)
    {
        for (var i = start; i < _points.Length; ++i)
        {
            var (x, y) = GetCell(_points[i].Uv);
            (_cells[x * CellCount + y] ??= []).Add(i);
        }
    }

    /// <summary> Whether the texture has the left side of the body on the one half, and the right one mirrored on the other. </summary>
    private bool HasSides()
    {
        var (found, same) = (0, 0);
        foreach (var point in _points)
        {
            if (FindSame(Mirror(point.Uv)) is not { } other)
                continue;

            ++found;
            if (Vector3.DistanceSquared(point.Position, other.Position) < SideTolerance * SideTolerance)
                ++same;
        }

        return found > 0 && same >= found * SmallestSideShare;
    }

    private bool IsKnown(Vector2 uv)
        => FindSame(uv) != null;

    private SkinPoint? FindSame(Vector2 uv)
    {
        var (x, y) = GetCell(uv);
        for (var i = Math.Max(x - 1, 0); i <= Math.Min(x + 1, CellCount - 1); ++i)
            for (var j = Math.Max(y - 1, 0); j <= Math.Min(y + 1, CellCount - 1); ++j)
                foreach (var number in _cells[i * CellCount + j] ?? [])
                    if (Vector2.DistanceSquared(_points[number].Uv, uv) < 4f * SamePlace * SamePlace)
                        return _points[number];
        return null;
    }

    private static Vector2 Mirror(Vector2 uv)
        => uv with { X = 1f - uv.X };

    private static (int X, int Y) GetCell(Vector2 uv)
        => (Math.Clamp((int)(uv.X * CellCount), 0, CellCount - 1), Math.Clamp((int)(uv.Y * CellCount), 0, CellCount - 1));
}
