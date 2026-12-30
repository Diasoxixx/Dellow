using System.Runtime.Intrinsics;
using Penumbra.GameData.Data;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Evens out how neighboring vertices move. Models only store the influence of bones in steps of 1/255. Between genders,
/// the bones move so far apart that each step shifts a vertex by up to half a millimeter, which chips fine details such as
/// chains, and folds the surface where the influence jumps. The model keeps its new proportions, because this only affects
/// differences within a few millimeters.
/// </summary>
internal sealed class SurfaceSmoother
{
    /// <summary> A vertex that replaces a corner of a triangle while a shape is active, such as a sleeve under gloves. </summary>
    public readonly record struct Replacement(int Corner, int Vertex, int FirstNeighbor, int SecondNeighbor);

    // Larger values take away more folds, but also move layers of clothes into each other.
    private const float Reach = 0.004f;
    private const float MinimumLength = Reach / 40f;

    // Pieces only meet at the open ends of large parts, such as the waist. Small open parts are details like studs.
    private const float SmallPartSize = 0.05f;

    private const int RowCount = 3;
    private const int MaximumStepCount = 300;
    private const double Tolerance = 1e-6;

    private readonly int[] _points;
    private readonly List<Vector3> _positions = [];
    private readonly List<(int From, int To)> _edges = [];
    private readonly bool[] _isFixed;

    private readonly int[] _starts;
    private readonly (int Point, double Weight)[] _neighbors;
    private readonly double[] _diagonal;

    private SurfaceSmoother(IReadOnlyList<Vector3> positions, IReadOnlyCollection<(int A, int B, int C)> triangles,
        IEnumerable<Replacement> replacements)
    {
        // Vertices are doubled where textures or meshes meet. They have to stay together.
        var points = new Dictionary<Vector3, int>(positions.Count);
        _points = new int[positions.Count];
        for (var i = 0; i < _points.Length; ++i)
            if (!points.TryGetValue(positions[i], out _points[i]))
            {
                points[positions[i]] = _points[i] = _positions.Count;
                _positions.Add(positions[i]);
            }

        var isOpen = FindOpenEnds(triangles, replacements);
        _isFixed = FindFixed(isOpen);
        (_starts, _neighbors, _diagonal) = Connect();
    }

    /// <summary>
    /// Changes the matrices in place. Open ends keep theirs, because other pieces may continue there. Only vertices at the
    /// same place always get the same one, or the seam between them would open.
    /// </summary>
    public static void Smooth(IReadOnlyList<Vector3> positions, IReadOnlyCollection<(int A, int B, int C)> triangles,
        IEnumerable<Replacement> replacements, TransformMatrix[] matrices)
    {
        var smoother = new SurfaceSmoother(positions, triangles, replacements);
        if (smoother._edges.Count > 0)
            smoother.Smooth(matrices);
    }

    private void Smooth(TransformMatrix[] matrices)
    {
        var rows = new Vector256<double>[RowCount][];
        Parallel.For(0, RowCount, RacialModelDeformer.LeaveCoresForGame, row => Solve(rows[row] = Average(matrices, row)));
        for (var i = 0; i < matrices.Length; ++i)
        {
            var point = _points[i];
            var result = new TransformMatrix(GetRow(0, point), GetRow(1, point), GetRow(2, point));
            if (float.IsFinite(result.Determinant()) && float.IsFinite(result.Translation.LengthSquared()))
                matrices[i] = result;
        }

        return;

        Vector4 GetRow(int row, int point)
            => new((float)rows[row][point][0], (float)rows[row][point][1], (float)rows[row][point][2], (float)rows[row][point][3]);
    }

    private Vector256<double>[] Average(TransformMatrix[] matrices, int row)
    {
        var result = new Vector256<double>[_positions.Count];
        var counts = new int[_positions.Count];
        for (var i = 0; i < matrices.Length; ++i)
        {
            ref readonly var matrix = ref matrices[i];
            result[_points[i]] += Vector256.Create((double)matrix[row, 0], matrix[row, 1], matrix[row, 2], matrix[row, 3]);
            ++counts[_points[i]];
        }

        for (var i = 0; i < result.Length; ++i)
            result[i] /= Vector256.Create((double)counts[i]);
        return result;
    }

    /// <summary> Collects the edges, and finds the points at edges that belong to only one triangle. </summary>
    private bool[] FindOpenEnds(IReadOnlyCollection<(int A, int B, int C)> triangles, IEnumerable<Replacement> replacements)
    {
        // Both sides of thin cloth often use the same points, which must not hide where it ends.
        // A closed surface has twice as many triangles as points, and two triangles share each edge. Damaged models have more.
        var size = Math.Min(triangles.Count, 2 * _positions.Count);
        var known = new HashSet<(int, int, int)>(size);
        var counts = new Dictionary<(int, int), int>(size * 3 / 2);
        _edges.EnsureCapacity(size * 3 / 2);
        foreach (var triangle in triangles)
        {
            var (a, b, c) = (_points[triangle.A], _points[triangle.B], _points[triangle.C]);
            if (a > b)
                (a, b) = (b, a);
            if (b > c)
                (b, c) = (c, b);
            if (a > b)
                (a, b) = (b, a);
            if (a == b || b == c || !known.Add((a, b, c)))
                continue;

            AddEdge(a, b, 1);
            AddEdge(b, c, 1);
            AddEdge(a, c, 1);
        }

        var result = new bool[_positions.Count];
        foreach (var (from, to) in _edges)
            if (counts[(from, to)] == 1)
                result[from] = result[to] = true;

        foreach (var item in replacements)
        {
            var point = _points[item.Vertex];
            result[point] |= result[_points[item.Corner]];
            AddEdge(point, _points[item.FirstNeighbor], 0);
            AddEdge(point, _points[item.SecondNeighbor], 0);
        }

        return result;

        void AddEdge(int from, int to, int count)
        {
            if (from == to)
                return;

            var edge = from < to ? (from, to) : (to, from);
            if (!counts.TryGetValue(edge, out var previous))
                _edges.Add(edge);
            counts[edge] = previous + count;
        }
    }

    /// <summary> The open ends of large parts, and points without any surface. </summary>
    private bool[] FindFixed(bool[] isOpen)
    {
        var parents = Enumerable.Range(0, _positions.Count).ToArray();
        foreach (var (from, to) in _edges)
            parents[FindRoot(from)] = FindRoot(to);

        var minimum = _positions.ToArray();
        var maximum = _positions.ToArray();
        for (var i = 0; i < parents.Length; ++i)
        {
            var root = FindRoot(i);
            // A broken vertex without a real position must not count as the size of everything it is connected to.
            minimum[root] = Vector3.MinNumber(minimum[root], _positions[i]);
            maximum[root] = Vector3.MaxNumber(maximum[root], _positions[i]);
        }

        var result = new bool[parents.Length];
        for (var i = 0; i < result.Length; ++i)
        {
            var size = Vector3.Distance(minimum[FindRoot(i)], maximum[FindRoot(i)]);
            result[i] = !(size > 0f) || (isOpen[i] && size > SmallPartSize);
        }

        return result;

        int FindRoot(int point)
        {
            while (parents[point] != point)
                point = parents[point] = parents[parents[point]];
            return point;
        }
    }

    /// <summary>
    /// Shorter edges pull their ends together more, so that the result does not depend on how detailed the model is.
    /// </summary>
    private (int[] Starts, (int Point, double Weight)[] Neighbors, double[] Diagonal) Connect()
    {
        var counts = new int[_positions.Count];
        foreach (var (from, to) in _edges)
        {
            ++counts[from];
            ++counts[to];
        }

        var starts = new int[counts.Length + 1];
        for (var i = 0; i < counts.Length; ++i)
            starts[i + 1] = starts[i] + counts[i];

        var next = starts[..^1];
        var neighbors = new (int, double)[starts[^1]];
        var diagonal = new double[counts.Length];
        Array.Fill(diagonal, 1.0);
        foreach (var (from, to) in _edges)
        {
            double relative = Reach / Math.Max(Vector3.Distance(_positions[from], _positions[to]), MinimumLength);
            var weight = double.IsFinite(relative) ? relative * relative * (1.0 / counts[from] + 1.0 / counts[to]) : 0.0;
            neighbors[next[from]++] = (to, weight);
            neighbors[next[to]++] = (from, weight);
            diagonal[from] += weight;
            diagonal[to] += weight;
        }

        return (starts, neighbors, diagonal);
    }

    /// <summary>
    /// Finds the values that differ the least from both the given ones and their neighbors, with the conjugate gradient
    /// method. Fixed points keep their value. The four values of a row are independent, but the processor can do them at once.
    /// </summary>
    /// <param name="values"> The given values, which this replaces. </param>
    private void Solve(Vector256<double>[] values)
    {
        var rest = new Vector256<double>[values.Length];
        var direction = new Vector256<double>[values.Length];
        var change = new Vector256<double>[values.Length];
        Multiply(values, rest);

        var product = Vector256<double>.Zero;
        for (var i = 0; i < values.Length; ++i)
        {
            rest[i] = _isFixed[i] ? Vector256<double>.Zero : values[i] - rest[i];
            direction[i] = rest[i] / Vector256.Create(_diagonal[i]);
            product += rest[i] * direction[i];
        }

        // Each value is done at its own time, and must not change after that.
        var isOpen = Vector256<double>.AllBitsSet;
        for (var step = 0; step < MaximumStepCount; ++step)
        {
            isOpen &= Vector256.GreaterThan(product, Vector256.Create(Tolerance * Tolerance));
            if (isOpen == Vector256<double>.Zero)
                break;

            Multiply(direction, change);
            var length = Vector256<double>.Zero;
            for (var i = 0; i < values.Length; ++i)
                length += direction[i] * change[i];

            var factor = product / length;
            var nextProduct = Vector256<double>.Zero;
            for (var i = 0; i < values.Length; ++i)
            {
                values[i] = Vector256.ConditionalSelect(isOpen, values[i] + factor * direction[i], values[i]);
                rest[i] -= factor * change[i];
                nextProduct += rest[i] * rest[i] / Vector256.Create(_diagonal[i]);
            }

            factor = nextProduct / product;
            product = nextProduct;
            for (var i = 0; i < values.Length; ++i)
                direction[i] = rest[i] / Vector256.Create(_diagonal[i]) + factor * direction[i];
        }
    }

    private void Multiply(Vector256<double>[] values, Vector256<double>[] result)
    {
        for (var i = 0; i < values.Length; ++i)
        {
            if (_isFixed[i])
            {
                result[i] = Vector256<double>.Zero;
                continue;
            }

            var sum = Vector256.Create(_diagonal[i]) * values[i];
            foreach (ref readonly var neighbor in _neighbors.AsSpan(_starts[i], _starts[i + 1] - _starts[i]))
                sum -= Vector256.Create(neighbor.Weight) * values[neighbor.Point];
            result[i] = sum;
        }
    }
}
