using System.Buffers.Binary;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.ModelStructs;
using Penumbra.Meta;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// The ears of one hairstyle of Miqo'te, to put them into the hair of another race. The hair keeps all of its own data, so its
/// levels of detail and the shapes for hats still work.
/// </summary>
internal sealed class HairEars
{
    /// <summary> Models cannot have more materials than this. Penumbra has the same limit. </summary>
    private const int MaximumMaterialCount = 10;

    private const int MaximumAttributeCount = 32;
    private const int LodCount = 3;
    private const int StreamCount = 3;
    // The size of the bone tables in older models.
    private const int OldBoneTableSize = 64;
    // Each kind of data starts at a multiple of this, as in the models of the game.
    private const int Alignment = 16;

    private readonly List<Piece>[] _levels = [[], [], []];

    /// <param name="Template"> The mesh in its own hairstyle. </param>
    /// <param name="Streams"> The points, which keep everything that they have in their own hairstyle. </param>
    /// <param name="Bones"> The bones by the numbers that the points use. </param>
    private sealed record Piece(MeshStruct Template, MdlStructs.VertexDeclarationStruct Declaration, byte[][] Streams, int VertexCount,
        ushort[] Indices, IReadOnlyList<Part> Parts, IReadOnlyList<string> Bones, string Material, Vector3 Minimum, Vector3 Maximum);

    private sealed record Part(MdlStructs.SubmeshStruct Template, int Start, int Count, string[] Attributes);

    private HairEars()
    { }

    /// <summary> The names that the ears have for their materials. </summary>
    public IEnumerable<string> Materials
        => _levels.SelectMany(level => level).Select(piece => piece.Material).Distinct();

    /// <param name="isShown"> Whether something with this attribute is shown. </param>
    /// <returns> The ears of a hairstyle, or null if it shows none. </returns>
    public static HairEars? TakeFrom(MdlFile hair, Func<string, bool> isShown)
    {
        var result = new HairEars();
        foreach (var (mesh, lod, isEar) in TailEars.FindEars(hair))
            if (mesh >= hair.Lods[lod].MeshIndex && mesh < hair.Lods[lod].MeshIndex + hair.Lods[lod].MeshCount
                && Cut(hair, mesh, lod, isEar, isShown) is { } piece)
                result._levels[lod].Add(piece);
        return result._levels[0].Count == 0 ? null : result;
    }

    private static Piece? Cut(MdlFile model, int number, int lod, bool[] isEar, Func<string, bool> isShown)
    {
        var mesh = model.Meshes[number];
        var all = RacialModelDeformer.ReadIndices(model, mesh, lod);
        // A mesh without parts is shown as a whole.
        var parts = mesh.SubMeshCount > 0
            ? model.SubMeshes.AsSpan(mesh.SubMeshIndex, mesh.SubMeshCount).ToArray()
            : [new MdlStructs.SubmeshStruct { IndexOffset = mesh.StartIndex, IndexCount = mesh.IndexCount }];
        var points = new List<ushort>();
        var numbers = new Dictionary<ushort, ushort>();
        var indices = new List<ushort>();
        var newParts = new List<Part>();
        foreach (var part in parts)
        {
            if (!TailEars.IsShown(model, part.AttributeIndexMask, isShown))
                continue;

            var start = indices.Count;
            var first = checked((int)(part.IndexOffset - mesh.StartIndex));
            for (var i = first; i + 2 < first + part.IndexCount; i += 3)
                if (isEar[all[i]] && isEar[all[i + 1]] && isEar[all[i + 2]])
                    for (var corner = i; corner < i + 3; ++corner)
                    {
                        if (numbers.TryAdd(all[corner], (ushort)points.Count))
                            points.Add(all[corner]);
                        indices.Add(numbers[all[corner]]);
                    }

            // The game hides ears under some hats by their attribute, but those of mods can mean something else in the new hair.
            if (indices.Count > start)
                newParts.Add(new Part(part, start, indices.Count - start, model.Attributes.Take(MaximumAttributeCount).Index()
                    .Where(item => (part.AttributeIndexMask & (1u << item.Index)) != 0
                                   && !(ShapeAttributeString.TryRead(item.Item, out var attribute) && attribute.ValidateCustomAttributeString()))
                    .Select(item => item.Item).ToArray()));
        }

        if (newParts.Count == 0)
            return null;

        var streams = Enumerable.Range(0, StreamCount).Select(stream => CopyPoints(model, mesh, lod, stream, points)).ToArray();
        var elements = model.VertexDeclarations[number].VertexElements;
        var bones = CompactBones(model, mesh, elements, streams, points.Count);
        var positions = RacialModelDeformer.ReadPositions(model, number, lod).Positions;
        var used = points.Select(point => positions[point]).ToArray();
        if (!Array.TrueForAll(used, RacialModelDeformer.IsFinite))
            throw new InvalidDataException("The ears of the hairstyle are damaged.");

        return new Piece(mesh, model.VertexDeclarations[number], streams, points.Count, [.. indices], newParts, bones,
            model.Materials[mesh.MaterialIndex], used.Aggregate(Vector3.Min), used.Aggregate(Vector3.Max));
    }

    private static byte[] CopyPoints(MdlFile model, MeshStruct mesh, int lod, int stream, List<ushort> points)
    {
        int stride = stream < mesh.VertexStreamCount ? mesh.VertexBufferStride(stream) : 0;
        var result = new byte[points.Count * stride];
        if (stride > 0)
            for (var i = 0; i < points.Count; ++i)
                model.RemainingData.AsSpan(checked((int)(model.VertexOffset[lod] + mesh.VertexBufferOffset(stream) + points[i] * stride)), stride)
                    .CopyTo(result.AsSpan(i * stride));
        return result;
    }

    /// <summary>
    /// Points name their bones by the place in a table that also has the bones of the hair. Only the ones of the ears exist with every
    /// hairstyle, so everything else follows the head.
    /// </summary>
    private static List<string> CompactBones(MdlFile model, MeshStruct mesh, MdlStructs.VertexElement[] elements, byte[][] streams, int count)
    {
        var result = new List<string>();
        if (RacialModelDeformer.Find(elements, MdlFile.VertexUsage.BlendWeights) is not { } weight
            || RacialModelDeformer.Find(elements, MdlFile.VertexUsage.BlendIndices) is not { } index)
            return result;

        var table = model.BoneTables[mesh.BoneTableIndex].BoneIndex;
        // The 16 bit types hold eight bytes here, for meshes with up to eight bones per vertex.
        var perPoint = (MdlFile.VertexType)index.Type == MdlFile.VertexType.UShort4 ? 8 : 4;
        var weightCount = (MdlFile.VertexType)weight.Type == MdlFile.VertexType.UShort4 ? 8 : 4;
        for (var i = 0; i < count; ++i)
        {
            var weights = streams[weight.Stream].AsSpan(i * mesh.VertexBufferStride(weight.Stream) + weight.Offset, weightCount);
            var numbers = streams[index.Stream].AsSpan(i * mesh.VertexBufferStride(index.Stream) + index.Offset, perPoint);
            for (var j = 0; j < perPoint; ++j)
            {
                if (j >= weightCount || weights[j] == 0)
                {
                    numbers[j] = 0;
                    continue;
                }

                var bone = numbers[j] < table.Length && table[numbers[j]] < model.Bones.Length ? model.Bones[table[numbers[j]]] : TailEars.HeadBone;
                numbers[j] = (byte)GetNumber(result, bone.StartsWith(TailEars.EarBone, StringComparison.OrdinalIgnoreCase) ? bone : TailEars.HeadBone);
            }
        }

        return result;
    }

    /// <summary> Puts the ears into hair that has none. The hair is not changed if this fails. </summary>
    /// <param name="materials"> The names for the materials of the ears in the new hair. </param>
    public void AddTo(MdlFile hair, IReadOnlyDictionary<string, string> materials)
    {
        if (hair.Materials.Union(materials.Values).Count() > MaximumMaterialCount)
            throw new UnsuitableHairException("it has too many materials to add them");
        if (hair.VertexDeclarations.Length != hair.Meshes.Length || hair.LodCount is 0 or > LodCount)
            throw new UnsuitableHairException("the model is damaged");
        for (var i = 1; i < hair.LodCount; ++i)
            if (hair.Lods[i].MeshCount > 0 && hair.Lods[i].MeshIndex < hair.Lods[i - 1].MeshIndex + hair.Lods[i - 1].MeshCount)
                throw new UnsuitableHairException("its levels of detail share their meshes");

        var meshes = hair.Meshes.ToList();
        var declarations = hair.VertexDeclarations.ToList();
        var parts = hair.SubMeshes.ToList();
        var partBones = hair.SubMeshBoneMap.ToList();
        var tables = hair.BoneTables.ToList();
        var bones = hair.Bones.ToList();
        var attributes = hair.Attributes.ToList();
        var names = hair.Materials.ToList();
        var lods = hair.Lods.ToArray();
        var extraLods = hair.ExtraLods.ToArray();
        var (vertexOffset, indexOffset) = (hair.VertexOffset.ToArray(), hair.IndexOffset.ToArray());
        var (vertexSize, indexSize) = (hair.VertexBufferSize.ToArray(), hair.IndexBufferSize.ToArray());
        using var data = new MemoryStream();
        for (var lod = 0; lod < hair.LodCount; ++lod)
        {
            // Far away, hair can have more levels than the ears. These show the last ones that there are.
            var pieces = _levels.Take(lod + 1).Last(level => level.Count > 0);
            var own = Enumerable.Range(0, hair.Meshes.Length).Where(i => RacialModelDeformer.FindLod(hair, i) == lod).Select(i => hair.Meshes[i]).ToArray();
            var vertexEnd = own.SelectMany(mesh => Enumerable.Range(0, mesh.VertexStreamCount)
                .Select(stream => mesh.VertexBufferOffset(stream) + (long)mesh.VertexCount * mesh.VertexBufferStride(stream))).Append(hair.VertexBufferSize[lod]).Max();
            var indexEnd = own.Select(mesh => (mesh.StartIndex + (long)mesh.IndexCount) * sizeof(ushort)).Append(hair.IndexBufferSize[lod]).Max();

            var vertices = new MemoryStream();
            Copy(vertices, hair.VertexOffset[lod], vertexEnd);
            var indices = new MemoryStream();
            Copy(indices, hair.IndexOffset[lod], indexEnd);
            var at = lods[lod].MeshIndex + lods[lod].MeshCount;
            for (var i = 0; i < pieces.Count; ++i)
            {
                meshes.Insert(at + i, Add(pieces[i], vertices, indices));
                declarations.Insert(at + i, pieces[i].Declaration);
            }

            MoveMeshes(lods, extraLods, lod, at, (ushort)pieces.Count);
            vertexOffset[lod] = (uint)data.Position;
            vertexSize[lod] = (uint)vertices.Length;
            vertices.WriteTo(data);
            indexOffset[lod] = (uint)data.Position;
            indexSize[lod] = (uint)indices.Length;
            indices.WriteTo(data);
            lods[lod].VertexDataOffset = vertexOffset[lod];
            lods[lod].VertexBufferSize = vertexSize[lod];
            lods[lod].IndexDataOffset = indexOffset[lod];
            lods[lod].IndexBufferSize = indexSize[lod];
        }

        if (hair.BoneBoundingBoxes.Length == hair.Bones.Length)
            hair.BoneBoundingBoxes = [.. hair.BoneBoundingBoxes, .. Enumerable.Repeat(MdlFile.EmptyBoundingBox, bones.Count - hair.Bones.Length)];
        (hair.Meshes, hair.VertexDeclarations, hair.SubMeshes, hair.SubMeshBoneMap) = ([.. meshes], [.. declarations], [.. parts], [.. partBones]);
        (hair.BoneTables, hair.Bones, hair.Attributes, hair.Materials) = ([.. tables], [.. bones], [.. attributes], [.. names]);
        (hair.Lods, hair.ExtraLods, hair.RemainingData) = (lods, extraLods, data.ToArray());
        (hair.VertexOffset, hair.IndexOffset, hair.VertexBufferSize, hair.IndexBufferSize) = (vertexOffset, indexOffset, vertexSize, indexSize);
        var (minimum, maximum) = (_levels[0].Select(piece => piece.Minimum).Aggregate(Vector3.Min), _levels[0].Select(piece => piece.Maximum).Aggregate(Vector3.Max));
        hair.BoundingBoxes = Extend(hair.BoundingBoxes, minimum, maximum);
        hair.ModelBoundingBoxes = Extend(hair.ModelBoundingBoxes, minimum, maximum);
        hair.Radius = Math.Max(hair.Radius, Math.Max(minimum.Length(), maximum.Length()));
        return;

        void Copy(MemoryStream target, uint offset, long size)
        {
            if (offset + size > hair.RemainingData.Length)
                throw new UnsuitableHairException("the model is damaged");
            target.Write(hair.RemainingData, (int)offset, (int)size);
            Align(target);
        }

        MeshStruct Add(Piece piece, MemoryStream vertices, MemoryStream indices)
        {
            var result = piece.Template;
            result.VertexCount = (ushort)piece.VertexCount;
            result.IndexCount = (uint)piece.Indices.Length;
            result.StartIndex = (uint)(indices.Length / sizeof(ushort));
            result.MaterialIndex = GetNumber(names, materials.GetValueOrDefault(piece.Material, piece.Material));
            result.SubMeshIndex = (ushort)parts.Count;
            result.SubMeshCount = (ushort)piece.Parts.Count;
            result.BoneTableIndex = (ushort)tables.Count;
            result.VertexBufferOffset1 = AddStream(0);
            result.VertexBufferOffset2 = AddStream(1);
            result.VertexBufferOffset3 = AddStream(2);

            var table = piece.Bones.Select(bone => GetNumber(bones, bone)).ToArray();
            foreach (var part in piece.Parts)
            {
                var mask = 0u;
                // More of them have no bit, and would hide something else.
                foreach (var name in part.Attributes)
                    if ((attributes.Contains(name) || attributes.Count < MaximumAttributeCount) && GetNumber(attributes, name) is < MaximumAttributeCount and var number)
                        mask |= 1u << number;
                parts.Add(part.Template with
                {
                    IndexOffset = result.StartIndex + (uint)part.Start, IndexCount = (uint)part.Count, AttributeIndexMask = mask,
                    BoneStartIndex = (ushort)partBones.Count, BoneCount = (ushort)table.Length
                });
            }

            partBones.AddRange(table);
            tables.Add(new BoneTableStruct
            {
                BoneIndex = hair.Version == MdlFile.V5 ? [.. table, .. new ushort[OldBoneTableSize - table.Length]] : table, BoneCount = (uint)table.Length
            });
            Span<byte> bytes = stackalloc byte[sizeof(ushort)];
            foreach (var index in piece.Indices)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, index);
                indices.Write(bytes);
            }

            Align(indices);
            return result;

            uint AddStream(int stream)
            {
                if (piece.Streams[stream].Length == 0)
                    return 0;

                var start = (uint)vertices.Position;
                vertices.Write(piece.Streams[stream]);
                Align(vertices);
                return start;
            }
        }
    }

    /// <summary> Makes room for new meshes at the end of the normal ones of a level. </summary>
    private static void MoveMeshes(MdlStructs.LodStruct[] lods, MdlStructs.ExtraLodStruct[] extraLods, int changed, int at, ushort count)
    {
        for (var i = 0; i < lods.Length; ++i)
        {
            if (i != changed)
                Move(ref lods[i].MeshIndex);
            Move(ref lods[i].WaterMeshIndex);
            Move(ref lods[i].ShadowMeshIndex);
            Move(ref lods[i].VerticalFogMeshIndex);
        }

        for (var i = 0; i < extraLods.Length; ++i)
        {
            Move(ref extraLods[i].LightShaftMeshIndex);
            Move(ref extraLods[i].GlassMeshIndex);
            Move(ref extraLods[i].MaterialChangeMeshIndex);
            Move(ref extraLods[i].CrestChangeMeshIndex);
        }

        lods[changed].MeshCount += count;
        return;

        void Move(ref ushort index)
        {
            if (index >= at)
                index += count;
        }
    }

    private static MdlStructs.BoundingBoxStruct Extend(MdlStructs.BoundingBoxStruct box, Vector3 minimum, Vector3 maximum)
        => new()
        {
            Min = [Math.Min(box.Min[0], minimum.X), Math.Min(box.Min[1], minimum.Y), Math.Min(box.Min[2], minimum.Z), box.Min[3]],
            Max = [Math.Max(box.Max[0], maximum.X), Math.Max(box.Max[1], maximum.Y), Math.Max(box.Max[2], maximum.Z), box.Max[3]]
        };

    private static void Align(MemoryStream stream)
    {
        while (stream.Position % Alignment != 0)
            stream.WriteByte(0);
    }

    private static ushort GetNumber(List<string> names, string name)
    {
        var number = names.IndexOf(name);
        if (number >= 0)
            return (ushort)number;

        names.Add(name);
        return (ushort)(names.Count - 1);
    }

    /// <summary> No ears of any hairstyle can be added to the hair. </summary>
    internal sealed class UnsuitableHairException(string message) : Exception(message);
}
