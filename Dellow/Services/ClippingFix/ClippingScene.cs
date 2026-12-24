using Dellow.Services.ModelViewer;

namespace Dellow.Services.ClippingFix;

/// <summary> A mesh of a model in the game, or of a mod. </summary>
public readonly record struct MeshKey(string ModelPath, int MeshIndex);

/// <summary> The gear and the skin of a character as one list of points, with what is needed to compare them. </summary>
internal sealed class ClippingScene
{
    // Points this close are the same one. Models have many of them, for example where the texture has a seam.
    private const float SamePoint = 0.00005f;
    // How far apart the places are where the skin is checked.
    private const float SampleSpacing = 0.008f;
    private const int MaximumSplits = 6;
    // Small parts, such as buckles, keep their shape and only move as a whole.
    private const float RigidPartSize = 0.05f;
    // The same for larger ones that do not bend at all, such as armor plates.
    private const float StiffPartSize = 0.2f;

    /// <param name="Start"> The number of its first point in the lists of the scene. </param>
    public sealed record Part(MeshKey Key, int Start, ViewerMesh Mesh);

    /// <summary> A place on the skin, between the three corners of a triangle. </summary>
    public readonly record struct Sample(int A, int B, int C, Vector3 Weights, float Area);

    public IReadOnlyList<Part> Parts { get; }
    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }
    public ViewerBoneWeights[] Weights { get; }

    /// <summary> Three points for each triangle of the gear. </summary>
    public int[] Cloth { get; }

    /// <summary> Three points for each triangle of the skin. </summary>
    public int[] Skin { get; }

    /// <summary> The points that the gear uses. </summary>
    public int[] ClothPoints { get; }

    public Sample[] Samples { get; }

    /// <summary> The first of all points in the same place. </summary>
    public int[] Same { get; }

    /// <summary> The connected part of the gear that each point is in, or -1. </summary>
    public int[] Piece { get; }

    /// <summary> Whether a connected part must not change its shape. </summary>
    public bool[] IsRigid { get; }

    /// <summary> Whether a connected part is so small that it only decorates what is below it, such as rings and nails. </summary>
    public bool[] IsSmall { get; }

    /// <summary> The middle of the open edges of the gear, such as hems. </summary>
    public Vector3[] Edges { get; }

    public ClippingScene(ViewerModel model)
    {
        var parts = new List<Part>();
        var count = 0;
        // Without a place in a model, it is something that the viewer put together itself.
        foreach (var mesh in model.Meshes.Where(mesh => mesh.MeshIndex >= 0 && (mesh.IsGear || mesh.IsSkin)))
        {
            parts.Add(new Part(new MeshKey(mesh.ModelPath, mesh.MeshIndex), count, mesh));
            count += mesh.Vertices.Length;
        }

        Parts = parts;
        var vertices = parts.SelectMany(part => part.Mesh.Vertices).ToArray();
        Positions = Array.ConvertAll(vertices, vertex => vertex.Position);
        Normals = Array.ConvertAll(vertices, vertex => vertex.Normal);
        Weights = Array.ConvertAll(vertices, vertex => vertex.Weights);
        Cloth = GetTriangles(false);
        Skin = GetTriangles(true);
        ClothPoints = Cloth.Distinct().ToArray();
        Same = FindSame();
        (Piece, IsRigid, IsSmall) = FindPieces();
        Edges = FindEdges();
        Samples = parts.Where(part => part.Mesh.IsSkin).SelectMany(CreateSamples).ToArray();
        return;

        int[] GetTriangles(bool isSkin)
            => parts.Where(part => part.Mesh.IsSkin == isSkin)
                .SelectMany(part => part.Mesh.Indices.Select(index => part.Start + index)).ToArray();
    }

    private int[] FindSame()
    {
        var known = new Dictionary<(int, int, int), int>();
        var result = new int[Positions.Length];
        for (var i = 0; i < result.Length; ++i)
        {
            var place = Positions[i] / SamePoint;
            var key = ((int)MathF.Round(place.X), (int)MathF.Round(place.Y), (int)MathF.Round(place.Z));
            if (!known.TryGetValue(key, out var first))
                known[key] = first = i;
            result[i] = first;
        }

        return result;
    }

    private (int[] Piece, bool[] IsRigid, bool[] IsSmall) FindPieces()
    {
        var parent = Enumerable.Range(0, Positions.Length).ToArray();
        for (var i = 0; i < Cloth.Length; i += 3)
        {
            Join(Same[Cloth[i]], Same[Cloth[i + 1]]);
            Join(Same[Cloth[i]], Same[Cloth[i + 2]]);
        }

        var piece = new int[Positions.Length];
        Array.Fill(piece, -1);
        var isRigid = new List<bool>();
        var isSmall = new List<bool>();
        foreach (var group in ClothPoints.GroupBy(point => Find(Same[point])))
        {
            var minimum = new Vector3(float.MaxValue);
            var maximum = new Vector3(float.MinValue);
            var isStiff = true;
            var first = Weights[group.First()];
            foreach (var point in group)
            {
                piece[point] = isRigid.Count;
                minimum = Vector3.Min(minimum, Positions[point]);
                maximum = Vector3.Max(maximum, Positions[point]);
                isStiff = isStiff && IsEqual(first, Weights[point]);
            }

            var size = (maximum - minimum).Length();
            isSmall.Add(size < RigidPartSize);
            isRigid.Add(size < RigidPartSize || (isStiff && size < StiffPartSize));
        }

        return (piece, isRigid.ToArray(), isSmall.ToArray());

        int Find(int point)
        {
            while (parent[point] != point)
                point = parent[point] = parent[parent[point]];
            return point;
        }

        void Join(int a, int b)
            => parent[Find(a)] = Find(b);
    }

    private static bool IsEqual(in ViewerBoneWeights a, in ViewerBoneWeights b)
    {
        for (var i = 0; i < ViewerBoneWeights.Count; ++i)
            if (a.Amounts[i] != b.Amounts[i] || (a.Amounts[i] > 0 && a.Bones[i] != b.Bones[i]))
                return false;
        return true;
    }

    private Vector3[] FindEdges()
    {
        var counts = new Dictionary<(int, int), int>();
        for (var i = 0; i < Cloth.Length; i += 3)
            for (var j = 0; j < 3; ++j)
            {
                var (a, b) = (Same[Cloth[i + j]], Same[Cloth[i + (j + 1) % 3]]);
                if (a == b)
                    continue;

                var key = a < b ? (a, b) : (b, a);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }

        return counts.Where(item => item.Value == 1)
            .Select(item => (Positions[item.Key.Item1] + Positions[item.Key.Item2]) / 2f).ToArray();
    }

    /// <summary> Spreads places evenly, since some bodies have large triangles that gear can cut through in the middle. </summary>
    private static IEnumerable<Sample> CreateSamples(Part part)
    {
        var (_, start, mesh) = part;
        for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
        {
            var (a, b, c) = (mesh.Vertices[mesh.Indices[i]].Position, mesh.Vertices[mesh.Indices[i + 1]].Position,
                mesh.Vertices[mesh.Indices[i + 2]].Position);
            var longest = MathF.Sqrt(MathF.Max(Vector3.DistanceSquared(a, b),
                MathF.Max(Vector3.DistanceSquared(b, c), Vector3.DistanceSquared(c, a))));
            var splits = Math.Clamp((int)MathF.Round(longest / SampleSpacing), 1, MaximumSplits);
            var area = Vector3.Cross(b - a, c - a).Length() / 2f / (splits * splits);
            if (area <= 0f)
                continue;

            for (var row = 0; row < splits; ++row)
                for (var column = 0; column < 2 * (splits - row) - 1; ++column)
                {
                    // The middle of each of the smaller triangles, every other one of which is upside down.
                    var isDown = column % 2 == 1;
                    var v = (row + (isDown ? 2f / 3f : 1f / 3f)) / splits;
                    var u = (column / 2 + (isDown ? 2f / 3f : 1f / 3f)) / splits;
                    yield return new Sample(start + mesh.Indices[i], start + mesh.Indices[i + 1], start + mesh.Indices[i + 2],
                        new Vector3(1f - u - v, u, v), area);
                }
        }
    }
}
