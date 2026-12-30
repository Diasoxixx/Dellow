using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Lumina.Data.Parsing;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using MeshStruct = Penumbra.GameData.Files.ModelStructs.MeshStruct;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Reshapes models from one race to another. The game does the same when a race wears gear that was made for the race
/// it is derived from. Its matrices only lead from a race to the ones derived from it, so this goes back to the closest
/// common ancestor first, and from there to the new race.
/// </summary>
public sealed class RacialModelDeformer
{
    internal const byte UnusedLod = 255;

    private sealed record Step(IReadOnlyDictionary<string, TransformMatrix> Matrices, bool Invert);

    private sealed record MeshData(int Index, MeshStruct Mesh, int Lod, MdlStructs.VertexElement[] Elements,
        MdlStructs.VertexElement Position, Vector3[] Positions, Vector2[] Uvs,
        List<(string Bone, float Weight)>[] Weights);

    private static readonly IReadOnlyDictionary<string, TransformMatrix> NoMatrices =
        new Dictionary<string, TransformMatrix>();

    private readonly List<Step> _steps = [];

    /// <summary> The game is still running, and stutters if nothing is left for it. </summary>
    internal static readonly ParallelOptions LeaveCoresForGame = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    public readonly record struct Vertex(Vector3 Position, Vector2 Uv,
        IReadOnlyList<(string Bone, float Weight)> Weights)
    {
        public float GetWeight(string bone)
            => Weights.Where(item => item.Bone == bone).Sum(item => item.Weight);
    }

    public RacialModelDeformer(PbdFile deformers, GenderRace from, GenderRace to)
    {
        var fromPath = GetPathToRoot(deformers, from);
        var toPath = GetPathToRoot(deformers, to);
        var ancestor = fromPath.First(toPath.Contains);

        foreach (var race in fromPath.TakeWhile(race => race != ancestor))
            AddStep(deformers, race, true);
        foreach (var race in toPath.TakeWhile(race => race != ancestor).Reverse())
            AddStep(deformers, race, false);
    }

    /// <summary> Changes the shape of the model in place. </summary>
    /// <param name="model"> The model to change. </param>
    /// <param name="defaultBone"> The bone to follow for parts that are not connected to any bone the game can deform. </param>
    /// <param name="ownMatrices"> Bones that move in their own way instead of the one of the game. </param>
    /// <param name="fitter"> Moves the vertices after they were reshaped. </param>
    /// <param name="smooth"> Whether to even out differences between neighboring vertices. The game does not do this. </param>
    public void Apply(MdlFile model, string defaultBone, IReadOnlyDictionary<string, TransformMatrix>? ownMatrices = null,
        ExampleFitter? fitter = null, bool smooth = false)
    {
        ownMatrices ??= NoMatrices;
        if (_steps.Count == 0 && ownMatrices.Count == 0 && fitter == null)
            return;

        var meshes = ReadMeshes(model);
        // Shared by all meshes, so that parts that belong together do not come apart.
        var bones = ResolveBones(meshes, defaultBone, ownMatrices);
        var matrices = meshes.Select(mesh =>
        {
            // Every point only reads, so detailed models can use several cores here as well.
            var result = new TransformMatrix[mesh.Weights.Length];
            Parallel.For(0, result.Length, LeaveCoresForGame, i => result[i] = Blend(mesh.Weights[i], bones, defaultBone, ownMatrices));
            return result;
        }).ToArray();
        if (smooth)
            foreach (var lod in Enumerable.Range(0, meshes.Count).GroupBy(i => meshes[i].Lod))
                Smooth(model, lod.Select(i => (meshes[i], matrices[i])).ToArray());

        DeformMeshes(model, meshes, matrices, fitter);
    }

    /// <summary> How the game moves what follows one bone. Null if it has no data for this bone. </summary>
    internal TransformMatrix? GetMatrix(string bone)
        => IsKnown(bone) ? Blend([(bone, 1f)], new Dictionary<string, string> { [bone] = bone }, bone) : null;

    /// <summary> How each point of each mesh would be reshaped, by the number of the mesh. </summary>
    internal IReadOnlyDictionary<int, TransformMatrix[]> GetMatrices(MdlFile model, string defaultBone)
    {
        var meshes = ReadMeshes(model);
        var bones = ResolveBones(meshes, defaultBone, NoMatrices);
        return meshes.ToDictionary(mesh => mesh.Index,
            mesh => mesh.Weights.Select(weights => Blend(weights, bones, defaultBone)).ToArray());
    }

    /// <summary> Moves a model in place, or only what follows some of its bones. </summary>
    /// <param name="bones"> The bones to move, or null for all. </param>
    public static void Transform(MdlFile model, TransformMatrix matrix, IReadOnlySet<string>? bones)
    {
        var meshes = ReadMeshes(model);
        DeformMeshes(model, meshes, meshes.Select(mesh => mesh.Weights.Select(GetMatrix).ToArray()).ToArray(), null);
        return;

        TransformMatrix GetMatrix(List<(string Bone, float Weight)> weights)
        {
            if (bones == null || weights.All(item => bones.Contains(item.Bone)))
                return matrix;

            var part = weights.Where(item => bones.Contains(item.Bone)).Sum(item => item.Weight) / weights.Sum(item => item.Weight);
            return matrix * part + TransformMatrix.Identity * (1f - part);
        }
    }

    /// <summary> Moves what follows some bones, each in its own way. The rest stays. </summary>
    public static void Transform(MdlFile model, IReadOnlyDictionary<string, TransformMatrix> bones)
    {
        var meshes = ReadMeshes(model);
        DeformMeshes(model, meshes, meshes.Select(mesh => mesh.Weights.Select(GetMatrix).ToArray()).ToArray(), null);
        return;

        TransformMatrix GetMatrix(List<(string Bone, float Weight)> weights)
        {
            var total = weights.Sum(item => item.Weight);
            return total <= 0f || !weights.Exists(item => bones.ContainsKey(item.Bone))
                ? TransformMatrix.Identity
                : weights.Aggregate(TransformMatrix.Zero, (sum, item) => sum + bones.GetValueOrDefault(item.Bone, TransformMatrix.Identity) * (item.Weight / total));
        }
    }

    private static void DeformMeshes(MdlFile model, IReadOnlyList<MeshData> meshes, TransformMatrix[][] matrices,
        ExampleFitter? fitter)
    {
        var bounds = new Bounds();
        for (var i = 0; i < meshes.Count; ++i)
            DeformMesh(model, meshes[i], matrices[i], fitter, bounds);

        if (bounds.IsEmpty)
            return;

        // Only ever made larger, since models may leave room for shapes and physics on purpose.
        bounds.Extend(ref model.BoundingBoxes);
        bounds.Extend(ref model.ModelBoundingBoxes);
        model.Radius = Math.Max(model.Radius, bounds.Radius);
    }

    /// <summary> The vertices of the most detailed version of a model. </summary>
    /// <param name="hasWeights"> Whether to read the bones that they follow, which takes most of the time and memory. </param>
    public static IReadOnlyList<Vertex> ReadVertices(MdlFile model, bool hasWeights = true)
    {
        var meshes = ReadMeshes(model, true, hasWeights);
        var result = new List<Vertex>(meshes.Sum(mesh => mesh.Positions.Length));
        foreach (var mesh in meshes)
            for (var i = 0; i < mesh.Positions.Length; ++i)
                result.Add(new Vertex(mesh.Positions[i], mesh.Uvs[i], hasWeights ? mesh.Weights[i] : []));
        return result;
    }

    /// <param name="isOnlyDetailed"> Whether to leave out the versions that are shown from far away. </param>
    /// <param name="hasWeights"> Whether to read the bones that the points follow. </param>
    private static List<MeshData> ReadMeshes(MdlFile model, bool isOnlyDetailed = false, bool hasWeights = true)
    {
        var meshes = new List<MeshData>();
        var handled = new HashSet<uint>();
        for (var i = 0; i < model.Meshes.Length; ++i)
        {
            var mesh = model.Meshes[i];
            var lod = FindLod(model, i);
            if (lod != UnusedLod && mesh.VertexCount > 0 && handled.Add(model.VertexOffset[lod] + mesh.VertexBufferOffset1)
                && (lod == 0 || !isOnlyDetailed))
                meshes.Add(ReadMesh(model, i, lod, hasWeights));
        }

        return meshes;
    }

    private static List<GenderRace> GetPathToRoot(PbdFile deformers, GenderRace race)
    {
        var result = new List<GenderRace>();
        for (var deformer = deformers[race];; deformer = deformers.GetParent(deformer))
        {
            result.Add(deformer.GenderRace);
            if (deformers.RacialTree[deformer.TreeEntryIndex].ParentIndex < 0)
                return result;
        }
    }

    private void AddStep(PbdFile deformers, GenderRace race, bool invert)
    {
        var deformer = deformers[race].RacialDeformer;
        if (!deformer.IsEmpty)
            _steps.Add(new Step(deformer.DeformMatrices, invert));
    }

    internal static int FindLod(MdlFile model, int meshIndex)
    {
        for (var i = 0; i < model.LodCount; ++i)
        {
            var lod = model.Lods[i];
            if (Contains(lod.MeshIndex, lod.MeshCount) || Contains(lod.WaterMeshIndex, lod.WaterMeshCount)
                                                       || Contains(lod.ShadowMeshIndex, lod.ShadowMeshCount)
                                                       || Contains(lod.VerticalFogMeshIndex, lod.VerticalFogMeshCount))
                return i;
            if (i >= model.ExtraLods.Length)
                continue;

            var extra = model.ExtraLods[i];
            if (Contains(extra.LightShaftMeshIndex, extra.LightShaftMeshCount)
                || Contains(extra.GlassMeshIndex, extra.GlassMeshCount)
                || Contains(extra.MaterialChangeMeshIndex, extra.MaterialChangeMeshCount)
                || Contains(extra.CrestChangeMeshIndex, extra.CrestChangeMeshCount))
                return i;
        }

        return UnusedLod;

        bool Contains(int start, int count)
            => meshIndex >= start && meshIndex < start + count;
    }

    private static MeshData ReadMesh(MdlFile model, int meshIndex, int lod, bool hasWeights)
    {
        var mesh = model.Meshes[meshIndex];
        var elements = model.VertexDeclarations[meshIndex].VertexElements;
        var (position, positions) = ReadPositions(model, meshIndex, lod);
        return new MeshData(meshIndex, mesh, lod, elements, position, positions, ReadUvs(model, mesh, elements, lod),
            hasWeights ? ReadWeights(model, mesh, elements, lod) : []);
    }

    internal static (MdlStructs.VertexElement Element, Vector3[] Positions) ReadPositions(MdlFile model, int meshIndex, int lod)
    {
        var mesh = model.Meshes[meshIndex];
        var position = Find(model.VertexDeclarations[meshIndex].VertexElements, MdlFile.VertexUsage.Position)
                       ?? throw new InvalidDataException("The model has a mesh without positions.");
        if ((MdlFile.VertexType)position.Type is not (MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4
            or MdlFile.VertexType.Half4))
            throw new InvalidDataException($"The model stores its positions in an unknown way ({position.Type}).");

        var positions = new Vector3[mesh.VertexCount];
        for (var i = 0; i < positions.Length; ++i)
            positions[i] = ReadVector(LocateElement(model, mesh, lod, position, i), position.Type).AsVector3();
        return (position, positions);
    }

    /// <summary> Smooths all meshes of one level of detail together, so that they stay connected. </summary>
    private static void Smooth(MdlFile model, (MeshData Mesh, TransformMatrix[] Matrices)[] meshes)
    {
        var positions = meshes.SelectMany(item => item.Mesh.Positions).ToArray();
        var matrices = meshes.SelectMany(item => item.Matrices).ToArray();
        var corners = meshes.Select(item => ReadIndices(model, item.Mesh.Mesh, item.Mesh.Lod)).ToArray();
        var triangles = new List<(int, int, int)>(corners.Sum(indices => indices.Length / 3));
        var replacements = new List<SurfaceSmoother.Replacement>();
        var start = 0;
        foreach (var ((mesh, own), indices) in meshes.Zip(corners))
        {
            for (var i = 0; i + 2 < indices.Length; i += 3)
                if (Math.Max(indices[i], Math.Max(indices[i + 1], indices[i + 2])) < own.Length)
                    triangles.Add((start + indices[i], start + indices[i + 1], start + indices[i + 2]));

            foreach (var values in GetShapeValues(model, mesh.Mesh, mesh.Lod))
                foreach (var value in values)
                {
                    int corner = value.BaseIndicesIndex;
                    var first = corner - corner % 3;
                    if (first + 2 >= indices.Length || value.ReplacingVertexIndex >= own.Length
                                                    || indices.AsSpan(first, 3).ContainsAnyExceptInRange((ushort)0, (ushort)(own.Length - 1)))
                        continue;

                    replacements.Add(new SurfaceSmoother.Replacement(start + indices[corner], start + value.ReplacingVertexIndex,
                        start + indices[first + (corner + 1) % 3], start + indices[first + (corner + 2) % 3]));
                }

            start += own.Length;
        }

        SurfaceSmoother.Smooth(positions, triangles, replacements, matrices);
        start = 0;
        foreach (var (_, own) in meshes)
        {
            Array.Copy(matrices, start, own, 0, own.Length);
            start += own.Length;
        }
    }

    /// <summary> The corners of all triangles, or nothing if the model does not contain them. </summary>
    internal static ushort[] ReadIndices(MdlFile model, MeshStruct mesh, int lod)
    {
        var start = model.IndexOffset[lod] + 2L * mesh.StartIndex;
        if (start + 2L * mesh.IndexCount > model.RemainingData.Length)
            return [];

        var result = new ushort[mesh.IndexCount];
        for (var i = 0; i < result.Length; ++i)
            result[i] = BinaryPrimitives.ReadUInt16LittleEndian(model.RemainingData.AsSpan((int)start + 2 * i));
        return result;
    }

    /// <summary> The corners that each shape replaces in a mesh. Each level of detail has shapes of its own, and counts its corners from zero. </summary>
    internal static IEnumerable<IEnumerable<MdlStructs.ShapeValueStruct>> GetShapeValues(MdlFile model, MeshStruct mesh, int lod)
        => model.Shapes.SelectMany(shape => model.ShapeMeshes.Skip(shape.ShapeMeshStartIndex[lod]).Take(shape.ShapeMeshCount[lod]))
            .Where(part => part.MeshIndexOffset == mesh.StartIndex)
            .Select(part => model.ShapeValues.Skip((int)part.ShapeValueOffset).Take((int)part.ShapeValueCount));

    private static void DeformMesh(MdlFile model, MeshData data, TransformMatrix[] matrices, ExampleFitter? fitter, Bounds bounds)
    {
        var (_, mesh, lod, elements, position, positions, _, _) = data;
        var directions = elements.Where(IsDirection).ToArray();

        // Fitting compares each vertex with thousands of points, which is too slow for detailed models on one core.
        // Nothing else needs the old positions and matrices, so the new ones replace them.
        Parallel.For(0, positions.Length, LeaveCoresForGame, i =>
        {
            positions[i] = matrices[i] * positions[i];
            if (fitter == null)
                return;

            positions[i] = fitter.Move(positions[i], out var turn);
            matrices[i] = matrices[i].Append(turn);
        });

        for (var i = 0; i < positions.Length; ++i)
        {
            var (moved, matrix) = (positions[i], matrices[i]);
            WriteVector(Locate(position, i), position.Type, new Vector4(moved, 1f), true);
            bounds.Add(moved);

            foreach (var element in directions)
            {
                var span = Locate(element, i);
                if (!TryReadUsedDirection(span, element, out var value))
                    continue;

                var direction = value.AsVector3();
                var turned = (MdlFile.VertexUsage)element.Usage == MdlFile.VertexUsage.Normal
                    ? TransformNormal(matrix, direction)
                    : matrix * new Vector4(direction, 0f);
                if (turned.LengthSquared() > 1e-12f)
                    WriteVector(span, element.Type, new Vector4(Vector3.Normalize(turned), value.W), false);
            }
        }

        return;

        Span<byte> Locate(MdlStructs.VertexElement element, int vertex)
            => LocateElement(model, mesh, lod, element, vertex);
    }

    internal static Span<byte> LocateElement(MdlFile model, MeshStruct mesh, int lod,
        MdlStructs.VertexElement element, int vertex)
        => model.RemainingData.AsSpan(checked((int)(model.VertexOffset[lod] + mesh.VertexBufferOffset(element.Stream))
                                              + vertex * mesh.VertexBufferStride(element.Stream) + element.Offset));

    internal static MdlStructs.VertexElement? Find(MdlStructs.VertexElement[] elements, MdlFile.VertexUsage usage)
    {
        foreach (var element in elements)
            if (element.Usage == (byte)usage && element.UsageIndex == 0)
                return element;
        return null;
    }

    /// <summary> The first texture coordinates, or zero if there are none. </summary>
    internal static Vector2[] ReadUvs(MdlFile model, MeshStruct mesh, MdlStructs.VertexElement[] elements, int lod)
    {
        var result = new Vector2[mesh.VertexCount];
        if (Find(elements, MdlFile.VertexUsage.UV) is not { } element)
            return result;

        for (var i = 0; i < result.Length; ++i)
        {
            var data = LocateElement(model, mesh, lod, element, i);
            result[i] = (MdlFile.VertexType)element.Type switch
            {
                MdlFile.VertexType.Single2 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4
                    => new Vector2(ReadSingle(data, 0), ReadSingle(data, 1)),
                MdlFile.VertexType.Half2 or MdlFile.VertexType.Half4 => new Vector2(ReadHalf(data, 0), ReadHalf(data, 1)),
                _ => default
            };
        }

        return result;
    }

    /// <summary> The second texture coordinates. They are the other half of the first ones, or an element of their own. </summary>
    internal static Vector2[] ReadSecondUvs(MdlFile model, MeshStruct mesh, MdlStructs.VertexElement[] elements, int lod)
    {
        var result = new Vector2[mesh.VertexCount];
        if (Find(elements, MdlFile.VertexUsage.UV) is not { } element)
            return result;

        var hasBoth = (MdlFile.VertexType)element.Type is MdlFile.VertexType.Single4 or MdlFile.VertexType.Half4;
        if (!hasBoth)
        {
            var second = elements.Where(item => item is { Usage: (byte)MdlFile.VertexUsage.UV, UsageIndex: 1 }).ToArray();
            if (second.Length == 0)
                return result;
            element = second[0];
        }

        var first = hasBoth ? 2 : 0;
        for (var i = 0; i < result.Length; ++i)
        {
            var data = LocateElement(model, mesh, lod, element, i);
            result[i] = (MdlFile.VertexType)element.Type switch
            {
                MdlFile.VertexType.Single2 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4
                    => new Vector2(ReadSingle(data, first), ReadSingle(data, first + 1)),
                MdlFile.VertexType.Half2 or MdlFile.VertexType.Half4
                    => new Vector2(ReadHalf(data, first), ReadHalf(data, first + 1)),
                _ => default
            };
        }

        return result;
    }

    internal static List<(string Bone, float Weight)>[] ReadWeights(MdlFile model, MeshStruct mesh,
        MdlStructs.VertexElement[] elements, int lod)
    {
        var result = new List<(string, float)>[mesh.VertexCount];
        var weightElement = Find(elements, MdlFile.VertexUsage.BlendWeights);
        var indexElement = Find(elements, MdlFile.VertexUsage.BlendIndices);
        var table = mesh.BoneTableIndex < model.BoneTables.Length ? model.BoneTables[mesh.BoneTableIndex].BoneIndex : null;
        // There are hundreds of thousands of points, and lists that grow would leave a lot to clean up.
        Span<(string, float)> found = new (string, float)[8];
        // Most points move exactly like another one, so they share a list. Nobody changes these.
        var known = new Dictionary<(ulong Weights, ulong Indices), List<(string, float)>>();
        for (var i = 0; i < result.Length; ++i)
        {
            if (weightElement is not { } weight || indexElement is not { } index || table == null)
            {
                result[i] = [];
                continue;
            }

            // The 16 bit types hold eight bytes here, for meshes with up to eight bones per vertex.
            var count = (MdlFile.VertexType)weight.Type switch
            {
                MdlFile.VertexType.UByte4 or MdlFile.VertexType.NByte4 => 4,
                MdlFile.VertexType.UShort4 => 8,
                _ => throw new InvalidDataException($"The model stores its weights in an unknown way ({weight.Type}).")
            };
            count = Math.Min(count, (MdlFile.VertexType)index.Type == MdlFile.VertexType.UShort4 ? 8 : 4);
            var weightData = LocateElement(model, mesh, lod, weight, i);
            var indexData = LocateElement(model, mesh, lod, index, i);
            var key = (ReadBytes(weightData, count), ReadBytes(indexData, count));
            if (known.TryGetValue(key, out result[i]!))
                continue;

            var used = 0;
            for (var j = 0; j < count; ++j)
                if (weightData[j] > 0 && indexData[j] < table.Length && table[indexData[j]] < model.Bones.Length)
                    found[used++] = (model.Bones[table[indexData[j]]], weightData[j] / 255f);
            var list = result[i] = known[key] = new List<(string, float)>(used);
            CollectionsMarshal.SetCount(list, used);
            found[..used].CopyTo(CollectionsMarshal.AsSpan(list));
        }

        return result;

        static ulong ReadBytes(ReadOnlySpan<byte> data, int count)
            => count == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    /// <summary>
    /// The game has no matrices for the extra bones of hair, skirts and body mods. It moves them with the closest parent
    /// that has one. Parents are not part of the model, so this uses the bone that the extra one shares most vertices with.
    /// </summary>
    private Dictionary<string, string> ResolveBones(IReadOnlyList<MeshData> meshes, string defaultBone,
        IReadOnlyDictionary<string, TransformMatrix> ownMatrices)
    {
        var weights = meshes.SelectMany(mesh => mesh.Weights).ToArray();
        // Gear without extra bones needs no search, which takes long for detailed models.
        var used = new HashSet<string>();
        foreach (var vertex in weights)
            foreach (var (bone, _) in vertex)
                used.Add(bone);
        if (used.All(bone => ownMatrices.ContainsKey(bone) || IsKnown(bone)))
            return used.ToDictionary(bone => bone, bone => bone);

        var positions = meshes.SelectMany(mesh => mesh.Positions).ToArray();
        var shared = new Dictionary<string, Dictionary<string, float>>();
        foreach (var vertex in weights)
            foreach (var (bone, weight) in vertex)
            {
                if (!shared.TryGetValue(bone, out var others))
                    shared[bone] = others = [];
                foreach (var (other, otherWeight) in vertex)
                    if (other != bone)
                        others[other] = others.GetValueOrDefault(other) + Math.Min(weight, otherWeight);
            }

        var result = shared.Keys.Where(bone => ownMatrices.ContainsKey(bone) || IsKnown(bone))
            .ToDictionary(bone => bone, bone => bone);
        var open = shared.Keys.Where(bone => !result.ContainsKey(bone)).ToHashSet();
        while (open.Count > 0)
        {
            var next = open
                .SelectMany(bone => shared[bone].Where(other => result.ContainsKey(other.Key))
                    .Select(other => (Bone: bone, Other: other.Key, Weight: other.Value)))
                .OrderByDescending(item => item.Weight)
                .FirstOrDefault();
            if (next.Bone == null)
                break;

            result[next.Bone] = result[next.Other];
            open.Remove(next.Bone);
        }

        // Loose parts, such as a hanging charm, follow what is closest to them.
        var anchors = Enumerable.Range(0, weights.Length)
            .Where(i => weights[i].Count > 0 && IsFinite(positions[i]) && weights[i].All(item => result.ContainsKey(item.Bone)))
            .Select(i => (Position: positions[i], Bone: result[weights[i].MaxBy(item => item.Weight).Bone]))
            .ToArray();
        foreach (var bone in open)
        {
            var own = Enumerable.Range(0, weights.Length)
                .Where(i => IsFinite(positions[i]) && weights[i].Any(item => item.Bone == bone))
                .Select(i => positions[i]).ToArray();
            var center = own.Aggregate(Vector3.Zero, (sum, item) => sum + item) / own.Length;
            result[bone] = anchors.Length == 0
                ? defaultBone
                : anchors.MinBy(item => Vector3.DistanceSquared(item.Position, center)).Bone;
        }

        return result;
    }

    /// <summary> Whether a vertex has a real position. A broken one must not count for the rest of the model. </summary>
    internal static bool IsFinite(Vector3 position)
        => float.IsFinite(position.LengthSquared());

    private bool IsKnown(string bone)
        => _steps.All(step => step.Matrices.ContainsKey(bone));

    private TransformMatrix Blend(List<(string Bone, float Weight)> weights, Dictionary<string, string> bones,
        string defaultBone, IReadOnlyDictionary<string, TransformMatrix> ownMatrices)
    {
        if (ownMatrices.Count == 0)
            return Blend(weights, bones, defaultBone);

        var own = TransformMatrix.Zero;
        var ownWeight = 0f;
        var others = new List<(string Bone, float Weight)>();
        foreach (var item in weights)
            if (ownMatrices.TryGetValue(bones[item.Bone], out var matrix))
            {
                own += matrix * item.Weight;
                ownWeight += item.Weight;
            }
            else
            {
                others.Add(item);
            }

        if (ownWeight == 0f)
            return Blend(weights, bones, defaultBone);

        var otherWeight = others.Sum(item => item.Weight);
        if (otherWeight > 0f)
            own += Blend(others, bones, defaultBone) * otherWeight;
        return own * (1f / (ownWeight + otherWeight));
    }

    private TransformMatrix Blend(List<(string Bone, float Weight)> weights, Dictionary<string, string> bones,
        string defaultBone)
    {
        // Like Sum, which would create an object for every point.
        var sum = 0.0;
        foreach (var (_, weight) in weights)
            sum += weight;
        var total = (float)sum;
        var result = TransformMatrix.Identity;
        foreach (var step in _steps)
        {
            var matrix = TransformMatrix.Zero;
            foreach (var (bone, weight) in weights)
                matrix += Get(step, bone, bones[bone]) * (weight / total);
            if (weights.Count == 0)
                matrix = Get(step, defaultBone, defaultBone);

            if (step.Invert && !matrix.TryInvert(out matrix))
                matrix = TransformMatrix.Identity;
            result = result.Append(matrix);
        }

        return result;

        static TransformMatrix Get(Step step, string bone, string substitute)
            => step.Matrices.TryGetValue(bone, out var matrix) || step.Matrices.TryGetValue(substitute, out matrix)
                ? matrix
                : TransformMatrix.Identity;
    }

    /// <summary> Normals have to stay perpendicular to the surface, which the plain matrix does not ensure. </summary>
    internal static Vector3 TransformNormal(in TransformMatrix matrix, Vector3 normal)
        => Vector3.Cross(matrix.YColumn, matrix.ZColumn) * normal.X
           + Vector3.Cross(matrix.ZColumn, matrix.XColumn) * normal.Y
           + Vector3.Cross(matrix.XColumn, matrix.YColumn) * normal.Z;

    /// <summary> Whether a part of a point says where something faces, so that it has to turn with the surface. </summary>
    internal static bool IsDirection(MdlStructs.VertexElement element)
        => (MdlFile.VertexUsage)element.Usage is MdlFile.VertexUsage.Normal or MdlFile.VertexUsage.Tangent1 or MdlFile.VertexUsage.Tangent2;

    /// <summary> Reads a direction, or returns false if there is none that can turn. </summary>
    internal static bool TryReadUsedDirection(ReadOnlySpan<byte> data, MdlStructs.VertexElement element, out Vector4 value)
    {
        // Empty bytes mean that the model has no value here.
        if (!TryReadDirection(data, element.Type, out value)
            || ((MdlFile.VertexType)element.Type == MdlFile.VertexType.NByte4 && data[..4].IndexOfAnyExcept((byte)0) < 0))
            return false;

        // Mods can also use tangents for other values, which are not directions.
        var length = value.AsVector3().Length();
        return length * length >= 1e-6f && ((MdlFile.VertexUsage)element.Usage == MdlFile.VertexUsage.Normal || !(MathF.Abs(length - 1f) > 0.1f));
    }

    internal static bool TryReadDirection(ReadOnlySpan<byte> data, byte type, out Vector4 value)
    {
        value = default;
        if ((MdlFile.VertexType)type is not (MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4
            or MdlFile.VertexType.Half4 or MdlFile.VertexType.NByte4))
            return false;

        value = ReadVector(data, type);
        return true;
    }

    internal static Vector4 ReadVector(ReadOnlySpan<byte> data, byte type)
        => (MdlFile.VertexType)type switch
        {
            MdlFile.VertexType.Single3 => new Vector4(ReadSingle(data, 0), ReadSingle(data, 1), ReadSingle(data, 2), 0f),
            MdlFile.VertexType.Single4 => new Vector4(ReadSingle(data, 0), ReadSingle(data, 1), ReadSingle(data, 2),
                ReadSingle(data, 3)),
            MdlFile.VertexType.Half4 => new Vector4(ReadHalf(data, 0), ReadHalf(data, 1), ReadHalf(data, 2),
                ReadHalf(data, 3)),
            // Directions in bytes use 0 to 1 for -1 to 1.
            MdlFile.VertexType.NByte4 => new Vector4(data[0], data[1], data[2], data[3]) / 255f * 2f - Vector4.One,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
        };

    internal static void WriteVector(Span<byte> data, byte type, Vector4 value, bool keepFourth)
    {
        switch ((MdlFile.VertexType)type)
        {
            case MdlFile.VertexType.Single3:
            case MdlFile.VertexType.Single4:
                for (var i = 0; i < 3; ++i)
                    BinaryPrimitives.WriteSingleLittleEndian(data[(i * 4)..], value[i]);
                break;
            case MdlFile.VertexType.Half4:
                for (var i = 0; i < 3; ++i)
                    BinaryPrimitives.WriteHalfLittleEndian(data[(i * 2)..], (Half)value[i]);
                break;
            case MdlFile.VertexType.NByte4 when !keepFourth:
                for (var i = 0; i < 3; ++i)
                    data[i] = (byte)Math.Clamp(MathF.Round((value[i] + 1f) / 2f * 255f), 0f, 255f);
                break;
        }
    }

    private static float ReadSingle(ReadOnlySpan<byte> data, int index)
        => BinaryPrimitives.ReadSingleLittleEndian(data[(index * 4)..]);

    private static float ReadHalf(ReadOnlySpan<byte> data, int index)
        => (float)BinaryPrimitives.ReadHalfLittleEndian(data[(index * 2)..]);

    private sealed class Bounds
    {
        private Vector3 _min = new(float.MaxValue);
        private Vector3 _max = new(float.MinValue);

        public bool IsEmpty
            => _min.X > _max.X;

        public float Radius
            => Vector3.Max(Vector3.Abs(_min), Vector3.Abs(_max)).Length();

        public void Add(Vector3 position)
        {
            if (!IsFinite(position))
                return;

            _min = Vector3.Min(_min, position);
            _max = Vector3.Max(_max, position);
        }

        public void Extend(ref MdlStructs.BoundingBoxStruct box)
        {
            for (var i = 0; i < 3; ++i)
            {
                box.Min[i] = Math.Min(box.Min[i], _min[i]);
                box.Max[i] = Math.Max(box.Max[i], _max[i]);
            }
        }
    }
}
