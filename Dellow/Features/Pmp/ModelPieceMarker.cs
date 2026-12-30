using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary>
/// Many mods have separate pieces, such as a belt or a choker, but no way to hide them. This gives each piece an attribute of its
/// own, in a copy of the model, so that Penumbra can turn it off. The pieces look the same as long as they are on.
/// </summary>
/// <param name="outputDirectory"> Where to keep the changed models until they are exported. </param>
/// <param name="state"> Everything the mods had changed when the look was saved. </param>
public sealed partial class ModelPieceMarker(string outputDirectory, MetaDictionary state)
{
    public const string AttributePrefix = "atrx_dellow_";

    /// <summary> The game has 32 bits for the attributes of a model, and Penumbra as many options in a group. </summary>
    public const int MaximumPieceCount = 32;

    private const int MinimumTriangleCount = 20;

    /// <param name="Material"> The material of the piece. </param>
    /// <param name="Location"> Where on the body it is, if that is clear. </param>
    /// <param name="Size"> How many triangles it has, or zero if all sizes are together. </param>
    private readonly record struct Piece(string Material, string? Location, uint Size);

    // An earlier export of Dellow can still hide pieces with its names, and those have nothing to do with the ones here.
    private readonly string[] _names = Enumerable.Range(1, MaximumPieceCount + state.Atr.Count).Select(number => $"{AttributePrefix}{number:D2}")
        .Except(state.Atr.Keys.Select(change => change.Attribute.ToString())).ToArray();

    // Models of the same item for other races or from other versions of a mod use the same option for the same piece.
    private readonly Dictionary<GearModel, List<Piece>> _pieces = [];

    /// <summary> Replaces the models of the export that have pieces without a toggle. </summary>
    public void Mark(PmpExportPlan plan)
    {
        var changed = new Dictionary<(string, string), string>();
        foreach (var (gamePath, filePath) in plan.GetModels().ToArray())
        {
            // Penumbra has custom attributes only for what is worn on the body.
            if (GearModel.Parse(gamePath) is not { IsWeapon: false } gear)
                continue;

            try
            {
                var model = new MdlFile(File.ReadAllBytes(filePath));
                if (!Mark(model, gear))
                    continue;

                Directory.CreateDirectory(outputDirectory);
                var path = Path.Combine(outputDirectory, $"{changed.Count}.mdl");
                File.WriteAllBytes(path, model.Write());
                changed.Add((gamePath, filePath), path);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[PMP] The pieces of '{gamePath}' get no toggles: {ex.Message}");
            }
        }

        foreach (var ((gamePath, filePath), path) in changed)
        {
            if (plan.Files.TryGetValue(gamePath, out var hash) && plan.GetSnapshotFile(hash, gamePath) == filePath)
            {
                plan.Files.Remove(gamePath);
                plan.OtherFiles[gamePath] = path;
            }
            else if (plan.OtherFiles.TryGetValue(gamePath, out var other) && other == filePath)
            {
                plan.OtherFiles[gamePath] = path;
            }

            foreach (var file in plan.Groups.SelectMany(PmpExportPlan.GetContainers).Select(container => container["Files"])
                         .OfType<JObject>().SelectMany(files => files.Properties()))
                if (file.Value.ToString() == filePath && GamePathUtil.Normalize(file.Name) == gamePath)
                    file.Value = path;
        }
    }

    private bool Mark(MdlFile model, GearModel gear)
    {
        // Less detailed versions of a model would need the same pieces. Mods hardly ever have them.
        if (model.LodCount != 1)
            return false;

        // An earlier export of Dellow may have done this already.
        if (model.Attributes.Any(attribute => attribute.StartsWith(AttributePrefix, StringComparison.Ordinal)))
            return false;

        var found = FindPieces(model);
        if (found.Select(item => item.Piece).Distinct().Count() > MaximumPieceCount - model.Attributes.Length)
            found = found.Select(item => (item.SubMesh, item.Piece with { Location = null, Size = 0 })).ToList();
        // A single piece is the whole item, which can be taken off anyway.
        if (found.Select(item => item.Piece).Distinct().Count() < 2)
            return false;

        if (!_pieces.TryGetValue(gear, out var pieces))
            _pieces[gear] = pieces = [];
        var isChanged = false;
        foreach (var group in found.GroupBy(item => item.Piece, item => item.SubMesh))
        {
            var number = pieces.IndexOf(group.Key);
            if (number < 0)
            {
                if (pieces.Count == MaximumPieceCount)
                    continue;

                number = pieces.Count;
                pieces.Add(group.Key);
            }

            if (model.Attributes.Length == MaximumPieceCount)
                break;

            model.Attributes = [.. model.Attributes, _names[number]];
            foreach (var index in group)
                model.SubMeshes[index].AttributeIndexMask = 1u << (model.Attributes.Length - 1);
            isChanged = true;
        }

        return isChanged;
    }

    /// <summary> Finds what has no attribute yet. The body itself is left out, since there would only be a hole. </summary>
    private static List<(int SubMesh, Piece Piece)> FindPieces(MdlFile model)
    {
        var result = new List<(int, Piece)>();
        foreach (var (meshIndex, mesh) in model.Meshes.Index())
        {
            var material = mesh.MaterialIndex < model.Materials.Length ? model.Materials[mesh.MaterialIndex] : string.Empty;
            if (BodyMaterialRegex().IsMatch(material))
                continue;

            for (var i = (int)mesh.SubMeshIndex; i < Math.Min(mesh.SubMeshIndex + mesh.SubMeshCount, model.SubMeshes.Length); ++i)
            {
                var subMesh = model.SubMeshes[i];
                if (subMesh.IndexCount == 0 || subMesh.AttributeIndexMask != 0)
                    continue;

                var locator = new PartLocator();
                locator.Add(model, meshIndex, subMesh);
                result.Add((i, new Piece(material, locator.GetName(), subMesh.IndexCount / 3)));
            }
        }

        // Mods have forgotten bits of a few triangles, which only make sense together with the piece that they belong to.
        return result.ConvertAll(item => item.Item2.Size >= MinimumTriangleCount
            ? item
            : (item.Item1, result.Select(other => other.Item2)
                .Where(other => other.Material == item.Item2.Material && other.Size >= MinimumTriangleCount)
                .DefaultIfEmpty(item.Item2).MaxBy(other => other.Size)));
    }

    [GeneratedRegex(@"(^|/)mt_c\d{4}[bfhtz]\d{4}[^/]*$", RegexOptions.IgnoreCase)]
    private static partial Regex BodyMaterialRegex();
}
