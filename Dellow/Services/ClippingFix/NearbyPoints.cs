namespace Dellow.Services.ClippingFix;

/// <summary> Mixes what is known for the points around a place, no matter how far away they are. Can be used from many threads at once. </summary>
internal sealed class NearbyPoints
{
    private const float SmallestReach = 0.01f;
    // Enough for a smooth mix. With fewer, it looks at a larger area.
    private const int WantedCount = 6;
    // Points closer than this are in the same place, and count for nearly everything.
    private const float SamePlace = 0.0001f;

    private readonly Vector3 _minimum;
    private readonly Vector3 _maximum;
    private readonly (float Reach, Lazy<PointGrid> Grid)[] _grids;

    /// <param name="points"> At least one. </param>
    public NearbyPoints(IReadOnlyList<Vector3> points)
    {
        _minimum = points.Aggregate(Vector3.Min);
        _maximum = points.Aggregate(Vector3.Max);
        var grids = new List<(float, Lazy<PointGrid>)>();
        var last = 0f;
        for (var reach = SmallestReach; last <= Vector3.Distance(_minimum, _maximum); reach *= 2f)
        {
            var size = last = reach;
            grids.Add((size, new Lazy<PointGrid>(() => new PointGrid(points, size))));
        }

        _grids = grids.ToArray();
    }

    /// <param name="visit"> Gets the number of each point and how much it counts. There is always at least one. </param>
    public void Visit(Vector3 place, Action<int, float> visit)
    {
        // The largest reach covers all points from everywhere between them.
        place = Vector3.Clamp(place, _minimum, _maximum);
        var found = new List<(int Index, float Distance)>();
        for (var i = 0; i < _grids.Length && found.Count < WantedCount; ++i)
        {
            found.Clear();
            var (reach, grid) = _grids[i];
            grid.Value.Visit(place, (index, distance) => found.Add((index, distance / (reach * reach))));
            if (found.Count < WantedCount && i < _grids.Length - 1)
                continue;

            var same = MathF.Pow(SamePlace / reach, 4f);
            foreach (var (index, distance) in found)
                // Fades out, so that places next to each other get nearly the same.
                visit(index, (1f - distance) * (1f - distance) / (distance * distance + same));
        }
    }
}
