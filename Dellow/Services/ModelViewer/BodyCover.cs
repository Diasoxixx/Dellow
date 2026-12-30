namespace Dellow.Services.ModelViewer;

/// <summary>
/// Puts the body of the game only where the skin of a modded one is missing. Gear brings the skin it leaves visible, so a
/// modded body can have holes where its gear was. The shapes differ, so the rest has to go below the modded skin.
/// </summary>
internal sealed class BodyCover
{
    // Modded bodies can be this much larger than the one of the game.
    private const float Reach = 0.06f;
    // How far to the side the next point of the skin can be. Everything beyond is a hole.
    private const float Spacing = 0.015f;
    private const float Depth = 0.002f;
    private const float LargestTouch = 0.25f;
    private const float SamePoint = 0.0005f;
    // How far from the skin the rest still follows its shape.
    private const float BlendReach = 0.2f;
    private const float SmallestAgreement = 0.3f;

    private readonly Dictionary<(int X, int Y, int Z), List<(Vector3 Position, Vector3 Normal)>> _cells = [];

    public BodyCover(IEnumerable<ViewerMesh> skin)
    {
        foreach (var mesh in skin)
            foreach (var index in mesh.Indices.Distinct())
            {
                var vertex = mesh.Vertices[index];
                if (vertex.Normal.LengthSquared() < 0.0001f)
                    continue;

                var cell = GetCell(vertex.Position);
                if (!_cells.TryGetValue(cell, out var points))
                    _cells[cell] = points = [];
                points.Add((vertex.Position, Vector3.Normalize(vertex.Normal)));
            }
    }

    /// <summary> The parts of a mesh that the skin does not cover, or null if it covers all of it. </summary>
    public ViewerMesh? Fill(ViewerMesh mesh)
    {
        var vertices = (ViewerVertex[])mesh.Vertices.Clone();
        var used = mesh.Indices.Distinct().ToArray();
        var isCovered = new bool[vertices.Length];
        var moves = new List<(ViewerVertex Vertex, Vector3 Offset)>();
        var offsets = new Vector3?[used.Length];
        Parallel.For(0, used.Length, i => offsets[i] = FindMove(vertices[used[i]]));
        foreach (var (i, index) in used.Index())
            if (offsets[i] is { } offset)
            {
                isCovered[index] = true;
                moves.Add((vertices[index], offset));
                vertices[index] = vertices[index] with { Position = vertices[index].Position + offset };
            }

        var indices = new List<ushort>(mesh.Indices.Length);
        for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            if (!isCovered[mesh.Indices[i]] || !isCovered[mesh.Indices[i + 1]] || !isCovered[mesh.Indices[i + 2]])
                indices.AddRange(mesh.Indices.AsSpan(i, 3));
        if (indices.Count == 0)
            return null;

        // The rest follows the points around the hole, so that it gets the size of the modded body.
        Parallel.ForEach(used.Where(index => !isCovered[index]).ToArray(), index =>
            vertices[index] = vertices[index] with { Position = vertices[index].Position + Blend(vertices[index], moves) });
        return mesh with { Vertices = vertices, Indices = indices.ToArray() };
    }

    /// <summary> The parts of a mesh that are where this skin is, or null if there are none. </summary>
    public ViewerMesh? Take(ViewerMesh mesh)
    {
        var isCovered = new bool[mesh.Vertices.Length];
        Parallel.ForEach(mesh.Indices.Distinct().ToArray(), index => isCovered[index] = FindMove(mesh.Vertices[index]) != null);
        var indices = mesh.Indices.Chunk(3).Where(corners => corners.Length == 3 && corners.All(index => isCovered[index])).SelectMany(corners => corners).ToArray();
        return indices.Length == 0 ? null : mesh with { Indices = indices };
    }

    /// <summary> Leaves out what the skin covers, but only if that is a lot. Skins that only touch already fit together. </summary>
    public ViewerMesh? Trim(ViewerMesh mesh)
    {
        var rest = Fill(mesh);
        return rest == null || GetArea([rest]) < GetArea([mesh]) * (1f - LargestTouch) ? rest : mesh;
    }

    public static float GetArea(IEnumerable<ViewerMesh> meshes)
        => meshes.Sum(mesh => mesh.Indices.Chunk(3).Where(corners => corners.Length == 3).Sum(corners =>
        {
            var (a, b, c) = (mesh.Vertices[corners[0]].Position, mesh.Vertices[corners[1]].Position, mesh.Vertices[corners[2]].Position);
            return Vector3.Cross(b - a, c - a).Length() / 2f;
        }));

    /// <summary> How far a point next to a hole moves, which is less the farther it is from the skin. </summary>
    private static Vector3 Blend(ViewerVertex vertex, List<(ViewerVertex Vertex, Vector3 Offset)> moves)
    {
        var sum = Vector3.Zero;
        var total = 0f;
        var nearest = BlendReach;
        foreach (var (other, offset) in moves)
        {
            var distance = Vector3.Distance(vertex.Position, other.Position);
            if (distance >= BlendReach || Vector3.Dot(vertex.Normal, other.Normal) < SmallestAgreement)
                continue;

            var weight = 1f / (distance * distance + 0.0001f);
            sum += offset * weight;
            total += weight;
            nearest = MathF.Min(nearest, distance);
        }

        return total == 0f ? Vector3.Zero : sum / total * (1f - nearest / BlendReach);
    }

    /// <summary> How to move a point so that it is just below the skin, or null if there is no skin near it. </summary>
    private Vector3? FindMove(ViewerVertex vertex)
    {
        Vector3? result = null;
        var best = float.MaxValue;
        var (x, y, z) = GetCell(vertex.Position);
        for (var i = -1; i <= 1; ++i)
            for (var j = -1; j <= 1; ++j)
                for (var k = -1; k <= 1; ++k)
                {
                    if (!_cells.TryGetValue((x + i, y + j, z + k), out var points))
                        continue;

                    foreach (var (position, normal) in points)
                    {
                        var offset = vertex.Position - position;
                        var height = Vector3.Dot(offset, normal);
                        var side = (offset - normal * height).Length();
                        // The skin on the other side of an arm or leg does not count.
                        if (side > Spacing || MathF.Abs(height) > Reach || Vector3.Dot(vertex.Normal, normal) < 0f)
                            continue;

                        var score = side + MathF.Abs(height) * 0.3f;
                        if (score >= best)
                            continue;

                        best = score;
                        // Points that both have are where the two belong together.
                        result = offset.LengthSquared() < SamePoint * SamePoint ? Vector3.Zero : -normal * (height + Depth);
                    }
                }

        return result;
    }

    private static (int X, int Y, int Z) GetCell(Vector3 position)
        => ((int)MathF.Floor(position.X / Reach), (int)MathF.Floor(position.Y / Reach), (int)MathF.Floor(position.Z / Reach));
}
