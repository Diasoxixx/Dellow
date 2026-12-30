using System.Text.RegularExpressions;
using Dellow.Services.MaterialFixes;

namespace Dellow.Services.ModelViewer;

/// <summary> What to do about the materials that a snapshot does not have. </summary>
public sealed partial class SnapshotModelReader
{
    private const int MaximumSimilarMaterials = 8;

    private readonly Dictionary<string, MissingMaterial> _missingMaterials = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Materials of the same model, and those that the game has for the same item, as they mostly fit well. </summary>
    public IReadOnlyList<MaterialOffer> GetSimilarMaterials(MissingMaterial missing)
        => missing.Similar.Concat(missing.GamePaths.SelectMany(GetOriginalPaths)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(_files.HasContent).Take(MaximumSimilarMaterials)
            .Select(path => (Path: path, Content: _files.Read(path))).Where(item => item.Content != null)
            .Select(item => new MaterialOffer(_files.IsModded(item.Path) ? Path.GetFileName(item.Path) : $"{Path.GetFileName(item.Path)} (of the game)",
                item.Content!,
                // Everything else is there already.
                path => _files.IsModded(path) ? _files.Read(path) : null)).ToArray();

    /// <summary> What the game itself could have next to a material of a mod. </summary>
    internal static IEnumerable<string> GetOriginalPaths(string path)
    {
        var folder = path[..(path.LastIndexOf('/') + 1)];
        if (OriginalNameRegex().Match(path[folder.Length..]) is not { Success: true } match)
            return [];

        // Most gear has only one material for all women or men.
        return from race in new[] { match.Groups["race"].Value, "0201", "0101" }
            from slot in new[] { match.Groups["slot"].Value, string.Empty }.Distinct()
            from letter in "ab"
            select $"{folder}mt_c{race}{match.Groups["id"].Value}{slot}_{letter}.mtrl";
    }

    /// <inheritdoc cref="MaterialOffer.CreateFix"/>
    public (MaterialFix Fix, IReadOnlyDictionary<string, byte[]> Contents, IReadOnlyList<string> Missing) CreateFix(
        MissingMaterial missing, MaterialOffer offer)
        => offer.CreateFix(missing, _files.Look.Files, _files.Exists);

    /// <summary> Whether there is something for a name. Skin counts as well, since there always has to be some. </summary>
    private bool HasMaterial(Source source, string name)
        => SkinMaterialNameRegex().IsMatch(GamePathUtil.Normalize(name)) || (source.FindMaterial(name) is { } path && _files.HasContent(path));

    /// <summary>
    /// The game does not draw a part without a material, and mods use that to turn parts off. So the part is left out here as
    /// well, and something else can be picked for it.
    /// </summary>
    private void AddMissingMaterial(Source source, string name)
    {
        name = GamePathUtil.Normalize(name);
        var fileName = Path.GetFileName(name);
        if (fileName.Length == 0 || _missingMaterials.ContainsKey(fileName))
            return;

        var paths = name.StartsWith("chara/", StringComparison.OrdinalIgnoreCase)
            ? [name]
            : source.GetMaterialPaths(name).Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var similar = source.Model.Materials.Select(GamePathUtil.Normalize)
            .Where(other => !SkinMaterialNameRegex().IsMatch(other))
            .Select(source.FindMaterial).OfType<string>().Where(_files.HasContent).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(other => MaterialSearch.GetDifference(Path.GetFileName(other), fileName)).ToArray();
        _missingMaterials[fileName] = new MissingMaterial(fileName, source.Name, paths, similar);
    }

    [GeneratedRegex(@"^mt_c(?<race>\d{4})(?<id>[a-z]\d{4})(?<slot>_[a-z]{3})?_", RegexOptions.IgnoreCase)]
    private static partial Regex OriginalNameRegex();
}
