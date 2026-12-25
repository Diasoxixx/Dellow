namespace Dellow.Services.ClippingFix;

/// <summary>
/// Finds how the surface of gear turns when its points move, so that the light on it can turn along. This never replaces the
/// directions of a model, since those can have hard edges, or be smoother than the surface on purpose.
/// </summary>
internal sealed class SurfaceTurner
{
    // Points this close are the same one. Models have many of them, for example where the texture has a seam.
    private const float SamePoint = 0.0001f;
    // Twice the area of a triangle, in square meters. The direction of smaller ones is not exact enough.
    private const float SmallestArea = 1e-8f;
    // How much triangles count that do not face the same way as the point, such as the other side of an edge.
    private const float OtherSide = 0.05f;
    private const int MaximumStepCount = 20;
    // Below this, nothing changes in a way that a model can store.
    private const float SmallestTurn = 1e-4f;

    /// <summary> How much a triangle changes, times its area. </summary>
    private readonly record struct Face(Vector3 Normal, Matrix4x4 Change, float Area, bool IsChanged);

    private static readonly ParallelOptions Threads = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    private readonly Vector3[] _positions;
    private readonly Vector3[] _moves;
    private readonly Vector3[] _normals;

    private SurfaceTurner(IReadOnlyList<ReshapedMesh> meshes)
    {
        _positions = meshes.SelectMany(mesh => mesh.Positions).ToArray();
        _moves = meshes.SelectMany(mesh => mesh.Moves).ToArray();
        _normals = meshes.SelectMany(mesh => mesh.Normals).ToArray();
    }

    /// <param name="meshes"> All meshes that can touch each other. </param>
    /// <returns> How each point of each mesh turns, or null where nothing does. </returns>
    public static IReadOnlyList<Quaternion?[]> GetTurns(IReadOnlyList<ReshapedMesh> meshes)
        => new SurfaceTurner(meshes).Run(meshes);

    private Quaternion?[][] Run(IReadOnlyList<ReshapedMesh> meshes)
    {
        // Points of shapes are not in any triangle until the shape is shown.
        var shown = new List<int>();
        var hidden = new List<int>();
        var start = 0;
        foreach (var mesh in meshes)
        {
            shown.AddRange(mesh.Corners.Select(corner => start + corner));
            hidden.AddRange(mesh.ShapeCorners.Select(corner => start + corner));
            start += mesh.Positions.Length;
        }

        var (places, placeCount) = FindPlaces();
        var faces = CreateFaces([.. shown, .. hidden]);
        var (starts, around) = Connect(shown, 0, places, placeCount);
        var (shapeStarts, shapeAround) = Connect(hidden, shown.Count / 3, places, placeCount);

        var turns = new Quaternion?[_positions.Length];
        var isMissing = new bool[_positions.Length];
        Parallel.For(0, turns.Length, Threads, i =>
        {
            var place = places[i];
            var own = around.AsSpan(starts[place]..starts[place + 1]);
            if (!HasArea(own, faces))
                own = shapeAround.AsSpan(shapeStarts[place]..shapeStarts[place + 1]);
            isMissing[i] = !TryGetTurn(own, faces, _normals[i], out turns[i]);
        });
        FillMissing(turns, isMissing);

        var result = new Quaternion?[meshes.Count][];
        start = 0;
        for (var i = 0; i < result.Length; ++i)
        {
            result[i] = turns[start..(start + meshes[i].Positions.Length)];
            start += result[i].Length;
        }

        return result;
    }

    private (int[] Places, int Count) FindPlaces()
    {
        // Much larger than the distance to look for, so that most points only need to look at one cell.
        const float cellSize = SamePoint * 8f;
        var cells = new Dictionary<(int, int, int), List<int>>();
        var firsts = new List<Vector3>();
        var result = new int[_positions.Length];
        for (var i = 0; i < result.Length; ++i)
            if (Find(_positions[i]) is var known and >= 0)
            {
                result[i] = known;
            }
            else
            {
                var (x, y, z) = GetCell(_positions[i]);
                if (!cells.TryGetValue((x, y, z), out var list))
                    cells[(x, y, z)] = list = [];
                list.Add(result[i] = firsts.Count);
                firsts.Add(_positions[i]);
            }

        return (result, firsts.Count);

        int Find(Vector3 position)
        {
            var from = GetCell(position - new Vector3(SamePoint));
            var to = GetCell(position + new Vector3(SamePoint));
            for (var x = from.X; x <= to.X; ++x)
                for (var y = from.Y; y <= to.Y; ++y)
                    for (var z = from.Z; z <= to.Z; ++z)
                        if (cells.TryGetValue((x, y, z), out var list))
                            foreach (var place in list)
                                if (Vector3.DistanceSquared(firsts[place], position) < SamePoint * SamePoint)
                                    return place;
            return -1;
        }

        static (int X, int Y, int Z) GetCell(Vector3 place)
            => ((int)MathF.Floor(place.X / cellSize), (int)MathF.Floor(place.Y / cellSize), (int)MathF.Floor(place.Z / cellSize));
    }

    private Face[] CreateFaces(int[] corners)
    {
        var result = new Face[corners.Length / 3];
        Parallel.For(0, result.Length, Threads, i =>
        {
            var (a, b, c) = (corners[i * 3], corners[i * 3 + 1], corners[i * 3 + 2]);
            var (ab, ac) = (_positions[b] - _positions[a], _positions[c] - _positions[a]);
            // The moves on their own are more exact than the places after them.
            var (moveB, moveC) = (_moves[b] - _moves[a], _moves[c] - _moves[a]);
            var before = Vector3.Cross(ab, ac);
            var after = Vector3.Cross(ab + moveB, ac + moveC);
            var area = before.Length();
            if (!(area > SmallestArea) || !(after.Length() > SmallestArea))
                return;

            var normal = before / area;
            var change = Multiply(Vector3.Cross(ac, normal), ab + moveB) + Multiply(Vector3.Cross(normal, ab), ac + moveC)
                                                                         + Multiply(before, Vector3.Normalize(after));
            result[i] = new Face(normal, change, area, moveB != Vector3.Zero || moveC != Vector3.Zero);
        });
        return result;

        // The matrix that turns the first one into the second one, times both lengths.
        static Matrix4x4 Multiply(Vector3 from, Vector3 to)
            => new(from.X * to.X, from.X * to.Y, from.X * to.Z, 0f, from.Y * to.X, from.Y * to.Y, from.Y * to.Z, 0f,
                from.Z * to.X, from.Z * to.Y, from.Z * to.Z, 0f, 0f, 0f, 0f, 0f);
    }

    /// <summary> The triangles around each place. </summary>
    private static (int[] Starts, int[] Faces) Connect(List<int> corners, int firstFace, int[] places, int placeCount)
    {
        var starts = new int[placeCount + 1];
        foreach (var corner in corners)
            ++starts[places[corner] + 1];
        for (var i = 0; i < placeCount; ++i)
            starts[i + 1] += starts[i];

        var next = starts[..^1];
        var result = new int[corners.Count];
        for (var i = 0; i < corners.Count; ++i)
            result[next[places[corners[i]]]++] = firstFace + i / 3;
        return (starts, result);
    }

    private static bool HasArea(ReadOnlySpan<int> around, Face[] faces)
    {
        foreach (var index in around)
            if (faces[index].Area > 0f)
                return true;
        return false;
    }

    /// <returns> False if there are no usable triangles. </returns>
    private static bool TryGetTurn(ReadOnlySpan<int> around, Face[] faces, Vector3 normal, out Quaternion? turn)
    {
        turn = null;
        var sum = default(Matrix4x4);
        var total = 0f;
        var isChanged = false;
        foreach (var index in around)
        {
            var face = faces[index];
            if (face.Area <= 0f)
                continue;

            // Both sides of thin cloth can use the same points, and turn in the same way.
            var facing = Vector3.Dot(face.Normal, normal);
            var share = OtherSide + facing * facing;
            sum += face.Change * share;
            total += face.Area * share;
            isChanged |= face.IsChanged;
        }

        if (total <= 0f)
            return false;
        if (!isChanged)
            return true;

        sum *= 1f / total;
        sum.M44 = 1f;
        // Without its stretching, the change is only a turn. Each step takes away about half of the rest.
        for (var i = 0; i < MaximumStepCount; ++i)
        {
            if (!(sum.GetDeterminant() > 1e-6f) || !Matrix4x4.Invert(sum, out var inverse))
                return false;

            var next = (sum + Matrix4x4.Transpose(inverse)) * 0.5f;
            var difference = next - sum;
            sum = next;
            if (GetLength(difference) < 1e-6f)
                break;
        }

        var result = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(sum));
        if (new Vector3(result.X, result.Y, result.Z).Length() * 2f > SmallestTurn)
            turn = result;
        return true;

        static float GetLength(in Matrix4x4 matrix)
            => new Vector3(matrix.M11, matrix.M12, matrix.M13).Length() + new Vector3(matrix.M21, matrix.M22, matrix.M23).Length()
                                                                       + new Vector3(matrix.M31, matrix.M32, matrix.M33).Length();
    }

    /// <summary> Points without a surface of their own turn like the ones around them. </summary>
    private void FillMissing(Quaternion?[] turns, bool[] isMissing)
    {
        var known = Enumerable.Range(0, turns.Length).Where(i => !isMissing[i]).ToArray();
        if (known.Length is 0 || known.Length == turns.Length || known.All(i => turns[i] == null))
            return;

        var nearby = new NearbyPoints(Array.ConvertAll(known, i => _positions[i]));
        Parallel.For(0, turns.Length, Threads, i =>
        {
            if (!isMissing[i])
                return;

            var sum = default(Quaternion);
            nearby.Visit(_positions[i], (index, share) =>
            {
                var other = turns[known[index]] ?? Quaternion.Identity;
                sum += other * (Quaternion.Dot(sum, other) < 0f ? -share : share);
            });
            if (sum.LengthSquared() > 0f)
                turns[i] = Quaternion.Normalize(sum);
        });
    }
}
