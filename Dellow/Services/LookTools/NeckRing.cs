using System.Buffers.Binary;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Files;

namespace Dellow.Services.LookTools;

/// <summary>
/// The game has a small ring of skin right where the head and the body meet, so that there is never a hole. It has the skin of the
/// first face of the race, no matter which face is worn, and shows as a line if that one looks different. This gives it the skin of
/// the body instead.
/// </summary>
internal static class NeckRing
{
    private const string Folder = "/obj/body/b0002/";
    // In meters. The other parts of this model are at the wrists, the waist and the ankles.
    private const float Reach = 0.02f;

    /// <summary> Whether a mesh is this ring. It is not a part of the edge of the face or the body. </summary>
    public static bool IsRing(ViewerMesh mesh)
        => mesh.ModelPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase) && mesh.ModelPath.Contains(Folder, StringComparison.OrdinalIgnoreCase);

    /// <param name="bodies"> The character as it is, and after that without clothes. </param>
    /// <returns> The changed look, or the same one if there is nothing to change. </returns>
    public static OutfitLabLook Fix(OutfitLabLook look, SnapshotModelReader reader, IReadOnlyList<ViewerModel> bodies)
    {
        if (bodies.SelectMany(body => body.Meshes).FirstOrDefault(IsRing) is not { ModelPath: { } path } || !reader.Files.Exists(path))
            return look;

        // The skin that is shown decides, and the one below the clothes only without it.
        foreach (var body in bodies)
        {
            var seam = NeckJoiner.FindSeams([bodies[0], body]).Body;
            var edges = body.Meshes.Where(mesh => mesh.TakesSkinPictures && mesh.Material.Surface == ViewerSurface.Skin && !IsRing(mesh))
                .Select(mesh => (Mesh: mesh, Points: GetEdge(mesh, seam))).Where(item => item.Points.Count > 0).ToArray();
            if (edges.Length == 0)
                continue;

            var material = edges.GroupBy(item => item.Mesh.Material.Path, StringComparer.OrdinalIgnoreCase).MaxBy(group => group.Sum(item => item.Points.Count))!;
            if (SkinStamper.FindUsualPlace(reader, material.Select(item => item.Mesh), seam) is not { } place)
                continue;

            var model = reader.ReadOriginalModel(path).Model;
            if (!Change(model, edges.SelectMany(item => item.Points).ToArray(), place, Path.GetFileName(material.Key)))
                return look;

            var newFiles = look.NewFiles.Clone();
            var files = new Dictionary<string, string>(look.Look.Files, StringComparer.OrdinalIgnoreCase);
            var swaps = new Dictionary<string, string>(look.Look.Swaps, StringComparer.OrdinalIgnoreCase);
            var before = files.GetValueOrDefault(path);
            files[path] = newFiles.Add(model.Write(), before);
            if (files[path] == before)
                return look;

            swaps.Remove(path);
            return new OutfitLabLook(look.Look with { Files = files, Swaps = swaps, NewFiles = newFiles }, newFiles, look.Problems);
        }

        return look;
    }

    private static List<ViewerVertex> GetEdge(ViewerMesh mesh, IReadOnlySet<(Vector3, Vector3)> seam)
    {
        var result = new List<ViewerVertex>();
        for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            for (var j = 0; j < 3; ++j)
            {
                var (a, b) = (mesh.Vertices[mesh.Indices[i + j]], mesh.Vertices[mesh.Indices[i + (j + 1) % 3]]);
                if (!seam.Contains(NeckJoiner.GetLine(a.Position, b.Position)))
                    continue;

                result.Add(a);
                result.Add(b);
            }

        return result;
    }

    /// <param name="place"> On the texture. One is enough for all of it, since the skin hardly changes there, and it never goes over the border of a piece. </param>
    /// <returns> Whether the model has such a ring. </returns>
    private static bool Change(MdlFile model, ViewerVertex[] edge, Vector2 place, string material)
    {
        var hasRing = false;
        for (var i = 0; i < model.Meshes.Length; ++i)
        {
            var lod = RacialModelDeformer.FindLod(model, i);
            if (lod == RacialModelDeformer.UnusedLod || model.Meshes[i].VertexCount == 0)
                continue;

            var mesh = model.Meshes[i];
            var elements = model.VertexDeclarations[i].VertexElements;
            var positions = RacialModelDeformer.ReadPositions(model, i, lod).Positions;
            var corners = RacialModelDeformer.ReadIndices(model, mesh, lod).Where(corner => corner < positions.Length).Distinct().ToArray();
            var isAll = true;
            var isRing = false;
            foreach (var corner in corners)
            {
                var nearest = edge.MinBy(point => Vector3.DistanceSquared(point.Position, positions[corner]));
                if (Vector3.DistanceSquared(nearest.Position, positions[corner]) > Reach * Reach)
                {
                    isAll = false;
                    continue;
                }

                isRing = true;
                Write(MdlFile.VertexUsage.Normal, new Vector4(nearest.Normal, 0f), false);
                Write(MdlFile.VertexUsage.Tangent1, nearest.Upward, true);
                WritePlace();
                if (RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Color) is { } color && (MdlFile.VertexType)color.Type == MdlFile.VertexType.NByte4)
                {
                    var data = RacialModelDeformer.LocateElement(model, mesh, lod, color, corner);
                    for (var j = 0; j < 4; ++j)
                        data[j] = (byte)Math.Clamp(MathF.Round(nearest.Color[j] * byte.MaxValue), 0f, byte.MaxValue);
                }

                continue;

                void Write(MdlFile.VertexUsage usage, Vector4 value, bool hasSide)
                {
                    if (RacialModelDeformer.Find(elements, usage) is not { } element || value.AsVector3().LengthSquared() < 0.01f)
                        return;

                    var data = RacialModelDeformer.LocateElement(model, mesh, lod, element, corner);
                    if (!RacialModelDeformer.TryReadDirection(data, element.Type, out _))
                        return;

                    RacialModelDeformer.WriteVector(data, element.Type, new Vector4(Vector3.Normalize(value.AsVector3()), 0f), false);
                    // The last number is which way the texture goes.
                    if (hasSide && (MdlFile.VertexType)element.Type == MdlFile.VertexType.NByte4)
                        data[3] = value.W < 0f ? (byte)0 : byte.MaxValue;
                }

                void WritePlace()
                {
                    if (RacialModelDeformer.Find(elements, MdlFile.VertexUsage.UV) is not { } element)
                        return;

                    var data = RacialModelDeformer.LocateElement(model, mesh, lod, element, corner);
                    for (var j = 0; j < 2; ++j)
                        if ((MdlFile.VertexType)element.Type is MdlFile.VertexType.Half2 or MdlFile.VertexType.Half4)
                            BinaryPrimitives.WriteHalfLittleEndian(data[(j * 2)..], (Half)place[j]);
                        else if ((MdlFile.VertexType)element.Type is MdlFile.VertexType.Single2 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4)
                            BinaryPrimitives.WriteSingleLittleEndian(data[(j * 4)..], place[j]);
                }
            }

            hasRing |= isRing;
            // The other parts already have the skin of the body.
            if (isRing && isAll)
                model.Meshes[i].MaterialIndex = GetMaterial(model, material);
        }

        return hasRing;
    }

    private static ushort GetMaterial(MdlFile model, string name)
    {
        // The game puts the race of the skin into these names itself, so only the end counts.
        var end = name[name.IndexOf('_', StringComparison.Ordinal)..];
        end = end[Math.Max(0, end.IndexOf('_', 1))..];
        for (var i = 0; i < model.Materials.Length; ++i)
            if (model.Materials[i].Contains("b0001_", StringComparison.OrdinalIgnoreCase) && model.Materials[i].EndsWith(end, StringComparison.OrdinalIgnoreCase))
                return (ushort)i;

        model.Materials = [.. model.Materials, $"/{name}"];
        return (ushort)(model.Materials.Length - 1);
    }
}
