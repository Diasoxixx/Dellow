using Dellow.Features.Mods;
using Dellow.Features.Pmp;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.Services.LookCards;

/// <summary> Finds out what to write on the card of a look. </summary>
internal static class LookCardReader
{
    // The model of The Emperor's New clothes, which nobody can see.
    private const ushort InvisibleGear = 279;
    private const ushort InvisibleAccessory = 53;

    private static readonly (EquipSlot Slot, string Name, string? Switch)[] Slots =
    [
        (EquipSlot.Head, "Head", "Hat"),
        (WornItem.GlassesSlot, "Glasses", null),
        (EquipSlot.Body, "Body", null),
        (EquipSlot.Hands, "Hands", null),
        (EquipSlot.Legs, "Legs", null),
        (EquipSlot.Feet, "Feet", null),
        (EquipSlot.Ears, "Ears", null),
        (EquipSlot.Neck, "Neck", null),
        (EquipSlot.Wrists, "Wrists", null),
        (EquipSlot.RFinger, "Ring", null),
        (EquipSlot.LFinger, "Ring", null),
        (EquipSlot.MainHand, "Weapon", "Weapon"),
        (EquipSlot.OffHand, "Off hand", "Weapon")
    ];

    /// <summary> Where a slot is on the character, from top to bottom. </summary>
    public static int GetOrder(string slotName)
        => Array.FindIndex(Slots, slot => slot.Name == slotName);

    /// <summary> What can be seen of the gear, from top to bottom. </summary>
    /// <param name="design"> The look as Glamourer has it. </param>
    /// <param name="findDye"> Gets a dye by its number, or null for one that does not exist. </param>
    public static IReadOnlyList<LookCardPiece> GetPieces(JObject design, IReadOnlyDictionary<EquipSlot, WornItem> worn,
        Func<uint, LookCardDye?> findDye)
    {
        var equipment = design["Equipment"] as JObject;
        var result = new List<LookCardPiece>();
        foreach (var (slot, name, visibility) in Slots)
        {
            if (!worn.TryGetValue(slot, out var item) || IsInvisible(slot, item)
                || (visibility != null && equipment?[visibility]?["Show"]?.Value<bool>() == false))
                continue;

            var dyes = new[] { "Stain", "Stain2" }.Select(key => equipment?[slot.ToString()]?[key]?.Value<uint>() ?? 0)
                .Where(id => id != 0).Select(findDye).OfType<LookCardDye>().ToArray();
            var piece = new LookCardPiece(name, item.Name, dyes);
            // Many weapons for two hands have the same item in both, and rings are often worn as a pair.
            if (!result.Any(other => other.Name == piece.Name && other.Dyes.SequenceEqual(piece.Dyes)))
                result.Add(piece);
        }

        return result;
    }

    /// <summary> Every mod once, with the ones that have the most of the look first. </summary>
    public static IReadOnlyList<LookCardMod> GetMods(ModSearchResult mods)
        => mods.Pieces.SelectMany(piece => piece.Mods)
            .GroupBy(mod => (Name: mod.Mod.Name.Trim(), Creator: mod.Mod.Author.Trim()))
            .Where(group => group.Key.Name.Length > 0)
            .OrderBy(group => group.All(mod => mod.IsOnlyShared))
            .ThenByDescending(group => group.Sum(mod => mod.FileCount))
            .ThenBy(group => group.Key.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new LookCardMod(group.Key.Name, group.Key.Creator)).ToArray();

    private static bool IsInvisible(EquipSlot slot, WornItem item)
        => item.Id.Id == 0 || string.IsNullOrWhiteSpace(item.Name) || (slot.IsEquipment() && item.Id.Id == InvisibleGear)
           || (slot.IsAccessory() && item.Id.Id == InvisibleAccessory);
}
