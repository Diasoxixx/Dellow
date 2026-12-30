using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

public static partial class PmpExportDependencyResolver
{
    /// <param name="leftOut"> What the chosen items show, but which belongs to the character, such as the skin. </param>
    public static HashSet<string> ExpandDependencies(
        IReadOnlySet<string> selectedPaths,
        IReadOnlyDictionary<string, string> fileMap,
        string filesDirectory,
        IEnumerable<string>? additionalGamePaths, out IReadOnlySet<string> leftOut)
    {
        leftOut = new HashSet<string>();
        var expandedPaths = new HashSet<string>(selectedPaths, StringComparer.OrdinalIgnoreCase);
        if (selectedPaths.Count == 0 || fileMap.Count == 0)
            return expandedPaths;

        var swaps = additionalGamePaths?.ToArray() ?? [];
        var graph = PmpFileDependencyGraph.Build(fileMap, filesDirectory, swaps);
        var expandedNormalized = graph.ExpandDependencies(selectedPaths, out leftOut);
        // Materials can also need files that are swapped with others of the game.
        foreach (var gamePath in fileMap.Keys.Concat(swaps))
            if (expandedNormalized.Contains(PmpFileDependencyGraph.NormalizeGamePath(gamePath)))
                expandedPaths.Add(gamePath);

        return expandedPaths;
    }

    /// <summary>
    /// Adds the settings that show or hide parts of the chosen models. Nothing says to which item these belong, and those for
    /// all items only have the name of the part.
    /// </summary>
    /// <param name="manipulations"> All changes of the snapshot. </param>
    /// <param name="base64Manipulations"> The exported changes. </param>
    /// <returns> The exported changes with the ones for the models. </returns>
    public static string AddModelParts(MetaDictionary manipulations, string base64Manipulations, IEnumerable<string> selectedPaths,
        IReadOnlyDictionary<string, string> fileMap, string filesDirectory)
    {
        if (manipulations.Shp.Count + manipulations.Atr.Count == 0)
            return base64Manipulations;

        var models = selectedPaths.Select(path => (Path: path, Slot: FindModel(path))).Where(model => model.Slot != null)
            .Select(model => (model.Slot!.Value.Slot, model.Slot.Value.Id, Names: ReadNames(model.Path))).ToArray();
        var result = PenumbraMetaCodec.TryParse(base64Manipulations, out var chosen) && chosen != null ? chosen : new MetaDictionary();
        foreach (var (id, entry) in manipulations.Shp)
            if (IsUsed(id.Slot, id.Id, id.Shape.ToString()))
                result.TryAdd(id, entry);
        foreach (var (id, entry) in manipulations.Atr)
            if (IsUsed(id.Slot, id.Id, id.Attribute.ToString()))
                result.TryAdd(id, entry);
        return result.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(result);

        // Unknown means all slots, and glasses use the models of head gear.
        bool IsUsed(HumanSlot slot, PrimaryId? id, string name)
            => models.Any(model => (slot == HumanSlot.Unknown || slot == model.Slot || (slot == HumanSlot.Glasses && model.Slot == HumanSlot.Head))
                                   && (id == null || id == model.Id) && model.Names.Contains(name));

        HashSet<string> ReadNames(string path)
        {
            try
            {
                if (!fileMap.TryGetValue(path, out var hash))
                    return [];

                var model = new MdlFile(File.ReadAllBytes(SnapshotBlobUtil.ResolveBlobPath(filesDirectory, hash, path)));
                return [.. model.Attributes, .. model.Shapes.Select(shape => shape.ShapeName)];
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"[PMP] The parts of '{path}' could not be read: {ex.Message}");
                return [];
            }
        }
    }

    private static (HumanSlot Slot, PrimaryId Id)? FindModel(string path)
    {
        path = PmpFileDependencyGraph.NormalizeGamePath(path);
        if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            return null;
        if (GearModel.Parse(path) is { IsWeapon: false } gear)
            return (gear.Slot.ToHumanSlot(), gear.Id);
        if (HumanModelRegex().Match(path) is not { Success: true } match)
            return null;

        return (match.Groups["part"].Value.ToLowerInvariant() switch
        {
            "hair" => HumanSlot.Hair,
            "face" => HumanSlot.Face,
            // Tails and the ears of Viera are in the same slot.
            _ => HumanSlot.Ear
        }, new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture)));
    }

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/(?<part>hair|face|tail|zear)/[a-z](?<id>\d{4})/model/", RegexOptions.IgnoreCase)]
    private static partial Regex HumanModelRegex();

    /// <summary> Gear and hair can have bones and physics of their own, which only the exported changes refer to. </summary>
    /// <param name="fileMap"> All files of the snapshot. </param>
    /// <param name="base64Manipulations"> The exported changes. </param>
    public static IEnumerable<string> FindSkeletonFiles(IEnumerable<string> fileMap, string base64Manipulations)
    {
        if (!PenumbraMetaCodec.TryParse(base64Manipulations, out var manipulations) || manipulations == null)
            return [];

        var folders = manipulations.Est.Select(change => GetSkeletonFolder(change.Key, change.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fileMap.Where(path => PmpFileDependencyGraph.NormalizeGamePath(path) is var normalized
                                     && folders.Contains(normalized[..(normalized.LastIndexOf('/') + 1)]));
    }

    /// <summary> Where the additional bones are that a setting asks for. </summary>
    internal static string GetSkeletonFolder(EstIdentifier identifier, EstEntry entry)
    {
        var part = identifier.Slot switch
        {
            EstType.Hair => $"hair/h{entry.Value:D4}",
            EstType.Face => $"face/f{entry.Value:D4}",
            EstType.Body => $"top/t{entry.Value:D4}",
            _ => $"met/m{entry.Value:D4}"
        };
        return $"chara/human/c{identifier.GenderRace.ToRaceCode()}/skeleton/{part}/";
    }

    /// <summary> The skeleton with the additional bones that a setting asks for, or null if it asks for none. </summary>
    internal static string? GetSkeletonPath(EstIdentifier identifier, EstEntry entry)
        => entry.Value == 0 ? null
            : GetSkeletonFolder(identifier, entry) is var folder
                ? $"{folder}skl_c{identifier.GenderRace.ToRaceCode()}{folder[^6..^1]}.sklb" : null;
}
