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

    private const int ValueCount = 12;
    private const int MaximumStepCount = 300;
    private const double Tolerance = 1e-6;

    private readonly int[] _points;
    private readonly List<Vector3> _positions = [];
    private readonly List<(int From, int To)> _edges = [];
    private readonly bool[] _isFixed;

    private readonly int[] _starts;
    private readonly (int Point, double Weight)[] _neighbors;
    private readonly double[] _diagonal;

    private SurfaceSmoother(IReadOnlyList<Vector3> positions, IEnumerable<(int A, int B, int C)> triangles,
        IEnumerable<Replacement> replacements)
    {
        // Vertices are doubled where textures or meshes meet. They have to stay together.
        var points = new Dictionary<Vector3, int>();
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
    public static void Smooth(IReadOnlyList<Vector3> positions, IEnumerable<(int A, int B, int C)> triangles,
        IEnumerable<Replacement> replacements, TransformMatrix[] matrices)
    {
        var smoother = new SurfaceSmoother(positions, triangles, replacements);
        if (smoother._edges.Count > 0)
            smoother.Smooth(matrices);
    }

    private void Smooth(TransformMatrix[] matrices)
    {
        var values = new double[ValueCount][];
        Parallel.For(0, ValueCount, i => values[i] = Solve(Average(matrices, i / 4, i % 4)));
        for (var i = 0; i < matrices.Length; ++i)
        {
            var point = _points[i];
            var result = new TransformMatrix(GetRow(0, point), GetRow(1, point), GetRow(2, point));
            if (float.IsFinite(result.Determinant()) && float.IsFinite(result.Translation.LengthSquared()))
                matrices[i] = result;
        }

        return;

        Vector4 GetRow(int row, int point)
            => new((float)values[row * 4][point], (float)values[row * 4 + 1][point], (float)values[row * 4 + 2][point],
                (float)values[row * 4 + 3][point]);
    }

    private double[] Average(TransformMatrix[] matrices, int row, int column)
    {
        var result = new double[_positions.Count];
        var counts = new int[_positions.Count];
        for (var i = 0; i < matrices.Length; ++i)
        {
            result[_points[i]] += matrices[i][row, column];
            ++counts[_points[i]];
        }

        for (var i = 0; i < result.Length; ++i)
            result[i] /= counts[i];
        return result;
    }

    /// <summary> Collects the edges, and finds the points at edges that belong to only one triangle. </summary>
    private bool[] FindOpenEnds(IEnumerable<(int A, int B, int C)> triangles, IEnumerable<Replacement> replacements)
    {
        // Both sides of thin cloth often use the same points, which must not hide where it ends.
        var known = new HashSet<(int, int, int)>();
        var counts = new Dictionary<(int, int), int>();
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
    /// method. Fixed points keep their value.
    /// </summary>
    private double[] Solve(double[] given)
    {
        var values = (double[])given.Clone();
        var rest = new double[given.Length];
        var direction = new double[given.Length];
        var change = new double[given.Length];
        Multiply(values, rest);

        var product = 0.0;
        for (var i = 0; i < given.Length; ++i)
        {
            rest[i] = _isFixed[i] ? 0.0 : given[i] - rest[i];
            direction[i] = rest[i] / _diagonal[i];
            product += rest[i] * direction[i];
        }

        for (var step = 0; step < MaximumStepCount && product > Tolerance * Tolerance; ++step)
        {
            Multiply(direction, change);
            var length = 0.0;
            for (var i = 0; i < given.Length; ++i)
                length += direction[i] * change[i];

            var factor = product / length;
            var nextProduct = 0.0;
            for (var i = 0; i < given.Length; ++i)
            {
                values[i] += factor * direction[i];
                rest[i] -= factor * change[i];
                nextProduct += rest[i] * rest[i] / _diagonal[i];
            }

            factor = nextProduct / product;
            product = nextProduct;
            for (var i = 0; i < given.Length; ++i)
                direction[i] = rest[i] / _diagonal[i] + factor * direction[i];
        }

        return values;
    }

    private void Multiply(double[] values, double[] result)
    {
        for (var i = 0; i < values.Length; ++i)
        {
            if (_isFixed[i])
            {
                result[i] = 0.0;
                continue;
            }

            var sum = _diagonal[i] * values[i];
            for (var j = _starts[i]; j < _starts[i + 1]; ++j)
                sum -= _neighbors[j].Weight * values[_neighbors[j].Point];
            result[i] = sum;
        }
    }
}
