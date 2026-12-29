using Dellow.Features.Pmp.ChangedItems;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary>
/// A look has the settings of all mods that were on when it was saved, often for hundreds of items that it does not wear. In a
/// mod of its own, they do nothing for the look, but Penumbra lists all these items, and other mods for them can break.
/// </summary>
public static class UnusedChanges
{
    /// <summary> Everything that has to do with what is worn, or with the character. </summary>
    /// <param name="changes"> All changes of the look. </param>
    /// <param name="gamePaths"> All files that are exported. </param>
    /// <param name="worn"> What the look wears. Everything stays if that is not known. </param>
    /// <param name="character"> What the character looks like, if that is known. </param>
    public static MetaDictionary RemoveFrom(MetaDictionary changes, IEnumerable<string> gamePaths,
        IReadOnlyDictionary<EquipSlot, WornItem> worn, GlamourerCustomizationFilter? character)
    {
        if (worn.Count == 0)
            return changes;

        var exported = gamePaths.Select(PmpFileDependencyGraph.NormalizeGamePath).Select(GearModel.Parse).OfType<GearModel>()
            .SelectMany(gear => new[] { gear, gear.GetPartOwner() }).ToHashSet();
        var ids = exported.Where(gear => !gear.IsWeapon).Select(gear => gear.Id)
            .Concat(worn.Where(item => item.Key is not (EquipSlot.MainHand or EquipSlot.OffHand)).Select(item => item.Value.Id)).ToHashSet();
        var result = changes.Clone();
        foreach (var change in changes.Imc.Keys.Where(change => GearModel.From(change) is { } gear && !IsUsed(gear)))
            result.Remove(change);
        foreach (var change in changes.Eqp.Keys.Where(change => !IsUsed(new GearModel(change.SetId, change.Slot))))
            result.Remove(change);
        foreach (var change in changes.Eqdp.Keys.Where(change => !IsUsed(new GearModel(change.SetId, change.Slot))))
            result.Remove(change);
        foreach (var change in changes.Gmp.Keys.Where(change => !IsUsed(new GearModel(change.SetId, EquipSlot.Head))))
            result.Remove(change);
        foreach (var change in changes.Est.Keys.Where(change => !IsUsedSkeleton(change)))
            result.Remove(change);
        // Those without a number count for all items.
        foreach (var change in changes.Shp.Keys.Where(change => change.Id is { } id && !IsUsedId(id)))
            result.Remove(change);
        foreach (var change in changes.Atr.Keys.Where(change => change.Id is { } id && !IsUsedId(id)))
            result.Remove(change);
        return result;

        // The body without gear has the number zero, and is only there if nothing is worn.
        bool IsUsed(GearModel gear)
            => (gear.Id.Id == 0 && !worn.ContainsKey(gear.Slot)) || exported.Contains(gear) || exported.Contains(gear.GetPartOwner()) || gear.FindWorn(worn) != null;

        bool IsUsedId(PrimaryId id)
            => id.Id == 0 || ids.Contains(id);

        bool IsUsedSkeleton(EstIdentifier change)
            => change.Slot switch
            {
                EstType.Head => IsUsed(new GearModel(change.SetId, EquipSlot.Head)),
                EstType.Body => IsUsed(new GearModel(change.SetId, EquipSlot.Body)),
                EstType.Hair => character is not { } known || known.Hair.Value == change.SetId.Id,
                _ => true
            };
    }
}
