using System.Buffers.Binary;
using Dellow.Services.ModelViewer;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.ModelStructs;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// The ears of Miqo'te are a part of the hair, and the skin inside of them is a part of the face. Most mods for tails have
/// ears of their own in the model of the tail, and hairstyles that go with them have none.
/// </summary>
public static class TailEars
{
    internal const string EarBone = "j_mimi";
    internal const string HeadBone = "j_kao";
    // Ears also follow the head where they start.
    private const float SmallestShare = 0.25f;
    private const float SmallestWeight = 0.3f;
    // Everything else on the head is only a part of it if most of it is there.
    private const float SmallestHeadShare = 0.5f;

    // The ears, and what else can be on a head.
    private static readonly string[] HeadBones = [EarBone, HeadBone, "j_kubi", "j_kami", "j_zer", "j_f_", "j_ago", "j_ex_h", "j_ear", "n_ear"];

    /// <summary> Whether anything that is shown in the most detailed level of the model follows the ears. </summary>
    /// <param name="isShown"> Whether something with this attribute is shown. </param>
    public static bool HasEars(MdlFile model, Func<string, bool> isShown)
    {
        return FindEars(model).Any(item => item.Lod == 0 && IsAnyShown(item.Mesh, item.IsEar));

        bool IsAnyShown(int number, bool[] isEar)
        {
            var mesh = model.Meshes[number];
            var indices = GetIndices(model, number, 0);
            foreach (var part in model.SubMeshes.AsSpan(mesh.SubMeshIndex, mesh.SubMeshCount))
            {
                if (!IsShown(model, part.AttributeIndexMask, isShown))
                    continue;
                for (var i = (int)(part.IndexOffset - mesh.StartIndex); i < part.IndexOffset - mesh.StartIndex + part.IndexCount; ++i)
                    if (isEar[ReadIndex(indices, i)])
                        return true;
            }

            return false;
        }
    }

    /// <summary>
    /// The game stretches the heads of some races more to one side, and has the ears at another place. Ears of a tail would
    /// come apart, so this only moves and resizes everything on the head as one piece.
    /// </summary>
    internal static IEnumerable<KeyValuePair<string, TransformMatrix>> GetMatrices(MdlFile model, RacialModelDeformer deformer)
    {
        if (!model.Bones.Contains(HeadBone) || deformer.GetMatrix(HeadBone) is not { } head
            || PartAdjustment.GetCenter(RacialModelDeformer.ReadVertices(model), vertex => vertex.GetWeight(HeadBone)) is not { } center)
            return [];

        var size = MathF.Cbrt(MathF.Abs(head.Determinant()));
        if (!float.IsFinite(size) || size <= 0f)
            return [];

        var matrix = new TransformMatrix(Vector3.UnitX * size, Vector3.UnitY * size, Vector3.UnitZ * size, head * center - center * size);
        return model.Bones.Where(bone => bone == HeadBone || bone.StartsWith(EarBone, StringComparison.Ordinal)).Distinct()
            .Select(bone => KeyValuePair.Create(bone, matrix));
    }

    /// <summary> Where an ear starts and how its bone is turned, or null if nothing follows it. </summary>
    internal static TransformMatrix? GetFrame(MdlFile model, string bone)
    {
        // The start of an ear follows both the ear and the head.
        if (PartAdjustment.GetCenter(RacialModelDeformer.ReadVertices(model), vertex => vertex.GetWeight(bone) * vertex.GetWeight(HeadBone)) is not { } center)
            return null;

        // The bones are turned the same way for almost all races.
        var side = bone.EndsWith("_r", StringComparison.Ordinal) ? -1f : 1f;
        var along = Vector3.Normalize(new Vector3(side * 0.579f, 0.406f, -0.707f));
        var third = Vector3.Normalize(new Vector3(0.283f, side * 0.714f, side * 0.641f));
        return new TransformMatrix(along, Vector3.Cross(third, along), third, center);
    }

    /// <summary> A part is hidden if any of its attributes is. These are bits by their place in the list. </summary>
    internal static bool IsShown(MdlFile model, uint mask, Func<string, bool> isShown)
        => !model.Attributes.Take(32).Index().Any(item => (mask & (1u << item.Index)) != 0 && !isShown(item.Item));

    /// <summary> Takes the ears out of hair or a face. Everything else stays, also the shapes for hats. </summary>
    /// <param name="isTail"> Whether this is a tail. Earrings and the like on its head go with the ears then. </param>
    /// <returns> Whether there were any. </returns>
    public static bool RemoveFrom(MdlFile model, bool isTail = false)
    {
        var ears = FindEars(model).ToArray();
        if (isTail && ears.Length > 0)
            ears = [.. ears, .. FindPieces(model, FindOnHead, SmallestHeadShare)];
        foreach (var (mesh, lod, isEar) in ears)
        {
            var indices = GetIndices(model, mesh, lod);
            var start = model.Meshes[mesh].StartIndex;
            // Shapes replace corners, which must not bring anything back.
            foreach (var shape in model.Shapes)
                foreach (var part in model.ShapeMeshes.AsSpan(shape.ShapeMeshStartIndex[lod], shape.ShapeMeshCount[lod]))
                    if (part.MeshIndexOffset == start)
                        foreach (ref var value in model.ShapeValues.AsSpan((int)part.ShapeValueOffset, (int)part.ShapeValueCount))
                            if (value.BaseIndicesIndex < indices.Length / sizeof(ushort) && isEar[ReadIndex(indices, value.BaseIndicesIndex)])
                                value.ReplacingVertexIndex = 0;

            for (var i = 0; i + 2 < indices.Length / sizeof(ushort); i += 3)
                if (isEar[ReadIndex(indices, i)])
                    indices.Slice(i * sizeof(ushort), 3 * sizeof(ushort)).Clear();
        }

        return ears.Length > 0;
    }

    /// <param name="isShown"> Whether something with this attribute is shown. </param>
    /// <returns> Only what a tail model has on the head, or null if there is nothing. </returns>
    public static MdlFile? TakeFrom(MdlFile tail, Func<string, bool> isShown)
    {
        if (!HasEars(tail, isShown))
            return null;

        // The settings of the other mod may use the same names for something else.
        for (var i = 0; i < tail.SubMeshes.Length; ++i)
        {
            if (!IsShown(tail, tail.SubMeshes[i].AttributeIndexMask, isShown))
                tail.SubMeshes[i].IndexCount = 0;
            tail.SubMeshes[i].AttributeIndexMask = 0;
        }

        return BodyModelWriter.Write(tail, [(tail, mesh => FindOnHead(tail, mesh, 0))]) is { } data ? new MdlFile(data) : null;
    }

    /// <summary> A model with only what is left of another one, or null if that is nothing. </summary>
    public static MdlFile? CopyParts(MdlFile model)
        => BodyModelWriter.Write(model, [(model, mesh => Enumerable.Repeat(true, model.Meshes[mesh].VertexCount).ToArray())]) is { } data
            ? new MdlFile(data)
            : null;

    /// <summary> Puts a tail and what <see cref="TakeFrom"/> returns in one model. </summary>
    public static MdlFile Combine(MdlFile tail, MdlFile ears)
        => new(BodyModelWriter.Write(tail, new[] { tail, ears }.Select(model
            => (model, (Func<int, bool[]>)(mesh => Enumerable.Repeat(true, model.Meshes[mesh].VertexCount).ToArray()))))
               ?? throw new InvalidDataException("The tail and the ears are empty."));

    /// <summary> Takes the parts out that the settings of a mod hide, so that the model looks the same without them. </summary>
    /// <param name="isShown"> Whether something with this attribute is shown. </param>
    /// <param name="isSetting"> Whether an attribute is only for the settings of mods. </param>
    public static void ApplySettings(MdlFile model, Func<string, bool> isShown, Func<string, bool> isSetting)
    {
        var settings = model.Attributes.Take(32).Index().Where(item => isSetting(item.Item)).Aggregate(0u, (mask, item) => mask | (1u << item.Index));
        for (var i = 0; i < model.SubMeshes.Length; ++i)
        {
            if (!IsShown(model, model.SubMeshes[i].AttributeIndexMask, isShown))
                model.SubMeshes[i].IndexCount = 0;
            model.SubMeshes[i].AttributeIndexMask &= ~settings;
        }
    }

    /// <returns> For each point of a mesh, whether it is on the head. </returns>
    private static bool[] FindOnHead(MdlFile model, int mesh, int lod)
    {
        return RacialModelDeformer.ReadWeights(model, model.Meshes[mesh], model.VertexDeclarations[mesh].VertexElements, lod)
            .Select(weights => weights.Sum(item => IsOnHead(item.Bone) ? item.Weight : -item.Weight) > 0f).ToArray();

        static bool IsOnHead(string bone)
            => HeadBones.Any(name => bone.StartsWith(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> The meshes that have ears, and which of their points belong to these. </summary>
    internal static IEnumerable<(int Mesh, int Lod, bool[] IsEar)> FindEars(MdlFile model)
        => model.Bones.Any(bone => bone.StartsWith(EarBone, StringComparison.OrdinalIgnoreCase)) ? FindPieces(model, FindMoved, SmallestShare) : [];

    /// <param name="find"> Tells for each point of a mesh in a level whether it counts. </param>
    /// <param name="smallestShare"> How many of the points of a connected piece have to count. </param>
    private static IEnumerable<(int Mesh, int Lod, bool[] IsIncluded)> FindPieces(MdlFile model, Func<MdlFile, int, int, bool[]> find, float smallestShare)
    {
        for (var i = 0; i < model.Meshes.Length; ++i)
        {
            var lod = RacialModelDeformer.FindLod(model, i);
            if (lod < 0 || lod >= model.LodCount || model.Meshes[i].VertexCount == 0 || model.Meshes[i].IndexCount == 0)
                continue;

            var isIncluded = FindPieces(model, i, lod, find(model, i, lod), smallestShare);
            if (isIncluded.Contains(true))
                yield return (i, lod, isIncluded);
        }
    }

    /// <returns> For each point of a mesh, whether it follows the ears at least partly. </returns>
    private static bool[] FindMoved(MdlFile model, int number, int lod)
        => RacialModelDeformer.ReadWeights(model, model.Meshes[number], model.VertexDeclarations[number].VertexElements, lod)
            .Select(weights => weights.Where(item => item.Bone.StartsWith(EarBone, StringComparison.OrdinalIgnoreCase))
                .Sum(item => item.Weight) >= SmallestWeight).ToArray();

    /// <summary> Finds the connected pieces that have enough of the points. </summary>
    private static bool[] FindPieces(MdlFile model, int number, int lod, bool[] isWanted, float smallestShare)
    {
        var mesh = model.Meshes[number];
        var result = new bool[mesh.VertexCount];
        if (!isWanted.Contains(true))
            return result;

        // Points at the same place belong together, even if the texture has a seam there.
        var parents = Enumerable.Range(0, mesh.VertexCount).ToArray();
        var places = new Dictionary<Vector3, int>();
        var positions = RacialModelDeformer.ReadPositions(model, number, lod).Positions;
        for (var i = 0; i < positions.Length; ++i)
            if (!places.TryAdd(positions[i], i))
                Join(i, places[positions[i]]);
        var indices = GetIndices(model, number, lod);
        var isUsed = new bool[mesh.VertexCount];
        for (var i = 0; i + 2 < indices.Length / sizeof(ushort); i += 3)
        {
            var (a, b, c) = (ReadIndex(indices, i), ReadIndex(indices, i + 1), ReadIndex(indices, i + 2));
            if (a == b || b == c || a == c)
                continue;

            Join(a, b);
            Join(b, c);
            isUsed[a] = isUsed[b] = isUsed[c] = true;
        }

        var pieces = Enumerable.Range(0, mesh.VertexCount).Where(i => isUsed[i]).GroupBy(Find)
            .Where(piece => piece.Average(i => isWanted[i] ? 1f : 0f) >= smallestShare)
            .Select(piece => piece.Key).ToHashSet();
        for (var i = 0; i < result.Length; ++i)
            result[i] = isUsed[i] && pieces.Contains(Find(i));
        return result;

        int Find(int point)
        {
            while (parents[point] != point)
                point = parents[point] = parents[parents[point]];
            return point;
        }

        void Join(int first, int second)
            => parents[Find(first)] = Find(second);
    }

    private static Span<byte> GetIndices(MdlFile model, int number, int lod)
    {
        MeshStruct mesh = model.Meshes[number];
        return model.RemainingData.AsSpan(checked((int)(model.IndexOffset[lod] + mesh.StartIndex * sizeof(ushort))),
            checked((int)mesh.IndexCount * sizeof(ushort)));
    }

    private static ushort ReadIndex(ReadOnlySpan<byte> indices, int number)
        => BinaryPrimitives.ReadUInt16LittleEndian(indices[(number * sizeof(ushort))..]);
}
