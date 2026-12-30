using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Lumina.Data.Parsing;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.ClippingFix;

/// <summary> Puts new shapes of gear into copies of the models of a look, and turns the light on them along. </summary>
public static class GearReshaper
{
    // How much points count for the less detailed versions of a model that face away from them.
    private const float OtherSide = 0.02f;
    // A few points of a shape that is not shown can be part of something else that is.
    private const float SmallestShownShare = 0.25f;

    /// <summary> Creates the same look with reshaped gear. The files of the snapshot are not changed. </summary>
    /// <param name="reader"> Nothing else may use it at the same time. </param>
    /// <param name="moves"> How far each point moves on the character. Points that only a shape shows move along if they have none. </param>
    /// <param name="adjust"> Can change how the points of a mesh turn, and write more into it. Gets the path of its model. </param>
    internal static OutfitLabLook Apply(SnapshotModelReader reader, IReadOnlyDictionary<MeshKey, Vector3[]> moves,
        IReadOnlyList<string> problems, Action<string, ReshapedMesh, Quaternion?[]>? adjust = null)
    {
        var look = reader.Files.Look;
        var newFiles = (look.NewFiles as NewFiles)?.Clone() ?? new NewFiles();
        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        var models = new List<(string Path, MdlFile Model, IReadOnlyList<ReshapedMesh> Meshes)>();
        // The viewer can show a whole body that is not part of the look.
        foreach (var group in moves.Where(item => reader.Files.Exists(item.Key.ModelPath))
                     .GroupBy(item => item.Key.ModelPath, StringComparer.OrdinalIgnoreCase))
        {
            var (model, matrices) = reader.ReadOriginalModel(group.Key);
            models.Add((group.Key, model, Move(model, group.ToDictionary(item => item.Key.MeshIndex, item => item.Value), matrices)));
        }

        Write(models.Select(item => (item.Model, item.Meshes)).ToArray(),
            adjust == null ? null : (number, mesh, turns) => adjust(models[number].Path, mesh, turns));
        foreach (var (path, model, _) in models)
        {
            files[path] = newFiles.Add(model.Write(), look.Files.GetValueOrDefault(path));
            swaps.Remove(path);
        }

        return new OutfitLabLook(look with { Files = files, Swaps = swaps, NewFiles = newFiles }, newFiles, problems);
    }

    /// <summary> Finds how the points of all versions of a model move. Does not change it yet. </summary>
    /// <param name="moves"> How far each point of a mesh moves on the character. </param>
    /// <param name="matrices"> How the model is reshaped for the character after this. </param>
    /// <returns> Only the meshes that belong to what moves. </returns>
    internal static IReadOnlyList<ReshapedMesh> Move(MdlFile model, IReadOnlyDictionary<int, Vector3[]> moves,
        IReadOnlyDictionary<int, TransformMatrix[]> matrices)
    {
        foreach (var (index, own) in moves)
            MoveShapes(model, index, own);

        // Meshes can share their points, which must only move once.
        var meshes = Enumerable.Range(0, model.Meshes.Length)
            .Select(index => (Index: index, Lod: RacialModelDeformer.FindLod(model, index)))
            .Where(item => item.Lod != RacialModelDeformer.UnusedLod && model.Meshes[item.Index].VertexCount > 0)
            .GroupBy(item => model.VertexOffset[item.Lod] + model.Meshes[item.Index].VertexBufferOffset1)
            .Select(group => new ReshapedMesh(model, group.Select(item => item.Index).ToArray(), group.First().Lod,
                matrices.GetValueOrDefault(group.First().Index)))
            .ToArray();
        var visible = SnapshotModelReader.GetMeshIndices(model).ToHashSet();
        var details = meshes.Where(mesh => mesh.Indices.Any(visible.Contains)).ToArray();
        foreach (var mesh in details)
            foreach (var index in mesh.Indices)
                if (moves.TryGetValue(index, out var own))
                    for (var i = 0; i < Math.Min(own.Length, mesh.Moves.Length); ++i)
                        if (mesh.Moves[i] == Vector3.Zero && float.IsFinite(own[i].LengthSquared()))
                            mesh.Moves[i] = own[i];

        // Materials without any moves keep their shape, such as the skin when only the clothes are fixed.
        var moved = details.GroupBy(mesh => mesh.Material).Where(group => group.Any(mesh => mesh.Indices.Any(moves.ContainsKey)))
            .ToDictionary(group => group.Key, group => group.ToArray());
        if (moved.Count == 0)
            return [];

        // What is shown farther away, or as a shadow, has fewer points in other places.
        var sources = new Dictionary<int, MoveSource>();
        var still = details.Select(mesh => mesh.Material).Where(material => !moved.ContainsKey(material)).ToHashSet();
        var others = meshes.Except(details).Where(mesh => !still.Contains(mesh.Material)).ToArray();
        foreach (var mesh in others)
        {
            var material = moved.ContainsKey(mesh.Material) ? mesh.Material : -1;
            if (!sources.TryGetValue(material, out var source))
                sources[material] = source = new MoveSource(material < 0 ? details : moved[mesh.Material]);
            mesh.Moves = source.GetMoves(mesh);
        }

        return [.. moved.Values.SelectMany(group => group), .. others];
    }

    /// <summary> Changes the models. Gear can continue in the next piece, so the light needs all of them at once. </summary>
    /// <param name="adjust"> Can change how the points of a mesh turn. Gets the number of its model. </param>
    internal static void Write(IReadOnlyList<(MdlFile Model, IReadOnlyList<ReshapedMesh> Meshes)> models,
        Action<int, ReshapedMesh, Quaternion?[]>? adjust = null)
    {
        var largest = new float[models.Count];
        foreach (var lod in models.SelectMany((item, i) => item.Meshes.Select(mesh => (Mesh: mesh, Model: i))).GroupBy(item => item.Mesh.Lod))
        {
            var meshes = lod.ToArray();
            var turns = SurfaceTurner.GetTurns(Array.ConvertAll(meshes, item => item.Mesh));
            for (var i = 0; i < meshes.Length; ++i)
            {
                adjust?.Invoke(meshes[i].Model, meshes[i].Mesh, turns[i]);
                largest[meshes[i].Model] = MathF.Max(largest[meshes[i].Model], meshes[i].Mesh.Write(turns[i]));
            }
        }

        for (var i = 0; i < largest.Length; ++i)
        {
            var model = models[i].Model;
            Extend(ref model.BoundingBoxes, largest[i]);
            Extend(ref model.ModelBoundingBoxes, largest[i]);
            model.Radius += largest[i];
        }
    }

    /// <summary>
    /// Shapes replace some points with others. If only one of the two was shown when the moves were made, the other one moves
    /// along. If both have moves, a point without one is meant to stay.
    /// </summary>
    private static void MoveShapes(MdlFile model, int index, Vector3[] moves)
    {
        var corners = RacialModelDeformer.ReadIndices(model, model.Meshes[index], 0);
        var original = (Vector3[])moves.Clone();
        foreach (var values in RacialModelDeformer.GetShapeValues(model, model.Meshes[index], 0))
        {
            var pairs = values.Where(value => value.BaseIndicesIndex < corners.Length)
                .Select(value => (Point: (int)corners[value.BaseIndicesIndex], Other: (int)value.ReplacingVertexIndex))
                .Where(pair => pair.Point < moves.Length && pair.Other < moves.Length
                               && (original[pair.Point] != Vector3.Zero || original[pair.Other] != Vector3.Zero))
                .ToArray();
            var isPointHidden = pairs.Count(pair => original[pair.Point] != Vector3.Zero) < pairs.Length * SmallestShownShare;
            var isOtherHidden = pairs.Count(pair => original[pair.Other] != Vector3.Zero) < pairs.Length * SmallestShownShare;
            foreach (var (point, other) in pairs)
                if (isOtherHidden && original[other] == Vector3.Zero)
                    moves[other] = original[point];
                else if (isPointHidden && original[point] == Vector3.Zero)
                    moves[point] = original[other];
        }
    }

    private static void Extend(ref MdlStructs.BoundingBoxStruct box, float length)
    {
        for (var i = 0; i < 3; ++i)
        {
            box.Min[i] -= length;
            box.Max[i] += length;
        }
    }

    /// <summary> The most detailed version of something, which tells the others how to move. </summary>
    private sealed class MoveSource(IReadOnlyList<ReshapedMesh> meshes)
    {
        private readonly NearbyPoints _points = new(meshes.SelectMany(mesh => mesh.Positions).ToArray());
        private readonly Vector3[] _moves = meshes.SelectMany(mesh => mesh.Moves).ToArray();
        private readonly Vector3[] _normals = meshes.SelectMany(mesh => mesh.Normals).ToArray();

        public Vector3[] GetMoves(ReshapedMesh mesh)
            => mesh.Positions.Select((position, i) =>
            {
                var sum = Vector3.Zero;
                var total = 0f;
                _points.Visit(position, (index, share) =>
                {
                    // Both legs can be this close to each other, but move apart.
                    var facing = MathF.Max(0f, Vector3.Dot(mesh.Normals[i], _normals[index]));
                    share *= OtherSide + facing * facing;
                    sum += _moves[index] * share;
                    total += share;
                });
                return total > 0f ? sum / total : Vector3.Zero;
            }).ToArray();
    }
}
