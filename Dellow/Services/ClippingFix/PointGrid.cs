namespace Dellow.Services.ClippingFix;

/// <summary> Finds the points that are near a place. Can be used from many threads at once. </summary>
internal sealed class PointGrid
{
    private readonly float _size;
    private readonly IReadOnlyList<Vector3> _points;
    private readonly Dictionary<(int X, int Y, int Z), List<int>> _cells = [];

    /// <param name="size"> The largest distance to look for. </param>
    public PointGrid(IReadOnlyList<Vector3> points, float size)
    {
        _points = points;
        _size = size;
        for (var i = 0; i < points.Count; ++i)
        {
            var cell = GetCell(points[i]);
            if (!_cells.TryGetValue(cell, out var list))
                _cells[cell] = list = [];
            list.Add(i);
        }
    }

    /// <param name="visit"> Gets the number of each point that is closer than the largest distance, and the square of how far it is. </param>
    public void Visit(Vector3 place, Action<int, float> visit)
    {
        var (x, y, z) = GetCell(place);
        for (var i = x - 1; i <= x + 1; ++i)
            for (var j = y - 1; j <= y + 1; ++j)
                for (var k = z - 1; k <= z + 1; ++k)
                {
                    if (!_cells.TryGetValue((i, j, k), out var list))
                        continue;

                    foreach (var index in list)
                        if (Vector3.DistanceSquared(_points[index], place) is var distance && distance < _size * _size)
                            visit(index, distance);
                }
    }

    public bool HasAny(Vector3 place)
    {
        var result = false;
        Visit(place, (_, _) => result = true);
        return result;
    }

    private (int X, int Y, int Z) GetCell(Vector3 place)
        => ((int)MathF.Floor(place.X / _size), (int)MathF.Floor(place.Y / _size), (int)MathF.Floor(place.Z / _size));
}
