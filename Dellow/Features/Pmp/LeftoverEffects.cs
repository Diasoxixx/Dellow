using System.Text.RegularExpressions;
using Dellow.Features.Pmp.ChangedItems;
using Penumbra.GameData.Enums;

namespace Dellow.Features.Pmp;

/// <summary>
/// Sync plugins remember the effects of gear for a while after it was taken off, so a look can have some of gear that nobody
/// wears. Penumbra lists every item with that number for such a file, which looks like a whole other outfit.
/// </summary>
public static partial class LeftoverEffects
{
    /// <summary> The effects of gear that is not worn, with what only they use. </summary>
    /// <param name="files"> All files of the look, as game path and hash. </param>
    /// <param name="filesDirectory"> Where the look keeps its files. </param>
    /// <param name="worn"> What the look wears. Nothing is left over if that is not known. </param>
    public static IReadOnlySet<string> Find(IReadOnlyDictionary<string, string> files, string? filesDirectory,
        IReadOnlyDictionary<EquipSlot, WornItem> worn)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (worn.Count == 0)
            return result;

        var known = worn.Where(item => item.Key is not (EquipSlot.MainHand or EquipSlot.OffHand))
            .Select(item => $"{(item.Key.IsAccessory() ? 'a' : 'e')}{item.Value.Id.Id:D4}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Items that are too new to be known can still have models here, and those are only there while they are worn.
        known.UnionWith(files.Keys.Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            .Select(path => GearFolderRegex().Match(PmpFileDependencyGraph.NormalizeGamePath(path))).Where(match => match.Success)
            .Select(match => match.Groups["gear"].Value));
        foreach (var path in files.Keys)
            if (GearFolderRegex().Match(PmpFileDependencyGraph.NormalizeGamePath(path)) is { Success: true } match
                && match.Groups["effect"].Success && !known.Contains(match.Groups["gear"].Value))
                result.Add(path);
        if (result.Count == 0)
            return result;

        var graph = PmpFileDependencyGraph.Build(files, filesDirectory);
        var used = graph.ExpandDependencies(result);
        var others = graph.ExpandDependencies(files.Keys.Where(path => !used.Contains(PmpFileDependencyGraph.NormalizeGamePath(path))));
        return files.Keys.Where(path => PmpFileDependencyGraph.NormalizeGamePath(path) is var normalized
                                        && used.Contains(normalized) && !others.Contains(normalized))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^chara/(?:equipment|accessory)/(?<gear>[ea]\d{4})/(?<effect>vfx/)?", RegexOptions.IgnoreCase)]
    private static partial Regex GearFolderRegex();
}
