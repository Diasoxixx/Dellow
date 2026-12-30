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

        var folders = manipulations.Est.Select(change => (change.Key.GenderRace.ToRaceCode(), GetFolder(change.Key.Slot, change.Value.Value)))
            .Select(item => $"chara/human/c{item.Item1}/skeleton/{item.Item2}/").ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fileMap.Where(path => PmpFileDependencyGraph.NormalizeGamePath(path) is var normalized
                                     && folders.Contains(normalized[..(normalized.LastIndexOf('/') + 1)]));

        static string GetFolder(EstType type, ushort id)
            => type switch
            {
                EstType.Hair => $"hair/h{id:D4}",
                EstType.Face => $"face/f{id:D4}",
                EstType.Body => $"top/t{id:D4}",
                _ => $"met/m{id:D4}"
            };
    }
}
