using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary> The settings that decide which models of a character are shown at all. Without one of them, feet or hands can be gone. </summary>
public static class GearSettings
{
    /// <summary> What a piece hides in the unmodded game. Null is for the case that this cannot be read. </summary>
    public static Func<PrimaryId, EqpEntry?> ReadFromGame()
        => ReadFrom(GameRaceData.FromGame());

    public static Func<PrimaryId, EqpEntry?> ReadFrom(GameRaceData game)
        => id =>
        {
            try
            {
                return game.GetEqp(id);
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"The settings of e{id.Id:D4} could not be read: {ex.Message}");
                return null;
            }
        };

    /// <summary> Which races have their own model for a piece in the unmodded game. Most have none, so that is the answer if this cannot be read. </summary>
    public static Func<EqdpIdentifier, EqdpEntryInternal> ReadModelsFromGame()
    {
        var game = GameRaceData.FromGame();
        return identifier =>
        {
            try
            {
                return game.GetEqdp(identifier);
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"The models of e{identifier.SetId.Id:D4} could not be read: {ex.Message}");
                return default;
            }
        };
    }

    /// <summary>
    /// What the game reads to know what a piece hides. A suit that covers the legs also takes the place of the trousers, so its
    /// own settings for legs decide whether feet are shown, and trousers that cover the feet do the same for shoes.
    /// </summary>
    /// <param name="changes"> What the mods of the look change. </param>
    /// <param name="getGameEntry"> What a piece hides without mods, or null if that is not known. Then it may cover everything. </param>
    public static IEnumerable<EqpIdentifier> FindUsed(PrimaryId id, EquipSlot slot, MetaDictionary changes, Func<PrimaryId, EqpEntry?> getGameEntry)
    {
        yield return new EqpIdentifier(id, slot);
        (EquipSlot Slot, EqpEntry Shown)[] covered = slot switch
        {
            EquipSlot.Body => [(EquipSlot.Head, EqpEntry.BodyShowHead), (EquipSlot.Hands, EqpEntry.BodyShowHand), (EquipSlot.Legs, EqpEntry.BodyShowLeg)],
            EquipSlot.Legs => [(EquipSlot.Feet, EqpEntry.LegsShowFoot)],
            _ => []
        };
        if (covered.Length == 0)
            yield break;

        var entry = changes.TryGetValue(new EqpIdentifier(id, slot), out var changed) ? changed.ToEntry(slot) : getGameEntry(id);
        foreach (var (other, shown) in covered)
            if (entry?.HasFlag(shown) != true)
                foreach (var used in FindUsed(id, other, changes, getGameEntry))
                    yield return used;
    }

    /// <summary>
    /// Mods say which races have a model of their own, mostly for all races and all pieces of the mod. A look only has the models
    /// that it shows. The game shows nothing at all if one is not there, but another one that fits if it does not look for it.
    /// The same goes for settings that ask for a skeleton.
    /// </summary>
    /// <param name="exists"> Whether there is a file for a game path, in the export or in the game. </param>
    /// <returns> How many settings were removed. </returns>
    public static int RemoveMissingModels(MetaDictionary changes, Func<string, bool> exists)
    {
        var missing = changes.Eqdp.Where(change => change.Value.Model
                                                   && !exists(GamePaths.Mdl.Gear(change.Key.SetId, change.Key.GenderRace, change.Key.Slot)))
            .Select(change => change.Key).ToArray();
        foreach (var change in missing)
            changes.Remove(change);

        // The game uses its own additional bones without the setting, and has none at all if the skeleton is not there.
        var skeletons = changes.Est.Where(change => PmpExportDependencyResolver.GetSkeletonPath(change.Key, change.Value) is { } path && !exists(path))
            .Select(change => change.Key).ToArray();
        foreach (var change in skeletons)
            changes.Remove(change);
        return missing.Length + skeletons.Length;
    }
}
