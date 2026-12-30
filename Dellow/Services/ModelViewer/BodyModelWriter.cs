using System.Buffers.Binary;
using Dellow.Services.RaceConversion;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.ModelStructs;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// Makes one model for the game out of meshes that are from several. The points keep everything that they have in their own
/// models, also what the viewer does not know about.
/// </summary>
internal sealed class BodyModelWriter
{
    // Each kind of data starts at a multiple of this, as in the models of the game.
    private const int Alignment = 16;

    private readonly List<MdlStructs.VertexDeclarationStruct> _declarations = [];
    private readonly List<MeshStruct> _meshes = [];
    private readonly List<MdlStructs.SubmeshStruct> _parts = [];
    private readonly List<BoneTableStruct> _boneTables = [];
    private readonly List<ushort> _partBones = [];
    private readonly List<string> _materials = [];
    private readonly List<string> _attributes = [];
    private readonly List<string> _bones = [];
    private readonly List<MdlStructs.BoundingBoxStruct> _boneBounds = [];
    private readonly MemoryStream _vertices = new();
    private readonly List<ushort> _indices = [];
    private Vector3 _minimum = new(float.MaxValue);
    private Vector3 _maximum = new(float.MinValue);

    /// <param name="template"> Has the settings of the new model, such as how far away it is still shown. </param>
    /// <param name="meshes"> The meshes with the models that they were read from. </param>
    /// <returns> The file, or null if there is nothing in it. </returns>
    public static byte[]? Write(MdlFile template, IEnumerable<(MdlFile Model, ViewerMesh Mesh)> meshes)
    {
        var writer = new BodyModelWriter();
        foreach (var (model, mesh) in meshes.OrderBy(item => item.Model.Materials[item.Model.Meshes[item.Mesh.MeshIndex].MaterialIndex],
                     StringComparer.Ordinal))
            if (mesh.Indices.Length > 0)
                writer.Add(model, mesh);
        return writer._meshes.Count == 0 ? null : writer.Finish(template);
    }

    /// <summary> Makes a model out of some parts of others. Only has the most detailed level, and no shapes. </summary>
    /// <param name="template"> Has the settings of the new model, such as how far away it is still shown. </param>
    /// <param name="models"> The models, and what tells for each of their meshes which points to use. </param>
    /// <returns> The file, or null if there is nothing in it. </returns>
    public static byte[]? Write(MdlFile template, IEnumerable<(MdlFile Model, Func<int, bool[]> GetIncluded)> models)
    {
        var writer = new BodyModelWriter();
        foreach (var (model, getIncluded) in models)
            for (var i = 0; i < model.Lods[0].MeshCount; ++i)
                writer.Add(model, model.Lods[0].MeshIndex + i, getIncluded(model.Lods[0].MeshIndex + i));
        return writer._meshes.Count == 0 ? null : writer.Finish(template);
    }

    private void Add(MdlFile model, int number, bool[] isIncluded)
    {
        var mesh = model.Meshes[number];
        var start = _indices.Count;
        var parts = new List<MdlStructs.SubmeshStruct>();
        // A mesh without parts is shown as a whole.
        var all = mesh.SubMeshCount > 0
            ? model.SubMeshes.AsSpan(mesh.SubMeshIndex, mesh.SubMeshCount)
            : [new MdlStructs.SubmeshStruct { IndexOffset = mesh.StartIndex, IndexCount = mesh.IndexCount }];
        foreach (var part in all)
        {
            var partStart = _indices.Count;
            for (var i = 0u; i + 2 < part.IndexCount; i += 3)
            {
                var (a, b, c) = (Read(part.IndexOffset + i), Read(part.IndexOffset + i + 1), Read(part.IndexOffset + i + 2));
                // Parts that were taken out of a model leave triangles behind that have no size.
                if (a != b && b != c && a != c && isIncluded[a] && isIncluded[b] && isIncluded[c])
                    _indices.AddRange([a, b, c]);
            }

            if (_indices.Count > partStart)
                parts.Add(part with
                {
                    IndexOffset = (uint)partStart, IndexCount = (uint)(_indices.Count - partStart),
                    AttributeIndexMask = GetAttributes(model, part.AttributeIndexMask)
                });
        }

        if (parts.Count == 0)
            return;

        var bones = AddBones(model, mesh);
        var positions = RacialModelDeformer.ReadPositions(model, number, 0).Positions;
        foreach (var index in _indices.Skip(start))
        {
            _minimum = Vector3.Min(_minimum, positions[index]);
            _maximum = Vector3.Max(_maximum, positions[index]);
        }

        var result = mesh;
        result.MaterialIndex = GetNumber(_materials, model.Materials[mesh.MaterialIndex]);
        result.IndexCount = (uint)(_indices.Count - start);
        result.StartIndex = (uint)start;
        result.SubMeshIndex = (ushort)_parts.Count;
        result.SubMeshCount = (ushort)parts.Count;
        result.BoneTableIndex = (ushort)_boneTables.Count;
        result.VertexBufferOffset1 = AddStream(model, mesh, 0);
        result.VertexBufferOffset2 = AddStream(model, mesh, 1);
        result.VertexBufferOffset3 = AddStream(model, mesh, 2);
        _parts.AddRange(parts.Select(part => part with
        {
            BoneStartIndex = (ushort)_partBones.Count, BoneCount = (ushort)bones.Length
        }));
        _partBones.AddRange(bones);
        _boneTables.Add(new BoneTableStruct { BoneIndex = bones, BoneCount = (uint)bones.Length });
        _declarations.Add(model.VertexDeclarations[number]);
        _meshes.Add(result);
        while (_indices.Count * sizeof(ushort) % Alignment != 0)
            _indices.Add(0);
        return;

        ushort Read(uint index)
            => BinaryPrimitives.ReadUInt16LittleEndian(
                model.RemainingData.AsSpan(checked((int)(model.IndexOffset[0] + index * sizeof(ushort)))));
    }

    /// <summary> A part is hidden with any of its attributes, which are bits by their place in the list. </summary>
    private uint GetAttributes(MdlFile model, uint mask)
    {
        var result = 0u;
        for (var i = 0; i < Math.Min(model.Attributes.Length, 32); ++i)
            if ((mask & (1u << i)) != 0 && GetNumber(_attributes, model.Attributes[i]) is < 32 and var number)
                // More of them have no bit, and would hide something else.
                result |= 1u << number;
        return result;
    }

    private void Add(MdlFile model, ViewerMesh source)
    {
        var mesh = model.Meshes[source.MeshIndex];
        var elements = model.VertexDeclarations[source.MeshIndex].VertexElements;
        if (source.Vertices.Length != mesh.VertexCount)
            throw new InvalidDataException("The points of the body do not belong to its model.");

        var result = mesh;
        result.MaterialIndex = GetNumber(_materials, model.Materials[mesh.MaterialIndex]);
        result.IndexCount = (uint)source.Indices.Length;
        result.StartIndex = (uint)_indices.Count;
        result.SubMeshIndex = (ushort)_parts.Count;
        result.SubMeshCount = 1;
        result.BoneTableIndex = (ushort)_boneTables.Count;
        result.VertexBufferOffset1 = AddStream(model, mesh, 0);
        result.VertexBufferOffset2 = AddStream(model, mesh, 1);
        result.VertexBufferOffset3 = AddStream(model, mesh, 2);
        WritePositions(result, elements, source);

        var bones = AddBones(model, mesh);
        _parts.Add(new MdlStructs.SubmeshStruct
        {
            IndexOffset = result.StartIndex,
            IndexCount = result.IndexCount,
            BoneStartIndex = (ushort)_partBones.Count,
            BoneCount = (ushort)bones.Length
        });
        _partBones.AddRange(bones);
        _boneTables.Add(new BoneTableStruct { BoneIndex = bones, BoneCount = (uint)bones.Length });
        _declarations.Add(new MdlStructs.VertexDeclarationStruct { VertexElements = elements });
        _meshes.Add(result);

        for (var i = 0; i + 2 < source.Indices.Length; i += 3)
        {
            var (a, b, c) = (source.Indices[i], source.Indices[i + 1], source.Indices[i + 2]);
            _indices.AddRange(source.IsTurned ? [a, c, b] : [a, b, c]);
        }

        while (_indices.Count * sizeof(ushort) % Alignment != 0)
            _indices.Add(0);
    }

    private uint AddStream(MdlFile model, MeshStruct mesh, int stream)
    {
        if (stream >= mesh.VertexStreamCount || mesh.VertexBufferStride(stream) == 0)
            return 0;

        var start = (uint)_vertices.Position;
        _vertices.Write(model.RemainingData, checked((int)(model.VertexOffset[0] + mesh.VertexBufferOffset(stream))),
            mesh.VertexCount * mesh.VertexBufferStride(stream));
        while (_vertices.Position % Alignment != 0)
            _vertices.WriteByte(0);
        return start;
    }

    /// <summary> Some points were moved to fit to the rest of the body. </summary>
    private void WritePositions(MeshStruct mesh, MdlStructs.VertexElement[] elements, ViewerMesh source)
    {
        var position = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Position)
                       ?? throw new InvalidDataException("The model has a mesh without positions.");
        var data = _vertices.GetBuffer().AsSpan((int)mesh.VertexBufferOffset(position.Stream) + position.Offset);
        for (var i = 0; i < source.Vertices.Length; ++i)
            RacialModelDeformer.WriteVector(data[(i * mesh.VertexBufferStride(position.Stream))..], position.Type,
                new Vector4(source.Vertices[i].Position, 1f), true);

        foreach (var index in source.Indices)
        {
            _minimum = Vector3.Min(_minimum, source.Vertices[index].Position);
            _maximum = Vector3.Max(_maximum, source.Vertices[index].Position);
        }
    }

    /// <summary> The points name their bones by the place in the table of their mesh, so the order has to stay. </summary>
    private ushort[] AddBones(MdlFile model, MeshStruct mesh)
    {
        if (mesh.BoneTableIndex >= model.BoneTables.Length)
            return [];

        var table = model.BoneTables[mesh.BoneTableIndex];
        return table.BoneIndex.Take((int)table.BoneCount).Select(index =>
        {
            var count = _bones.Count;
            var number = GetNumber(_bones, model.Bones[index]);
            if (_bones.Count > count)
                _boneBounds.Add(index < model.BoneBoundingBoxes.Length ? model.BoneBoundingBoxes[index] : MdlFile.EmptyBoundingBox);
            return number;
        }).ToArray();
    }

    private static ushort GetNumber(List<string> names, string name)
    {
        var number = names.IndexOf(name);
        if (number >= 0)
            return (ushort)number;

        names.Add(name);
        return (ushort)(names.Count - 1);
    }

    private byte[] Finish(MdlFile template)
    {
        var vertexSize = (int)_vertices.Length;
        var indexSize = _indices.Count * sizeof(ushort);
        var data = new byte[vertexSize + indexSize];
        _vertices.GetBuffer().AsSpan(0, vertexSize).CopyTo(data);
        for (var i = 0; i < _indices.Count; ++i)
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(vertexSize + i * sizeof(ushort)), _indices[i]);

        var count = (ushort)_meshes.Count;
        // The ranges of the kinds of meshes that it does not have start at the end.
        var lod = new MdlStructs.LodStruct
        {
            MeshCount = count,
            ModelLodRange = template.Lods[0].ModelLodRange,
            TextureLodRange = template.Lods[0].TextureLodRange,
            WaterMeshIndex = count,
            ShadowMeshIndex = count,
            VerticalFogMeshIndex = count,
            EdgeGeometryDataOffset = 0,
            VertexBufferSize = (uint)vertexSize,
            IndexBufferSize = (uint)indexSize,
            IndexDataOffset = (uint)vertexSize
        };
        var empty = new MdlStructs.LodStruct
        {
            MeshIndex = count, WaterMeshIndex = count, ShadowMeshIndex = count, VerticalFogMeshIndex = count
        };
        var bounds = new MdlStructs.BoundingBoxStruct
        {
            Min = [_minimum.X, _minimum.Y, _minimum.Z, 1f],
            Max = [_maximum.X, _maximum.Y, _maximum.Z, 1f]
        };
        return new MdlFile
        {
            Version = MdlFile.V6,
            Radius = Math.Max(_minimum.Length(), _maximum.Length()),
            ModelClipOutDistance = template.ModelClipOutDistance,
            ShadowClipOutDistance = template.ShadowClipOutDistance,
            Unknown8 = template.Unknown8,
            Unknown9 = template.Unknown9,
            Flags1 = template.Flags1,
            Flags2 = template.Flags2 & ~MdlStructs.ModelFlags2.ExtraLodEnabled,
            Flags3 = template.Flags3,
            LodCount = 1,
            VertexOffset = [0, 0, 0],
            IndexOffset = [(uint)vertexSize, 0, 0],
            VertexBufferSize = [(uint)vertexSize, 0, 0],
            IndexBufferSize = [(uint)indexSize, 0, 0],
            BoundingBoxes = bounds,
            ModelBoundingBoxes = bounds,
            VertexDeclarations = [.. _declarations],
            Meshes = [.. _meshes],
            SubMeshes = [.. _parts],
            BoneTables = [.. _boneTables],
            SubMeshBoneMap = [.. _partBones],
            BoneBoundingBoxes = [.. _boneBounds],
            Materials = [.. _materials],
            Attributes = [.. _attributes],
            Bones = [.. _bones],
            Lods = [lod, empty, empty],
            RemainingData = data,
            Valid = true
        }.Write();
    }
}
