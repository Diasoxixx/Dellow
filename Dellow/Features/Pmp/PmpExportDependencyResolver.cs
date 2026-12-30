using Penumbra.GameData.Enums;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

public static class PmpExportDependencyResolver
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
