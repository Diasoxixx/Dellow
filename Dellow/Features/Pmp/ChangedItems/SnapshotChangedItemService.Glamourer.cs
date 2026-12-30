using Glamourer.Api.Enums;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.Features.Pmp.ChangedItems;

public sealed partial class SnapshotChangedItemService
{
    /// <summary> What characters of the game wear below everything else. </summary>
    private static readonly PrimaryId SmallclothesId = new(9903);

    public async Task<IReadOnlySet<string>> GetEquippedItemKeysAsync(string? glamourerBase64)
    {
        var result = (await FindEquippedItemsAsync(glamourerBase64)).Select(item => item.Item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var smallclothes = (await GetWornGearAsync(glamourerBase64)).Items.Where(item => item.Value.Id == SmallclothesId).ToArray();
        if (smallclothes.Length == 0)
            return result;

        // They are no items, but mods can change how they hide each other.
        var identifier = await _gameDataProvider.GetIdentifierAsync();
        foreach (var (slot, item) in smallclothes)
            result.UnionWith(identifier.Identify(item.Id, default(SecondaryId), item.Variant, slot).Select(known => known.Name));
        return result;
    }

    public async Task<IReadOnlyDictionary<EquipSlot, WornItem>> GetWornItemsAsync(string? glamourerBase64)
    {
        var result = new Dictionary<EquipSlot, WornItem>();
        foreach (var (slot, item) in await FindEquippedItemsAsync(glamourerBase64))
            result.TryAdd(slot, item);
        return result;
    }

    public async Task<WornGear> GetWornGearAsync(string? glamourerBase64)
    {
        var items = new Dictionary<EquipSlot, WornItem>(await GetWornItemsAsync(glamourerBase64));
        var stored = new Dictionary<EquipSlot, ulong>();
        if (!string.IsNullOrWhiteSpace(glamourerBase64) && GlamourerDesignUtil.TryDecodeDesignJson(glamourerBase64, out var design) && design != null)
            foreach (var (slot, itemId) in GlamourerEquipmentParser.ExtractEquippedItems(design))
                stored.TryAdd(slot, itemId);

        var unknown = new HashSet<EquipSlot>();
        foreach (var slot in EquipSlotExtensions.EqdpSlots.Append(EquipSlot.MainHand).Append(EquipSlot.OffHand).Where(slot => !items.ContainsKey(slot)))
            if (!stored.TryGetValue(slot, out var itemId))
                unknown.Add(slot);
            else if (IsSmallclothes(slot, itemId))
                items.Add(slot, new WornItem(SmallclothesId, (Variant)1, "Smallclothes"));
            else if (!IsNothing(itemId))
                unknown.Add(slot);
            else if (slot is not (EquipSlot.MainHand or EquipSlot.OffHand))
                items.Add(slot, new WornItem(default, default, "Nothing"));

        return new WornGear(items, unknown);
    }

    /// <summary> Glamourer has numbers for empty slots right below the largest one, a few hundred for each kind of them. </summary>
    private static bool IsNothing(ulong itemId)
        => itemId is 0 or (> uint.MaxValue - 1024 and <= uint.MaxValue);

    private static bool IsSmallclothes(EquipSlot slot, ulong itemId)
        => slot.IsEquipment() && itemId == uint.MaxValue - 256 - (uint)slot;

    private async Task<List<(EquipSlot Slot, WornItem Item)>> FindEquippedItemsAsync(string? glamourerBase64)
    {
        var result = new List<(EquipSlot Slot, WornItem Item)>();
        if (string.IsNullOrWhiteSpace(glamourerBase64))
            return result;

        if (!GlamourerDesignUtil.TryDecodeDesignJson(glamourerBase64, out var design) || design == null)
            return result;

        var equipped = GlamourerEquipmentParser.ExtractEquippedItems(design);
        var glassesId = GlamourerEquipmentParser.ExtractGlasses(design);
        if (equipped.Count == 0 && glassesId == null)
            return result;

        var itemData = await _gameDataProvider.GetItemDataAsync();
        var identifier = await _gameDataProvider.GetIdentifierAsync();
        foreach (var (slot, itemId) in equipped)
        {
            if (itemId == 0)
                continue;

            // Models without an item have their numbers in here instead.
            if (new CustomItemId(itemId) is { IsCustom: true, IsBonusItem: false } custom)
                AddCustom(slot, EquipItem.FromId(custom), variant
                    => identifier.Identify(custom.Split.Model, custom.Split.WeaponType, variant,
                        slot == EquipSlot.LFinger ? EquipSlot.RFinger : slot));
            else if (itemId <= uint.MaxValue && itemData.TryGetValue(new ItemId((uint)itemId), slot, out var equipItem))
                Add(slot, equipItem, equipItem.Name);
        }

        if (glassesId is { IsCustom: true })
        {
            var (model, variant, slot) = glassesId.Value.SplitBonus;
            if (model.Id > 0)
                AddCustom(WornItem.GlassesSlot, EquipItem.FromBonusIds(BonusItemId.Invalid, 0, model, variant, slot), other
                    => identifier.Identify(model, other, slot));
        }
        else if (glassesId != null && itemData.TryGetBonus(glassesId.Value.BonusItem, out var glasses) && glasses.PrimaryId.Id > 0)
        {
            Add(WornItem.GlassesSlot, glasses, glasses.Name);
        }

        return result;

        // The files are listed under the names of real items with the same model, so this has to use one of these names too.
        void AddCustom(EquipSlot slot, EquipItem item, Func<Variant, IEnumerable<EquipItem>> identify)
            => Add(slot, item, FindName(identify(item.Variant)) ?? FindName(identify(Variant.None)) ?? item.Name);

        void Add(EquipSlot slot, EquipItem item, string name)
            => result.Add((slot, new WornItem(item.PrimaryId, item.Variant, name, item.SecondaryId)));

        static string? FindName(IEnumerable<EquipItem> items)
            => items.Select(item => item.Name).Order(StringComparer.Ordinal).FirstOrDefault();
    }
}

internal static class GlamourerEquipmentParser
{
    private static readonly Dictionary<string, EquipSlot> SlotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MainHand"] = EquipSlot.MainHand,
        ["Mainhand"] = EquipSlot.MainHand,
        ["MainWeapon"] = EquipSlot.MainHand,
        ["Primary"] = EquipSlot.MainHand,
        ["Weapon"] = EquipSlot.MainHand,
        ["OffHand"] = EquipSlot.OffHand,
        ["Offhand"] = EquipSlot.OffHand,
        ["Secondary"] = EquipSlot.OffHand,
        ["Shield"] = EquipSlot.OffHand,
        ["Head"] = EquipSlot.Head,
        ["Body"] = EquipSlot.Body,
        ["Hands"] = EquipSlot.Hands,
        ["Legs"] = EquipSlot.Legs,
        ["Feet"] = EquipSlot.Feet,
        ["Ears"] = EquipSlot.Ears,
        ["Earring"] = EquipSlot.Ears,
        ["Neck"] = EquipSlot.Neck,
        ["Necklace"] = EquipSlot.Neck,
        ["Wrists"] = EquipSlot.Wrists,
        ["Bracelets"] = EquipSlot.Wrists,
        ["RFinger"] = EquipSlot.RFinger,
        ["RightFinger"] = EquipSlot.RFinger,
        ["RightRing"] = EquipSlot.RFinger,
        ["RingR"] = EquipSlot.RFinger,
        ["LFinger"] = EquipSlot.LFinger,
        ["LeftFinger"] = EquipSlot.LFinger,
        ["LeftRing"] = EquipSlot.LFinger,
        ["RingL"] = EquipSlot.LFinger,
    };

    private static readonly string[] ItemIdKeys =
    [
        "ItemId",
        "ItemID",
        "Item",
        "Id",
    ];

    public static HashSet<(EquipSlot Slot, ulong ItemId)> ExtractEquippedItems(JObject design)
    {
        var results = new HashSet<(EquipSlot Slot, ulong ItemId)>();
        WalkToken(design, results);
        return results;
    }

    /// <summary> The glasses are not a normal piece of gear, so they are stored in another place. </summary>
    public static CustomItemId? ExtractGlasses(JObject design)
        => (design["Bonus"] as JObject)?["Glasses"] is JObject glasses && glasses["BonusId"] is { } token
                                                                       && TryReadId(token, out var id) && id != 0
            ? new CustomItemId(id)
            : null;

    private static void WalkToken(JToken token, HashSet<(EquipSlot Slot, ulong ItemId)> results)
    {
        if (token is JObject obj)
        {
            TryExtractSlotItemFromObject(obj, results);
            foreach (var prop in obj.Properties())
            {
                if (TryGetSlot(prop.Name, out var slot) && TryGetItemId(prop.Value, out var itemId))
                    results.Add((slot, itemId));

                WalkToken(prop.Value, results);
            }
        }
        else if (token is JArray array)
        {
            foreach (var child in array)
                WalkToken(child, results);
        }
    }

    private static void TryExtractSlotItemFromObject(JObject obj, HashSet<(EquipSlot Slot, ulong ItemId)> results)
    {
        var slotToken = obj["Slot"] ?? obj["slot"] ?? obj["EquipSlot"] ?? obj["EquipType"];
        if (slotToken == null)
            return;

        if (!TryParseSlotToken(slotToken, out var slot))
            return;

        if (TryGetItemId(obj, out var itemId))
            results.Add((slot, itemId));
    }

    private static bool TryParseSlotToken(JToken token, out EquipSlot slot)
    {
        slot = EquipSlot.Unknown;
        if (token.Type == JTokenType.Integer)
        {
            var value = token.Value<int>();
            if (value is >= 0 and <= byte.MaxValue)
                return TryMapApiSlot((byte)value, out slot);
            return false;
        }

        if (token.Type == JTokenType.String)
            return TryGetSlot(token.Value<string>() ?? string.Empty, out slot);

        return false;
    }

    private static bool TryGetSlot(string name, out EquipSlot slot)
    {
        if (SlotNames.TryGetValue(name, out slot))
            return slot != EquipSlot.Unknown;

        if (byte.TryParse(name, out var numeric))
            return TryMapApiSlot(numeric, out slot);

        slot = EquipSlot.Unknown;
        return false;
    }

    private static bool TryMapApiSlot(byte apiSlot, out EquipSlot slot)
    {
        slot = (ApiEquipSlot)apiSlot switch
        {
            ApiEquipSlot.MainHand => EquipSlot.MainHand,
            ApiEquipSlot.OffHand => EquipSlot.OffHand,
            ApiEquipSlot.Head => EquipSlot.Head,
            ApiEquipSlot.Body => EquipSlot.Body,
            ApiEquipSlot.Hands => EquipSlot.Hands,
            ApiEquipSlot.Legs => EquipSlot.Legs,
            ApiEquipSlot.Feet => EquipSlot.Feet,
            ApiEquipSlot.Ears => EquipSlot.Ears,
            ApiEquipSlot.Neck => EquipSlot.Neck,
            ApiEquipSlot.Wrists => EquipSlot.Wrists,
            ApiEquipSlot.RFinger => EquipSlot.RFinger,
            ApiEquipSlot.LFinger => EquipSlot.LFinger,
            _ => EquipSlot.Unknown,
        };

        return slot != EquipSlot.Unknown;
    }

    private static bool TryReadId(JToken token, out ulong itemId)
        => ulong.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out itemId);

    private static bool TryGetItemId(JToken token, out ulong itemId)
    {
        itemId = 0;
        if (token is JValue value)
        {
            if (value.Type == JTokenType.Integer)
            {
                return TryReadId(value, out itemId);
            }

            if (value.Type == JTokenType.String)
            {
                var text = value.ToString();
                if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out itemId))
                    return true;
            }

            return false;
        }

        if (token is JObject obj)
        {
            foreach (var key in ItemIdKeys)
            {
                if (obj.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var idToken)
                    && idToken != null)
                {
                    if (idToken.Type == JTokenType.Integer)
                    {
                        return TryReadId(idToken, out itemId);
                    }

                    if (idToken.Type == JTokenType.String)
                    {
                        var text = idToken.ToString();
                        if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out itemId))
                            return true;
                    }
                }
            }

            return false;
        }

        if (token is JArray array)
        {
            if (array.Count > 0 && array[0].Type == JTokenType.Integer)
            {
                return TryReadId(array[0], out itemId);
            }
        }

        return false;
    }

    private static bool TryGetItemId(JObject obj, out ulong itemId)
        => TryGetItemId((JToken)obj, out itemId);
}
