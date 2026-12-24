using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.ClippingFix;

/// <summary> Puts the moves of the clipping fixer into copies of the models of a look. </summary>
public static class GearReshaper
{
    // How far the less detailed versions of a model can be from the most detailed one.
    private const float DetailReach = 0.02f;

    /// <summary> Creates the same look with reshaped gear. The files of the snapshot are not changed. </summary>
    /// <param name="reader"> Nothing else may use it at the same time. </param>
    public static OutfitLabLook Apply(SnapshotModelReader reader, IReadOnlyDictionary<MeshKey, Vector3[]> moves,
        IReadOnlyList<string> problems)
    {
        var look = reader.Files.Look;
        var newFiles = (look.NewFiles as NewFiles)?.Clone() ?? new NewFiles();
        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        foreach (var group in moves.GroupBy(item => item.Key.ModelPath, StringComparer.OrdinalIgnoreCase))
        {
            var (model, matrices) = reader.ReadOriginalModel(group.Key);
            Move(model, group.ToDictionary(item => item.Key.MeshIndex, item => item.Value), matrices);
            files[group.Key] = newFiles.Add(model.Write(), look.Files.GetValueOrDefault(group.Key));
            swaps.Remove(group.Key);
        }

        return new OutfitLabLook(look with { Files = files, Swaps = swaps, NewFiles = newFiles }, newFiles, problems);
    }

    /// <param name="moves"> How far each point of a mesh moves on the character. </param>
    /// <param name="matrices"> How the model is reshaped for the character after this. </param>
    private static void Move(MdlFile model, Dictionary<int, Vector3[]> moves, IReadOnlyDictionary<int, TransformMatrix[]> matrices)
    {
        foreach (var (index, own) in moves)
            MoveShapes(model, index, own);

        // What is farther away looks the same, but has fewer points. Skin has other materials, and stays.
        var details = moves.GroupBy(item => model.Meshes[item.Key].MaterialIndex).ToDictionary(group => group.Key, group =>
        {
            var points = group.SelectMany(item => RacialModelDeformer.ReadPositions(model, item.Key, 0).Positions).ToArray();
            return (Grid: new PointGrid(points, DetailReach), Moves: group.SelectMany(item => item.Value).ToArray());
        });
        var largest = 0f;
        for (var i = 0; i < model.Meshes.Length; ++i)
        {
            var lod = RacialModelDeformer.FindLod(model, i);
            if (lod == RacialModelDeformer.UnusedLod || model.Meshes[i].VertexCount == 0)
                continue;

            var (element, positions) = RacialModelDeformer.ReadPositions(model, i, lod);
            if (!moves.TryGetValue(i, out var own))
            {
                if (lod == 0 || !details.TryGetValue(model.Meshes[i].MaterialIndex, out var detail))
                    continue;

                own = Array.ConvertAll(positions, position => FindNearest(detail.Grid, detail.Moves, position));
            }

            var ownMatrices = matrices.GetValueOrDefault(i);
            for (var j = 0; j < positions.Length; ++j)
            {
                if (own[j] == Vector3.Zero)
                    continue;

                var move = own[j];
                if (ownMatrices != null && ownMatrices[j].TryInvert(out var back))
                    move = back * new Vector4(move, 0f);
                largest = MathF.Max(largest, move.Length());
                RacialModelDeformer.WriteVector(RacialModelDeformer.LocateElement(model, model.Meshes[i], lod, element, j),
                    element.Type, new Vector4(positions[j] + move, 1f), true);
            }
        }

        Extend(ref model.BoundingBoxes, largest);
        Extend(ref model.ModelBoundingBoxes, largest);
        model.Radius += largest;
    }

    /// <summary> Shapes replace some points with others, and only one of the two was shown. The other one moves along. </summary>
    private static void MoveShapes(MdlFile model, int index, Vector3[] moves)
    {
        var mesh = model.Meshes[index];
        var start = checked((int)(model.IndexOffset[0] + mesh.StartIndex * sizeof(ushort)));
        var original = (Vector3[])moves.Clone();
        foreach (var shape in model.ShapeMeshes.Where(shape => shape.MeshIndexOffset == mesh.StartIndex))
            foreach (var value in model.ShapeValues.Skip((int)shape.ShapeValueOffset).Take((int)shape.ShapeValueCount))
            {
                if (value.BaseIndicesIndex >= mesh.IndexCount)
                    continue;

                int point = BitConverter.ToUInt16(model.RemainingData, start + value.BaseIndicesIndex * sizeof(ushort));
                int other = value.ReplacingVertexIndex;
                if (point >= moves.Length || other >= moves.Length)
                    continue;

                if (original[other] == Vector3.Zero && original[point] != Vector3.Zero)
                    moves[other] = original[point];
                else if (original[point] == Vector3.Zero && original[other] != Vector3.Zero)
                    moves[point] = original[other];
            }
    }

    private static Vector3 FindNearest(PointGrid grid, Vector3[] moves, Vector3 position)
    {
        var result = Vector3.Zero;
        var nearest = float.MaxValue;
        grid.Visit(position, (index, distance) =>
        {
            if (distance < nearest)
                (nearest, result) = (distance, moves[index]);
        });
        return result;
    }

    private static void Extend(ref Lumina.Data.Parsing.MdlStructs.BoundingBoxStruct box, float length)
    {
        for (var i = 0; i < 3; ++i)
        {
            box.Min[i] -= length;
            box.Max[i] += length;
        }
    }
}
