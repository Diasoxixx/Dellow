using Lumina.Data.Parsing;
using Penumbra.GameData.Files;

namespace Dellow.Services.LookTools;

/// <summary>
/// Takes meshes out of a model of the game together with all of their data. Everything else stays, also the shapes, the other
/// levels of detail and settings such as the height of heels.
/// </summary>
internal static class MeshRemover
{
    // Each kind of data starts at a multiple of this, as in the models of the game.
    private const int Alignment = 16;

    /// <param name="meshes"> The numbers of the meshes to keep. Without any, nothing changes. </param>
    public static void Keep(MdlFile model, IReadOnlyCollection<int> meshes)
    {
        var kept = meshes.Distinct().Order().ToArray();
        if (kept.Length == 0 || kept.Length == model.Meshes.Length)
            return;

        var newMeshes = Array.ConvertAll(kept, mesh => model.Meshes[mesh]);
        var parts = new List<MdlStructs.SubmeshStruct>();
        var shapes = Array.ConvertAll(model.Shapes, _ => (Starts: new ushort[3], Counts: new ushort[3]));
        var shapeMeshes = new List<MdlStructs.ShapeMeshStruct>();
        var (vertexOffset, indexOffset, vertexSize, indexSize) = (new uint[3], new uint[3], new uint[3], new uint[3]);
        using var data = new MemoryStream();

        var lodCount = 0;
        for (var level = 0; level < model.LodCount; ++level)
        {
            var lod = model.Lods[level];
            var own = Enumerable.Range(0, kept.Length).Where(i => IsIn(lod, kept[i])).ToArray();
            // The game shows nothing for a level without meshes, but keeps the last one that there is.
            if (own.Length == 0)
                break;

            ++lodCount;
            Align();
            vertexOffset[level] = (uint)data.Position;
            foreach (var i in own)
            {
                var old = model.Meshes[kept[i]];
                newMeshes[i].VertexBufferOffset1 = CopyStream(old, 0, level);
                newMeshes[i].VertexBufferOffset2 = CopyStream(old, 1, level);
                newMeshes[i].VertexBufferOffset3 = CopyStream(old, 2, level);
            }

            Align();
            vertexSize[level] = (uint)data.Position - vertexOffset[level];
            indexOffset[level] = (uint)data.Position;
            var starts = new Dictionary<uint, uint>();
            foreach (var i in own)
            {
                var old = model.Meshes[kept[i]];
                Align();
                var start = ((uint)data.Position - indexOffset[level]) / sizeof(ushort);
                data.Write(model.RemainingData, checked((int)(model.IndexOffset[level] + old.StartIndex * sizeof(ushort))),
                    checked((int)old.IndexCount * sizeof(ushort)));
                starts[old.StartIndex] = start;
                newMeshes[i].StartIndex = start;
                newMeshes[i].SubMeshIndex = (ushort)parts.Count;
                foreach (var part in model.SubMeshes.AsSpan(old.SubMeshIndex, old.SubMeshCount))
                    parts.Add(part with { IndexOffset = part.IndexCount == 0 ? start : part.IndexOffset - old.StartIndex + start });
            }

            Align();
            indexSize[level] = (uint)data.Position - indexOffset[level];

            for (var i = 0; i < shapes.Length; ++i)
            {
                shapes[i].Starts[level] = (ushort)shapeMeshes.Count;
                foreach (var shape in model.ShapeMeshes.AsSpan(model.Shapes[i].ShapeMeshStartIndex[level], model.Shapes[i].ShapeMeshCount[level]))
                    if (starts.TryGetValue(shape.MeshIndexOffset, out var start))
                        shapeMeshes.Add(shape with { MeshIndexOffset = start });
                shapes[i].Counts[level] = (ushort)(shapeMeshes.Count - shapes[i].Starts[level]);
            }

            lod.VertexDataOffset = vertexOffset[level];
            lod.IndexDataOffset = indexOffset[level];
            lod.VertexBufferSize = vertexSize[level];
            lod.IndexBufferSize = indexSize[level];
            lod.EdgeGeometryDataOffset = 0;
            lod.EdgeGeometrySize = 0;
            model.Lods[level] = Renumber(lod);
        }

        if (lodCount == 0)
            return;

        // Meshes of levels that are gone would name materials that nothing shows.
        var count = Enumerable.Range(0, kept.Length).Count(i => Enumerable.Range(0, lodCount).Any(level => IsIn(model.Lods[level], i)));
        newMeshes = newMeshes[..count];
        for (var level = lodCount; level < model.Lods.Length; ++level)
        {
            var end = (ushort)count;
            model.Lods[level] = new MdlStructs.LodStruct
            {
                MeshIndex = end, WaterMeshIndex = end, ShadowMeshIndex = end, VerticalFogMeshIndex = end
            };
        }

        var materials = newMeshes.Select(mesh => mesh.MaterialIndex).Distinct().Order().ToArray();
        for (var i = 0; i < newMeshes.Length; ++i)
            newMeshes[i].MaterialIndex = (ushort)Array.IndexOf(materials, newMeshes[i].MaterialIndex);
        for (var i = 0; i < shapes.Length; ++i)
            (model.Shapes[i].ShapeMeshStartIndex, model.Shapes[i].ShapeMeshCount) = shapes[i];

        model.VertexDeclarations = Array.ConvertAll(kept[..count], mesh => model.VertexDeclarations[mesh]);
        model.Materials = Array.ConvertAll(materials, material => model.Materials[material]);
        model.Meshes = newMeshes;
        model.SubMeshes = [.. parts];
        model.ShapeMeshes = [.. shapeMeshes];
        model.LodCount = (byte)lodCount;
        (model.VertexOffset, model.IndexOffset) = (vertexOffset, indexOffset);
        (model.VertexBufferSize, model.IndexBufferSize) = (vertexSize, indexSize);
        model.RemainingData = data.ToArray();
        // Only scenery has more levels than these.
        model.Flags2 &= ~MdlStructs.ModelFlags2.ExtraLodEnabled;
        model.ExtraLods = [];
        return;

        uint CopyStream(Penumbra.GameData.Files.ModelStructs.MeshStruct mesh, int stream, int level)
        {
            if (stream >= mesh.VertexStreamCount || mesh.VertexBufferStride(stream) == 0)
                return 0;

            var start = (uint)data.Position - vertexOffset[level];
            data.Write(model.RemainingData, checked((int)(model.VertexOffset[level] + mesh.VertexBufferOffset(stream))),
                mesh.VertexCount * mesh.VertexBufferStride(stream));
            return start;
        }

        void Align()
        {
            while (data.Position % Alignment != 0)
                data.WriteByte(0);
        }

        MdlStructs.LodStruct Renumber(MdlStructs.LodStruct lod)
        {
            (lod.MeshIndex, lod.MeshCount) = Range(lod.MeshIndex, lod.MeshCount);
            (lod.WaterMeshIndex, lod.WaterMeshCount) = Range(lod.WaterMeshIndex, lod.WaterMeshCount);
            (lod.ShadowMeshIndex, lod.ShadowMeshCount) = Range(lod.ShadowMeshIndex, lod.ShadowMeshCount);
            (lod.VerticalFogMeshIndex, lod.VerticalFogMeshCount) = Range(lod.VerticalFogMeshIndex, lod.VerticalFogMeshCount);
            return lod;
        }

        (ushort Index, ushort Count) Range(ushort index, ushort number)
            => ((ushort)kept.Count(mesh => mesh < index), (ushort)kept.Count(mesh => mesh >= index && mesh < index + number));
    }

    private static bool IsIn(MdlStructs.LodStruct lod, int mesh)
        => Has(lod.MeshIndex, lod.MeshCount, mesh) || Has(lod.WaterMeshIndex, lod.WaterMeshCount, mesh)
                                                   || Has(lod.ShadowMeshIndex, lod.ShadowMeshCount, mesh)
                                                   || Has(lod.VerticalFogMeshIndex, lod.VerticalFogMeshCount, mesh);

    private static bool Has(ushort index, ushort count, int mesh)
        => mesh >= index && mesh < index + count;
}
