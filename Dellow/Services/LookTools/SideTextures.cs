using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using TexFile = Lumina.Data.Files.TexFile;
using Lumina.Data.Parsing;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.MaterialStructs;
using MeshStruct = Penumbra.GameData.Files.ModelStructs.MeshStruct;

namespace Dellow.Services.LookTools;

/// <summary>
/// Most faces, some bodies and a lot of gear have one place on the texture for both sides, so a picture on one arm is on the
/// other one as well. This makes the texture twice as wide, with the same content in both halves, and gives each side of the
/// model its own half. It looks the same after that, but the sides can be changed on their own.
/// </summary>
internal static partial class SideTextures
{
    /// <summary> At the end of the names of materials that have a half for each side. </summary>
    public const string Ending = "_sides";

    private const string MaterialExtension = ".mtrl";
    private const int HeaderSize = 80;
    private const int OffsetStart = 28;
    private const int OffsetCount = 13;
    private const int BlockSize = 4;
    private const uint IsPlainPicture = 0x00800000;
    // Larger textures lose their most detailed level, if they have others.
    private const int LargestWidth = 8192;
    private const int LargestPossibleWidth = 16384;
    private const uint TileScaleId = 0x2E60B071;
    // Each kind of data starts at a multiple of this, as in the models of the game.
    private const int Alignment = 16;

    public static string GetName(string material)
        => $"{material[..^MaterialExtension.Length]}{Ending}{MaterialExtension}";

    /// <summary> The name or path of the material with one half for both sides. </summary>
    public static string GetOriginalName(string material)
        => IsSeparate(material) ? $"{material[..^(Ending.Length + MaterialExtension.Length)]}{MaterialExtension}" : material;

    public static bool IsSeparate(string material)
        => material.EndsWith(Ending + MaterialExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary> The place that a point had on the texture with one half for both sides. </summary>
    public static Vector2 GetOriginalUv(Vector2 uv)
        => uv with { X = uv.X * 2f };

    /// <summary> What a model has to call the material after <see cref="GetName"/>. </summary>
    /// <param name="name"> The name in the model, which can have the number of another race. </param>
    /// <param name="path"> The path of the material that it stands for. </param>
    public static string GetNameInModel(string name, string path)
    {
        if (SnapshotMixer.IsFullPath(name.TrimStart('/')))
            return GetName(path);

        // Without its own material, another one can have been found for the model.
        var (own, found) = (Path.GetFileName(name), Path.GetFileName(path));
        return GetName($"/{(OwnerRegex().Replace(own, string.Empty).Equals(OwnerRegex().Replace(found, string.Empty), StringComparison.OrdinalIgnoreCase) ? own : found)}");
    }

    [GeneratedRegex(@"^mt_c\d{4}[a-z]\d{4}", RegexOptions.IgnoreCase)]
    private static partial Regex OwnerRegex();

    /// <summary> Makes a material with a half for each side, with its textures. </summary>
    public static byte[] CreateMaterial(byte[] data, Func<string, byte[]?> read, Func<string, byte[], string> addTexture)
    {
        var material = new MtrlFile(data);
        var known = new HashSet<int>();
        for (var i = 0; i < material.ShaderPackage.Samplers.Length; ++i)
        {
            ref var sampler = ref material.ShaderPackage.Samplers[i];
            var index = sampler.TextureIndex;
            if (index >= material.Textures.Length)
                continue;

            ref var flags = ref SamplerFlags.Wrap(ref sampler.Flags);
            if (flags.UAddressMode == SamplerFlags.TextureAddressMode.Mirror)
                throw new InvalidDataException("The texture is mirrored in a way that cannot be split.");

            // Half of the points are left of the texture now.
            flags.UAddressMode = SamplerFlags.TextureAddressMode.Wrap;
            if (!known.Add(index))
                continue;

            GamePaths.Tex.HandleDx11Path(material.Textures[index], out var path);
            var texture = read(path);
            if (texture == null && (texture = read(path = material.Textures[index].Path)) == null)
                continue;

            material.Textures[index].Path = addTexture(path, Widen(texture));
            material.Textures[index].DX11 = false;
        }

        // Patterns repeat over the texture, which is twice as wide now.
        foreach (var constant in material.ShaderPackage.Constants)
            if (constant.Id == TileScaleId && material.GetConstantValue<float>(constant) is { Length: > 0 } scale)
                scale[0] *= 2f;
        if (material.Table is ColorTable table)
            for (var i = 0; i < ColorTable.NumRows; ++i)
            {
                ref var row = ref table[i];
                row.TileTransform = row.TileTransform with { UU = row.TileTransform.UU * (System.Half)2f, VU = row.TileTransform.VU * (System.Half)2f };
            }

        return material.Write();
    }

    /// <summary> Puts a texture next to itself. Nothing is compressed again, so it stays exactly the same. </summary>
    public static byte[] Widen(byte[] data)
    {
        if (data.Length <= HeaderSize || (BinaryPrimitives.ReadUInt32LittleEndian(data) & IsPlainPicture) == 0
            || BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12)) > 1)
            throw new InvalidDataException("A texture has a format that cannot be split.");

        // The number of bits for each pixel is a part of the format, and so is whether they are in blocks.
        var format = (TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        var bits = 1 << (((int)format >> 4) & 0xF);
        var isCompressed = ((int)format >> 12) is 3 or 6;
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
        var levels = new List<(int Offset, int RowSize, int Rows, int Width, int Height)>();
        var offset = HeaderSize;
        for (var i = 0; i < Math.Max(1, data[14] & 0x7F); ++i)
        {
            var (levelWidth, levelHeight) = (Math.Max(1, width >> i), Math.Max(1, height >> i));
            var (rowSize, rows) = isCompressed
                ? ((levelWidth + BlockSize - 1) / BlockSize * bits * BlockSize * BlockSize / 8, (levelHeight + BlockSize - 1) / BlockSize)
                : (levelWidth * bits / 8, levelHeight);
            // The smallest levels are narrower than a block, and cannot be next to each other. Without them, nothing looks different.
            if (rowSize * rows > data.Length - offset || (i > 0 && (levelWidth << i != width || (isCompressed && levelWidth % BlockSize != 0))))
                break;

            levels.Add((offset, rowSize, rows, levelWidth, levelHeight));
            offset += rowSize * rows;
        }

        while (levels.Count > 1 && levels[0].Width * 2 > LargestWidth)
            levels.RemoveAt(0);
        if (levels.Count == 0 || levels[0].RowSize == 0 || levels[0].Width * 2 > LargestPossibleWidth || (isCompressed && levels[0].Width % BlockSize != 0))
            throw new InvalidDataException("A texture has a size that cannot be split.");

        var result = new byte[HeaderSize + levels.Sum(level => level.RowSize * level.Rows * 2)];
        data.AsSpan(0, HeaderSize).CopyTo(result);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), (ushort)(levels[0].Width * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10), (ushort)levels[0].Height);
        result[14] = (byte)(levels.Count | (data[14] & 0x80));
        // The first level for each of the three distances.
        for (var i = 0; i < 3; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16 + i * sizeof(uint)), (uint)Math.Min(i, levels.Count - 1));
        var target = HeaderSize;
        for (var i = 0; i < OffsetCount; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(OffsetStart + i * sizeof(uint)), 0);
        foreach (var (i, level) in levels.Index())
        {
            if (i < OffsetCount)
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(OffsetStart + i * sizeof(uint)), (uint)target);
            for (var row = 0; row < level.Rows; ++row)
            {
                var source = data.AsSpan(level.Offset + row * level.RowSize, level.RowSize);
                source.CopyTo(result.AsSpan(target));
                source.CopyTo(result.AsSpan(target + level.RowSize));
                target += level.RowSize * 2;
            }
        }

        return result;
    }

    /// <summary>
    /// Makes a texture for both sides out of one from <see cref="Widen"/> that was changed after that. What changed on either
    /// side is on both of them then.
    /// </summary>
    /// <param name="data"> The changed texture. </param>
    /// <param name="original"> The texture that it was made from. </param>
    /// <returns> The texture, or null if nothing was changed, so that the original one can be used. </returns>
    public static byte[]? Join(byte[] data, byte[] original)
    {
        var before = Widen(original);
        if (data.AsSpan().SequenceEqual(before))
            return null;

        // Small textures were enlarged before they were changed.
        if (data.Length != before.Length)
            before = TextureEditor.Open(before)?.Data;
        if (before == null || data.Length != before.Length || !data.AsSpan(4, 8).SequenceEqual(before.AsSpan(4, 8)))
            throw new InvalidDataException("The texture does not fit the one from before the picture.");

        var format = (TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        var isCompressed = ((int)format >> 12) is 3 or 6;
        var unit = isCompressed ? BlockSize : 1;
        var unitSize = (1 << (((int)format >> 4) & 0xF)) * unit * unit / 8;
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
        var content = new MemoryStream();
        content.Write(data, 0, HeaderSize);
        var offsets = new List<uint>();
        var offset = HeaderSize;
        for (var i = 0; i < Math.Max(1, data[14] & 0x7F); ++i)
        {
            var levelWidth = Math.Max(1, width >> i);
            var (columns, rows) = ((levelWidth + unit - 1) / unit, (Math.Max(1, height >> i) + unit - 1) / unit);
            var size = columns * rows * unitSize;
            if (size > data.Length - offset || levelWidth / 2 % unit != 0 || levelWidth < 2)
                break;

            offsets.Add((uint)content.Position);
            var half = columns / 2 * unitSize;
            for (var row = 0; row < rows; ++row)
            for (var place = offset + row * half * 2; place < offset + row * half * 2 + half; place += unitSize)
            {
                var isLeftUnchanged = data.AsSpan(place, unitSize).SequenceEqual(before.AsSpan(place, unitSize));
                content.Write(data, isLeftUnchanged ? place + half : place, unitSize);
            }

            offset += size;
        }

        if (offsets.Count == 0)
            throw new InvalidDataException("A texture has a size that cannot be joined.");

        var result = content.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), (ushort)(width / 2));
        result[14] = (byte)(offsets.Count | (data[14] & 0x80));
        for (var i = 0; i < 3; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16 + i * sizeof(uint)), (uint)Math.Min(i, offsets.Count - 1));
        for (var i = 0; i < OffsetCount; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(OffsetStart + i * sizeof(uint)), i < offsets.Count ? offsets[i] : 0);
        return result;
    }

    /// <summary> Gives each side of all meshes with a material its own half of the texture, and the material its new name. </summary>
    /// <returns> For each changed mesh, the points that its new ones at the end are copies of. </returns>
    public static IReadOnlyDictionary<int, IReadOnlyList<int>> Separate(MdlFile model, int materialIndex, string newName)
    {
        var copies = new Dictionary<int, IReadOnlyList<int>>();
        var data = new MemoryStream();
        var shapeValues = (MdlStructs.ShapeValueStruct[])model.ShapeValues.Clone();
        var changedValues = new HashSet<int>();
        var meshes = (MeshStruct[])model.Meshes.Clone();
        var (vertexOffsets, indexOffsets) = ((uint[])model.VertexOffset.Clone(), (uint[])model.IndexOffset.Clone());
        var (vertexSizes, lods) = ((uint[])model.VertexBufferSize.Clone(), (MdlStructs.LodStruct[])model.Lods.Clone());
        for (var lod = 0; lod < model.LodCount; ++lod)
        {
            var start = data.Position;
            data.Write(model.RemainingData, checked((int)model.VertexOffset[lod]), checked((int)model.VertexBufferSize[lod]));
            var indices = model.RemainingData.AsSpan(checked((int)model.IndexOffset[lod]), checked((int)model.IndexBufferSize[lod])).ToArray();
            for (var number = 0; number < meshes.Length; ++number)
                if (meshes[number] is { VertexCount: > 0, IndexCount: > 0 } mesh && mesh.MaterialIndex == materialIndex
                                                                                  && RacialModelDeformer.FindLod(model, number) == lod)
                {
                    Pad();
                    copies[number] = Separate(number, lod, mesh, indices, start);
                }

            Pad();
            vertexOffsets[lod] = (uint)start;
            vertexSizes[lod] = (uint)(data.Position - start);
            indexOffsets[lod] = (uint)data.Position;
            data.Write(indices);
            Pad();
            lods[lod].VertexDataOffset = vertexOffsets[lod];
            lods[lod].IndexDataOffset = indexOffsets[lod];
            lods[lod].VertexBufferSize = vertexSizes[lod];
            if (lods[lod].EdgeGeometrySize == 0)
                lods[lod].EdgeGeometryDataOffset = 0;
        }

        // Nothing was changed before this, so a model with a problem stays as it was.
        model.RemainingData = data.ToArray();
        (model.VertexOffset, model.IndexOffset, model.VertexBufferSize) = (vertexOffsets, indexOffsets, vertexSizes);
        (model.Lods, model.Meshes, model.ShapeValues) = (lods, meshes, shapeValues);
        model.Materials = [.. model.Materials];
        model.Materials[materialIndex] = newName;
        return copies;

        void Pad()
        {
            while (data.Position % Alignment != 0)
                data.WriteByte(0);
        }

        IReadOnlyList<int> Separate(int number, int lod, MeshStruct mesh, byte[] indices, long start)
        {
            var elements = model.VertexDeclarations[number].VertexElements;
            var element = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.UV)
                          ?? throw new InvalidDataException("The model has no texture layout.");
            var positions = RacialModelDeformer.ReadPositions(model, number, lod).Positions;
            var uvs = RacialModelDeformer.ReadUvs(model, mesh, elements, lod);
            var corners = RacialModelDeformer.ReadIndices(model, mesh, lod);
            // How far the point moves on the old texture before it is made smaller. Points on the border are on both halves.
            var sources = Enumerable.Range(0, mesh.VertexCount).ToList();
            var moves = new int?[mesh.VertexCount].ToList();
            var known = new Dictionary<(int Vertex, int Move), int>();
            var turns = new int[corners.Length / 3];
            for (var i = 0; i < turns.Length; ++i)
            {
                var (a, b, c) = (corners[i * 3], corners[i * 3 + 1], corners[i * 3 + 2]);
                turns[i] = GetMove(positions[a].X + positions[b].X + positions[c].X, (uvs[a].X + uvs[b].X + uvs[c].X) / 3f);
                for (var j = i * 3; j < i * 3 + 3; ++j)
                    BinaryPrimitives.WriteUInt16LittleEndian(indices.AsSpan(checked((int)(mesh.StartIndex + j) * sizeof(ushort))), GetPoint(corners[j], turns[i]));
            }

            foreach (var part in model.Shapes.SelectMany(shape => model.ShapeMeshes.Skip(shape.ShapeMeshStartIndex[lod]).Take(shape.ShapeMeshCount[lod]))
                         .Where(part => part.MeshIndexOffset == mesh.StartIndex))
                for (var i = (int)part.ShapeValueOffset; i < Math.Min(shapeValues.Length, part.ShapeValueOffset + part.ShapeValueCount); ++i)
                    if (shapeValues[i].BaseIndicesIndex / 3 < turns.Length && shapeValues[i].ReplacingVertexIndex < mesh.VertexCount && changedValues.Add(i))
                        shapeValues[i].ReplacingVertexIndex = GetPoint(shapeValues[i].ReplacingVertexIndex, turns[shapeValues[i].BaseIndicesIndex / 3]);

            for (var stream = 0; stream < mesh.VertexStreamCount; ++stream)
            {
                int stride = mesh.VertexBufferStride(stream);
                if (stride == 0)
                    continue;

                Pad();
                var offset = data.Position;
                var old = model.RemainingData.AsSpan(checked((int)(model.VertexOffset[lod] + mesh.VertexBufferOffset(stream))), mesh.VertexCount * stride);
                var points = new byte[sources.Count * stride];
                for (var i = 0; i < sources.Count; ++i)
                {
                    var point = points.AsSpan(i * stride, stride);
                    old.Slice(sources[i] * stride, stride).CopyTo(point);
                    if (stream == element.Stream)
                        WriteU(point[element.Offset..], element.Type, (uvs[sources[i]].X + (moves[i] ?? 0)) / 2f);
                }

                data.Write(points);
                switch (stream)
                {
                    case 0:
                        meshes[number].VertexBufferOffset1 = (uint)(offset - start);
                        break;
                    case 1:
                        meshes[number].VertexBufferOffset2 = (uint)(offset - start);
                        break;
                    case 2:
                        meshes[number].VertexBufferOffset3 = (uint)(offset - start);
                        break;
                }
            }

            meshes[number].VertexCount = (ushort)sources.Count;
            return sources.Skip(mesh.VertexCount).ToArray();

            ushort GetPoint(ushort vertex, int move)
            {
                if (vertex >= mesh.VertexCount)
                    return vertex;
                if (moves[vertex] is not { } own)
                    moves[vertex] = own = move;
                if (own == move)
                    return vertex;

                if (!known.TryGetValue((vertex, move), out var copy))
                {
                    if (sources.Count > ushort.MaxValue)
                        throw new InvalidDataException("The model has too many points to split its texture.");

                    known[(vertex, move)] = copy = sources.Count;
                    sources.Add(vertex);
                    moves.Add(move);
                }

                return (ushort)copy;
            }
        }
    }

    /// <summary> The left side gets the first half, and the right side the one before it, where small numbers are more exact. </summary>
    private static int GetMove(float position, float u)
        => float.IsFinite(u) ? (position < 0f ? -1 : 0) - (int)Math.Clamp(MathF.Floor(u), -1000f, 1000f) : 0;

    private static void WriteU(Span<byte> data, byte type, float value)
    {
        switch ((MdlFile.VertexType)type)
        {
            case MdlFile.VertexType.Single2 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4:
                BinaryPrimitives.WriteSingleLittleEndian(data, value);
                break;
            case MdlFile.VertexType.Half2 or MdlFile.VertexType.Half4:
                BinaryPrimitives.WriteHalfLittleEndian(data, (System.Half)value);
                break;
            default:
                throw new InvalidDataException("The texture layout of the model has an unknown format.");
        }
    }

    /// <summary> Goes back to a material with one half for both sides. Nothing gets lost, since its texture repeats. </summary>
    public static void Combine(MdlFile model, int materialIndex, string newName)
    {
        // Meshes can share their points, which must only change once.
        var changed = new HashSet<(int Lod, uint Offset)>();
        for (var number = 0; number < model.Meshes.Length; ++number)
        {
            var mesh = model.Meshes[number];
            if (mesh.MaterialIndex != materialIndex || RacialModelDeformer.FindLod(model, number) is var lod && lod == RacialModelDeformer.UnusedLod)
                continue;

            var elements = model.VertexDeclarations[number].VertexElements;
            if (RacialModelDeformer.Find(elements, MdlFile.VertexUsage.UV) is not { } element || !changed.Add((lod, mesh.VertexBufferOffset(element.Stream))))
                continue;

            var uvs = RacialModelDeformer.ReadUvs(model, mesh, elements, lod);
            for (var i = 0; i < uvs.Length; ++i)
                WriteU(RacialModelDeformer.LocateElement(model, mesh, lod, element, i), element.Type, GetOriginalUv(uvs[i]).X);
        }

        model.Materials = [.. model.Materials];
        model.Materials[materialIndex] = newName;
    }
}
