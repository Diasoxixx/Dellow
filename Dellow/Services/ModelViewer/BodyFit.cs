namespace Dellow.Services.ModelViewer;

/// <summary>
/// Brings a whole body into the shape of the skin that is in gear. Bodies of the same kind use the same place on the texture for
/// the same place on the body, no matter how large it is, so that says which points belong together.
/// </summary>
internal sealed class BodyFit
{
    private const int CellCount = 128;
    // Larger ones go around the edge of the texture.
    private const float LargestTriangle = 0.25f;
    // Points on the edge of a part of the texture can be just outside of it.
    private const float Tolerance = 0.02f;
    // Sizes of the same body differ less than this. Otherwise it is another part that has the same place on the texture.
    private const float Reach = 0.12f;
    private const float SmallestAgreement = 0.2f;
    private const float SamePoint = 0.0003f;
    // How far from the skin the rest still follows its shape.
    private const float BlendReach = 0.25f;
    private const int SmoothingSteps = 80;
    // The edges of two parts of the same body are at most this far apart.
    private const float EdgeReach = 0.008f;
    // Edges that are farther apart than this are not where two parts meet.
    private const float LargestGap = 0.03f;

    private readonly record struct Corner(Vector2 Uv, Vector3 Position, Vector3 Normal);

    private readonly List<(Corner A, Corner B, Corner C)> _triangles = [];
    private readonly Dictionary<(int X, int Y), List<int>> _cells = [];

    /// <param name="skin"> The skin in gear. </param>
    public BodyFit(IEnumerable<ViewerMesh> skin)
    {
        foreach (var mesh in skin)
            for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
                Add(mesh.Vertices[mesh.Indices[i]], mesh.Vertices[mesh.Indices[i + 1]], mesh.Vertices[mesh.Indices[i + 2]]);
    }

    /// <summary> Where the points of a mesh are on the skin, from where they are now. </summary>
    public Vector3?[] FindOffsets(ViewerMesh mesh)
        => Array.ConvertAll(mesh.Vertices, FindOffset);

    /// <summary> How much of a mesh is on the skin too, and how far apart the two are. </summary>
    /// <returns> The areas of the whole mesh and of what is on the skin, and the average distance there. </returns>
    public static (float Area, float SharedArea, float Distance) Measure(IEnumerable<(ViewerMesh Mesh, Vector3?[] Offsets)> body)
    {
        var (area, shared, distance) = (0f, 0f, 0f);
        foreach (var (mesh, offsets) in body)
            for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (mesh.Indices[i], mesh.Indices[i + 1], mesh.Indices[i + 2]);
                var size = Vector3.Cross(mesh.Vertices[b].Position - mesh.Vertices[a].Position,
                    mesh.Vertices[c].Position - mesh.Vertices[a].Position).Length() / 2f;
                area += size;
                if (offsets[a] is not { } first || offsets[b] is not { } second || offsets[c] is not { } third)
                    continue;

                shared += size;
                distance += size * (first.Length() + second.Length() + third.Length()) / 3f;
            }

        return (area, shared, shared > 0f ? distance / shared : 0f);
    }

    /// <summary>
    /// How to move every point of a part of the body. What has no place on the skin follows what is around it, and less so the
    /// farther away it is, so that there are no edges.
    /// </summary>
    /// <param name="part"> The meshes of the part, with what is known about their points. </param>
    /// <param name="edge"> The edges of the parts that are next to it, see <see cref="FindEdge"/>. It stays connected to them. </param>
    public static Vector3[][] Spread(IReadOnlyList<(ViewerMesh Mesh, Vector3?[]? Offsets)> part,
        IReadOnlyCollection<(Vector3 Position, Vector3 Offset)> edge)
    {
        var points = new PointGroups();
        var groups = part.Select(item => Array.ConvertAll(item.Mesh.Vertices, vertex => points.Add(vertex.Position))).ToArray();
        var count = points.Positions.Count;
        var moves = new Vector3[count];
        var known = new int[count];
        var neighbors = new Dictionary<int, int>?[count];
        for (var number = 0; number < part.Count; ++number)
        {
            var (mesh, offsets) = part[number];
            foreach (var index in mesh.Indices.Distinct())
                if (offsets?[index] is { } offset)
                {
                    moves[groups[number][index]] += offset;
                    ++known[groups[number][index]];
                }

            for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (groups[number][mesh.Indices[i]], groups[number][mesh.Indices[i + 1]], groups[number][mesh.Indices[i + 2]]);
                Connect(a, b);
                Connect(b, c);
                Connect(c, a);
            }
        }

        for (var i = 0; i < count; ++i)
            if (known[i] > 0)
                moves[i] /= known[i];

        // The neighbors were moved already, so the points at the edge go where theirs are now.
        if (edge.Count > 0)
            for (var i = 0; i < count; ++i)
                if (neighbors[i]?.ContainsValue(1) == true
                    && edge.MinBy(other => Vector3.DistanceSquared(other.Position, points.Positions[i])) is var nearest
                    && Vector3.Distance(nearest.Position, points.Positions[i]) < EdgeReach)
                {
                    moves[i] = nearest.Position + nearest.Offset - points.Positions[i];
                    known[i] = 1;
                }

        // The nearest known point along the skin is the start for each of the others.
        var distances = new float[count];
        var queue = new PriorityQueue<int, float>();
        for (var i = 0; i < count; ++i)
            if (known[i] > 0)
                queue.Enqueue(i, 0f);
            else
                distances[i] = float.MaxValue;

        var reached = new List<int>();
        while (queue.TryDequeue(out var point, out var distance))
        {
            if (distance > distances[point])
                continue;
            if (known[point] == 0)
                reached.Add(point);
            foreach (var neighbor in neighbors[point]?.Keys ?? Enumerable.Empty<int>())
            {
                var next = distance + Vector3.Distance(points.Positions[point], points.Positions[neighbor]);
                if (next >= distances[neighbor] || next >= BlendReach)
                    continue;

                distances[neighbor] = next;
                moves[neighbor] = moves[point];
                queue.Enqueue(neighbor, next);
            }
        }

        for (var step = 0; step < SmoothingSteps; ++step)
            foreach (var point in reached)
            {
                var sum = Vector3.Zero;
                var total = 0;
                foreach (var neighbor in neighbors[point]!.Keys)
                    if (distances[neighbor] < BlendReach)
                    {
                        sum += moves[neighbor];
                        ++total;
                    }

                if (total > 0)
                    moves[point] = sum / total;
            }

        foreach (var point in reached)
        {
            var share = 1f - distances[point] / BlendReach;
            moves[point] *= share * share * (3f - 2f * share);
        }

        return part.Select((item, number) =>
        {
            var result = Array.ConvertAll(groups[number], group => moves[group]);
            // Points for other shapes of the body are not connected to anything yet.
            for (var i = 0; i < result.Length; ++i)
                if (neighbors[groups[number][i]] == null)
                    result[i] = item.Offsets?[i] ?? Vector3.Zero;
            return result;
        }).ToArray();

        // Counts the triangles on each side of the line between two points.
        void Connect(int first, int second)
        {
            if (first == second)
                return;

            var others = neighbors[first] ??= [];
            others[second] = others.GetValueOrDefault(second) + 1;
            others = neighbors[second] ??= [];
            others[first] = others.GetValueOrDefault(first) + 1;
        }
    }

    /// <summary> How far a part is from the edges of the ones next to it, on average. </summary>
    public static float MeasureGap(IReadOnlyList<ViewerMesh> part, IReadOnlyCollection<(Vector3 Position, Vector3 Offset)> edges)
    {
        var own = FindEdge(part, part.Select(mesh => new Vector3[mesh.Vertices.Length]).ToArray()).Select(point => point.Position).ToArray();
        return own.Length == 0
            ? 0f
            : edges.Select(edge => own.Min(point => Vector3.Distance(point, edge.Position))).Where(gap => gap < LargestGap)
                .DefaultIfEmpty(LargestGap).Average();
    }

    /// <summary> The points where a part of the body ends, such as at the wrists, and how they were moved. </summary>
    public static IEnumerable<(Vector3 Position, Vector3 Offset)> FindEdge(IReadOnlyList<ViewerMesh> part, Vector3[][] offsets)
    {
        var points = new PointGroups();
        var moves = new Dictionary<int, Vector3>();
        var lines = new Dictionary<(int, int), int>();
        for (var number = 0; number < part.Count; ++number)
        {
            var groups = Array.ConvertAll(part[number].Vertices, vertex => points.Add(vertex.Position));
            for (var i = 0; i < part[number].Indices.Length; ++i)
            {
                var index = part[number].Indices[i];
                moves[groups[index]] = offsets[number][index];
                var (first, second) = (groups[index], groups[part[number].Indices[i % 3 == 2 ? i - 2 : i + 1]]);
                var line = (Math.Min(first, second), Math.Max(first, second));
                lines[line] = lines.GetValueOrDefault(line) + 1;
            }
        }

        return lines.Where(line => line.Value == 1 && line.Key.Item1 != line.Key.Item2)
            .SelectMany(line => new[] { line.Key.Item1, line.Key.Item2 }).Distinct()
            .Select(point => (points.Positions[point], moves[point])).ToArray();
    }

    private void Add(ViewerVertex a, ViewerVertex b, ViewerVertex c)
    {
        var minimum = Vector2.Min(a.Uv, Vector2.Min(b.Uv, c.Uv));
        var maximum = Vector2.Max(a.Uv, Vector2.Max(b.Uv, c.Uv));
        if (maximum.X - minimum.X > LargestTriangle || maximum.Y - minimum.Y > LargestTriangle)
            return;

        // The texture repeats.
        var shift = new Vector2(MathF.Floor(minimum.X), MathF.Floor(minimum.Y));
        var number = _triangles.Count;
        _triangles.Add((GetCorner(a), GetCorner(b), GetCorner(c)));
        var (first, last) = ((minimum - shift) * CellCount, (maximum - shift) * CellCount);
        for (var x = (int)first.X; x <= (int)last.X; ++x)
            for (var y = (int)first.Y; y <= (int)last.Y; ++y)
            {
                if (!_cells.TryGetValue((x, y), out var cell))
                    _cells[(x, y)] = cell = [];
                cell.Add(number);
            }

        Corner GetCorner(ViewerVertex vertex)
            => new(vertex.Uv - shift, vertex.Position, vertex.Normal);
    }

    private Vector3? FindOffset(ViewerVertex vertex)
    {
        var uv = new Vector2(vertex.Uv.X - MathF.Floor(vertex.Uv.X), vertex.Uv.Y - MathF.Floor(vertex.Uv.Y));
        if (!_cells.TryGetValue(((int)(uv.X * CellCount), (int)(uv.Y * CellCount)), out var cell))
            return null;

        Vector3? result = null;
        var best = Reach;
        foreach (var number in cell)
        {
            var (a, b, c) = _triangles[number];
            var (ab, ac, ap) = (b.Uv - a.Uv, c.Uv - a.Uv, uv - a.Uv);
            var size = ab.X * ac.Y - ab.Y * ac.X;
            if (MathF.Abs(size) < 1e-12f)
                continue;

            var second = (ap.X * ac.Y - ap.Y * ac.X) / size;
            var third = (ab.X * ap.Y - ab.Y * ap.X) / size;
            var first = 1f - second - third;
            if (first < -Tolerance || second < -Tolerance || third < -Tolerance
                || Vector3.Dot(a.Normal * first + b.Normal * second + c.Normal * third, vertex.Normal) < SmallestAgreement)
                continue;

            var offset = a.Position * first + b.Position * second + c.Position * third - vertex.Position;
            if (offset.Length() >= best)
                continue;

            best = offset.Length();
            result = offset;
        }

        return result;
    }

    /// <summary> Points at the same place are one, also if they are in two parts or have two places on the texture. </summary>
    private sealed class PointGroups
    {
        private const float CellSize = 0.002f;

        private readonly Dictionary<(int X, int Y, int Z), List<int>> _cells = [];

        public List<Vector3> Positions { get; } = [];

        public int Add(Vector3 position)
        {
            var (x, y, z) = (GetCell(position.X), GetCell(position.Y), GetCell(position.Z));
            for (var i = -1; i <= 1; ++i)
                for (var j = -1; j <= 1; ++j)
                    for (var k = -1; k <= 1; ++k)
                        if (_cells.TryGetValue((x + i, y + j, z + k), out var near))
                            foreach (var number in near)
                                if (Vector3.DistanceSquared(Positions[number], position) < SamePoint * SamePoint)
                                    return number;

            if (!_cells.TryGetValue((x, y, z), out var cell))
                _cells[(x, y, z)] = cell = [];
            cell.Add(Positions.Count);
            Positions.Add(position);
            return Positions.Count - 1;
        }

        private static int GetCell(float value)
            => (int)MathF.Floor(value / CellSize);
    }
}
