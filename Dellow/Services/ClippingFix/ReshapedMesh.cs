using Dellow.Services.RaceConversion;
using Lumina.Data.Parsing;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.ClippingFix;

/// <summary> The points of a mesh as they are on the character, and how they move. </summary>
internal sealed class ReshapedMesh
{
    private readonly MdlFile _model;
    private readonly int _index;
    private readonly MdlStructs.VertexElement _position;
    private readonly Vector3[] _filePositions;
    private readonly TransformMatrix[]? _matrices;

    /// <param name="indices"> The number of the mesh, and of all others that use the same points. </param>
    /// <param name="matrices"> How the model is reshaped for the character after this. Null if it is not. </param>
    public ReshapedMesh(MdlFile model, IReadOnlyList<int> indices, int lod, TransformMatrix[]? matrices)
    {
        _model = model;
        _index = indices[0];
        _matrices = matrices;
        Indices = indices;
        Lod = lod;
        (_position, _filePositions) = RacialModelDeformer.ReadPositions(model, _index, lod);
        Positions = matrices == null ? _filePositions : _filePositions.Select((position, i) => matrices[i] * position).ToArray();
        Moves = new Vector3[Positions.Length];
        Normals = ReadNormals();
        Corners = indices.SelectMany(index => ReadCorners(index)).ToArray();
        ShapeCorners = indices.SelectMany(ReadShapeCorners).ToArray();
    }

    public IReadOnlyList<int> Indices { get; }
    public int Lod { get; }

    public ushort Material
        => _model.Meshes[_index].MaterialIndex;

    public Vector3[] Positions { get; }

    /// <summary> How far each point moves. </summary>
    public Vector3[] Moves { get; set; }

    public Vector3[] Normals { get; }

    /// <summary> Three points for each triangle. </summary>
    public int[] Corners { get; }

    /// <summary> The triangles that are different while a shape is shown. </summary>
    public int[] ShapeCorners { get; }

    /// <summary> Changes the model. </summary>
    /// <param name="turns"> How the surface turns at each point, or null where it does not. </param>
    /// <returns> How far the points went at most in the space of the model. </returns>
    public float Write(Quaternion?[] turns)
    {
        var mesh = _model.Meshes[_index];
        var directions = _model.VertexDeclarations[_index].VertexElements.Where(RacialModelDeformer.IsDirection).ToArray();
        var largest = 0f;
        for (var i = 0; i < Positions.Length; ++i)
        {
            // Everything here is for the character, but the game reshapes the model for it after this.
            var matrix = _matrices?[i] ?? TransformMatrix.Identity;
            var hasBack = matrix.TryInvert(out var back);
            if (Moves[i] != Vector3.Zero)
            {
                var move = hasBack ? back * new Vector4(Moves[i], 0f) : Moves[i];
                largest = MathF.Max(largest, move.Length());
                RacialModelDeformer.WriteVector(RacialModelDeformer.LocateElement(_model, mesh, Lod, _position, i), _position.Type,
                    new Vector4(_filePositions[i] + move, 1f), true);
            }

            if (turns[i] is not { } turn || !hasBack)
                continue;

            foreach (var element in directions)
            {
                var data = RacialModelDeformer.LocateElement(_model, mesh, Lod, element, i);
                if (!RacialModelDeformer.TryReadUsedDirection(data, element, out var value))
                    continue;

                var direction = value.AsVector3();
                Vector3 turned;
                if ((MdlFile.VertexUsage)element.Usage == MdlFile.VertexUsage.Normal)
                {
                    var normal = Vector3.Transform(RacialModelDeformer.TransformNormal(matrix, direction), turn);
                    turned = new Vector3(Vector3.Dot(matrix.XColumn, normal), Vector3.Dot(matrix.YColumn, normal),
                        Vector3.Dot(matrix.ZColumn, normal));
                }
                else
                {
                    turned = back * new Vector4(Vector3.Transform(matrix * new Vector4(direction, 0f), turn), 0f);
                }

                if (turned.LengthSquared() > 1e-12f)
                    RacialModelDeformer.WriteVector(data, element.Type,
                        new Vector4(turned * (direction.Length() / turned.Length()), value.W), false);
            }
        }

        return largest;
    }

    /// <summary> Changes the color that the model has at a point. </summary>
    /// <returns> How much one of the four numbers changes at most, from zero to one. Nothing without any colors. </returns>
    public float WriteColor(int point, Vector4 color)
    {
        if (RacialModelDeformer.Find(_model.VertexDeclarations[_index].VertexElements, MdlFile.VertexUsage.Color) is not { } element
            || (MdlFile.VertexType)element.Type != MdlFile.VertexType.NByte4)
            return 0f;

        var data = RacialModelDeformer.LocateElement(_model, _model.Meshes[_index], Lod, element, point);
        var largest = 0;
        for (var i = 0; i < 4; ++i)
        {
            var value = (byte)Math.Clamp(MathF.Round(color[i] * byte.MaxValue), 0f, byte.MaxValue);
            largest = Math.Max(largest, Math.Abs(value - data[i]));
            data[i] = value;
        }

        return largest / (float)byte.MaxValue;
    }

    private Vector3[] ReadNormals()
    {
        var result = new Vector3[Positions.Length];
        if (RacialModelDeformer.Find(_model.VertexDeclarations[_index].VertexElements, MdlFile.VertexUsage.Normal) is not { } element)
            return result;

        for (var i = 0; i < result.Length; ++i)
        {
            var data = RacialModelDeformer.LocateElement(_model, _model.Meshes[_index], Lod, element, i);
            if (!RacialModelDeformer.TryReadUsedDirection(data, element, out var value))
                continue;

            var normal = _matrices == null ? value.AsVector3() : RacialModelDeformer.TransformNormal(_matrices[i], value.AsVector3());
            if (normal.LengthSquared() > 1e-12f)
                result[i] = Vector3.Normalize(normal);
        }

        return result;
    }

    private IEnumerable<int> ReadCorners(int index)
        => Clean(RacialModelDeformer.ReadIndices(_model, _model.Meshes[index], Lod));

    private IEnumerable<int> ReadShapeCorners(int index)
    {
        var corners = RacialModelDeformer.ReadIndices(_model, _model.Meshes[index], Lod);
        foreach (var values in RacialModelDeformer.GetShapeValues(_model, _model.Meshes[index], Lod))
        {
            var changed = (ushort[])corners.Clone();
            var triangles = new HashSet<int>();
            foreach (var value in values)
                if (value.BaseIndicesIndex < corners.Length)
                {
                    changed[value.BaseIndicesIndex] = value.ReplacingVertexIndex;
                    triangles.Add(value.BaseIndicesIndex / 3);
                }

            foreach (var corner in Clean(triangles.Where(triangle => triangle * 3 + 2 < changed.Length)
                         .SelectMany(triangle => changed.Skip(triangle * 3).Take(3)).ToArray()))
                yield return corner;
        }
    }

    /// <summary> Damaged models can have triangles with points that do not exist. </summary>
    private IEnumerable<int> Clean(ushort[] corners)
    {
        for (var i = 0; i + 2 < corners.Length; i += 3)
            if (Math.Max(corners[i], Math.Max(corners[i + 1], corners[i + 2])) < Positions.Length)
                for (var j = 0; j < 3; ++j)
                    yield return corners[i + j];
    }
}
