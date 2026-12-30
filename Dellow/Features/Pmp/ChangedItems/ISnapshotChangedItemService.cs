using Penumbra.GameData.Enums;

namespace Dellow.Features.Pmp.ChangedItems;

public interface ISnapshotChangedItemService
{
    Task<SnapshotChangedItemSet> BuildChangedItemsAsync(IEnumerable<string> gamePaths, string? base64Manipulations,
        IReadOnlyDictionary<string, string>? resolvedFileMap = null, string? filesDirectory = null);

    Task<string> FilterManipulationsAsync(string base64Manipulations, IReadOnlySet<string> selectedItemKeys);

    Task<IReadOnlySet<string>> GetEquippedItemKeysAsync(string? glamourerBase64);

    Task<IReadOnlyDictionary<EquipSlot, WornItem>> GetWornItemsAsync(string? glamourerBase64);

    /// <summary> What is worn in all slots, for everything that must not forget bare skin or items without a name. </summary>
    Task<WornGear> GetWornGearAsync(string? glamourerBase64);

    /// <summary> The names of the emotes that use each animation. Animations of no known emote are left out. </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetEmoteNamesAsync(IEnumerable<string> gamePaths);

    Task<GlamourerCustomizationFilter?> GetCustomizationFilterAsync(string? glamourerBase64);

    Task<IReadOnlySet<string>> GetCustomizationKeysFromManipulationsAsync(string? base64Manipulations,
        GlamourerCustomizationFilter? customizationFilter = null);

    SnapshotChangedItemSet FilterToItemKeys(SnapshotChangedItemSet items, IReadOnlySet<string> allowedKeys,
        GlamourerCustomizationFilter? customizationFilter,
        IReadOnlySet<string>? customizationOverrides, IReadOnlyDictionary<EquipSlot, WornItem>? worn = null);
}
