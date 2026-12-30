using System.Text.RegularExpressions;
using Dellow.Features.Pmp.ChangedItems;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary>
/// Sync plugins remember the effects of gear for a while after it was taken off, so a look can have some of gear that nobody
/// wears. Penumbra lists every item with that number for such a file, which looks like a whole other outfit.
/// </summary>
/// <param name="worn"> What the look wears. Nothing is left over if that is not known. </param>
/// <param name="changes"> What the mods of the look change. </param>
/// <param name="readGameFile"> Reads a file of the game. </param>
/// <param name="unknown"> Slots with something in them that nobody can name, such as an item of a newer version of the game. </param>
public sealed partial class LeftoverEffects(IReadOnlyDictionary<EquipSlot, WornItem> worn, MetaDictionary changes, Func<string, byte[]?> readGameFile,
    IReadOnlySet<EquipSlot>? unknown = null)
{
    /// <param name="manipulations"> What the mods of the look change, in the format of Penumbra. </param>
    /// <param name="unknown"> The slots with something in them that nobody can name. </param>
    public static LeftoverEffects FromGame(IReadOnlyDictionary<EquipSlot, WornItem> worn, string? manipulations, IReadOnlySet<EquipSlot>? unknown = null)
        => new(worn, PenumbraMetaCodec.TryParse(manipulations ?? string.Empty, out var changes) && changes != null ? changes : new MetaDictionary(),
            path => Svc.Data.FileExists(path) ? Svc.Data.GetFile(path)?.Data : null, unknown);

    /// <summary> The effects of gear that is not worn, with what only they use. </summary>
    /// <param name="files"> All files of the look, as game path and hash. </param>
    /// <param name="filesDirectory"> Where the look keeps its files. </param>
    public IReadOnlySet<string> Find(IReadOnlyDictionary<string, string> files, string? filesDirectory)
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
        // An effect can be all that a look has of such an item, because its model is the one of the game.
        var models = files.Keys.Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)).Select(GearModel.Parse).OfType<GearModel>()
            .Select(gear => gear.Slot).ToHashSet();
        var nameless = (unknown ?? new HashSet<EquipSlot>()).Where(slot => slot is not (EquipSlot.MainHand or EquipSlot.OffHand) && !models.Contains(slot))
            .Select(slot => slot.IsAccessory()).ToHashSet();
        foreach (var path in files.Keys)
            if (GearFolderRegex().Match(PmpFileDependencyGraph.NormalizeGamePath(path)) is { Success: true } match
                && match.Groups["effect"].Success && !known.Contains(match.Groups["gear"].Value)
                && !nameless.Contains(match.Groups["gear"].Value[0] is 'a' or 'A'))
                result.Add(path);
        // Of a set, one piece can have an effect that the pieces that are worn do not have.
        result.UnionWith(files.Keys.Where(path => FindUsers(path) is { Count: 0 }
            && !nameless.Contains(EffectRegex().Match(PmpFileDependencyGraph.NormalizeGamePath(path)).Groups["kind"].Value is "a" or "A")));
        if (result.Count == 0)
            return result;

        var graph = PmpFileDependencyGraph.Build(files, filesDirectory);
        var used = graph.ExpandDependencies(result);
        var others = graph.ExpandDependencies(files.Keys.Where(path => !used.Contains(PmpFileDependencyGraph.NormalizeGamePath(path))));
        return files.Keys.Where(path => PmpFileDependencyGraph.NormalizeGamePath(path) is var normalized
                                        && used.Contains(normalized) && !others.Contains(normalized))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> Effects are listed for all pieces of a set. This only leaves them at the ones that show them. </summary>
    public void Assign(SnapshotChangedItemSet items)
    {
        foreach (var path in items.GamePathsByItemKey.Values.SelectMany(paths => paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
        {
            if (FindUsers(path) is not { Count: > 0 } users)
                continue;

            var names = users.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // An effect must not get lost because its item has another name in the list.
            if (!names.Any(name => items.GamePathsByItemKey.GetValueOrDefault(name)?.Contains(path) == true))
                continue;

            foreach (var (name, paths) in items.GamePathsByItemKey)
                if (!names.Contains(name))
                    paths.Remove(path);
        }
    }

    /// <summary> The worn pieces that show an effect. Its path only says which set it is for. </summary>
    /// <returns> Null if that is not known, for example because it is no effect of gear. </returns>
    public IReadOnlyList<WornItem>? FindUsers(string gamePath)
    {
        if (EffectRegex().Match(PmpFileDependencyGraph.NormalizeGamePath(gamePath)) is not { Success: true } match
            || !ushort.TryParse(match.Groups["id"].Value, out var id) || !ushort.TryParse(match.Groups["effect"].Value, out var effect))
            return null;

        var isAccessory = match.Groups["kind"].Value.Equals("a", StringComparison.OrdinalIgnoreCase);
        var result = new List<WornItem>();
        var isWorn = false;
        foreach (var (slot, item) in worn)
        {
            if (slot is EquipSlot.MainHand or EquipSlot.OffHand || slot.IsAccessory() != isAccessory || item.Id.Id != id)
                continue;

            if (ReadSettings(slot == WornItem.GlassesSlot ? EquipSlot.Head : slot, item) is not { } settings)
                return null;

            isWorn = true;
            if (settings.VfxId == effect)
                result.Add(item);
        }

        return isWorn ? result : null;
    }

    private ImcEntry? ReadSettings(EquipSlot slot, WornItem item)
    {
        var identifier = new GearModel(item.Id, slot).ToImc(item.Variant);
        if (changes.TryGetValue(identifier, out ImcEntry changed))
            return changed;
        if (readGameFile(identifier.GamePathString()) is not { } file)
            return null;

        var entry = ImcFile.GetEntry(file, slot, item.Variant, out var exists);
        return exists ? entry : null;
    }

    [GeneratedRegex(@"^chara/(?:equipment|accessory)/(?<gear>[ea]\d{4})/(?<effect>vfx/)?", RegexOptions.IgnoreCase)]
    private static partial Regex GearFolderRegex();

    [GeneratedRegex(@"^chara/(?:equipment|accessory)/(?<kind>[ea])(?<id>\d{4})/vfx/eff/v[ea](?<effect>\d{4})\.avfx$", RegexOptions.IgnoreCase)]
    private static partial Regex EffectRegex();
}
