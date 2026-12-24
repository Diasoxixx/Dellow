using System.Text.RegularExpressions;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary> A piece of gear, an accessory or a weapon, as the game names its files. </summary>
/// <param name="Id"> The number of the model. </param>
/// <param name="Slot"> Where it is worn, or unknown for weapons. </param>
/// <param name="Body"> The second number of weapons, otherwise zero. </param>
public readonly partial record struct GearModel(PrimaryId Id, EquipSlot Slot, SecondaryId Body = default)
{
    public bool IsWeapon
        => Slot == EquipSlot.Unknown;

    /// <summary> The item that a model, material or texture is named after. </summary>
    public static GearModel? Parse(string gamePath)
    {
        var weapon = WeaponFileRegex().Match(gamePath);
        if (weapon.Success)
            return new GearModel(new PrimaryId(ParseNumber(weapon, "id")), EquipSlot.Unknown, new SecondaryId(ParseNumber(weapon, "body")));

        var match = GearFileRegex().Match(gamePath);
        return match.Success && Names.SuffixToEquipSlot.TryGetValue(match.Groups["slot"].Value.ToLowerInvariant(), out var slot)
            ? new GearModel(new PrimaryId(ParseNumber(match, "id")), slot)
            : null;
    }

    /// <summary> The item that a change of parts and materials belongs to, or null for monsters and the like. </summary>
    public static GearModel? From(ImcIdentifier identifier)
        => identifier.ObjectType switch
        {
            ObjectType.Equipment or ObjectType.Accessory => new GearModel(identifier.PrimaryId, identifier.EquipSlot),
            ObjectType.Weapon => new GearModel(identifier.PrimaryId, EquipSlot.Unknown, identifier.SecondaryId),
            _ => null
        };

    public ImcIdentifier ToImc(Variant variant)
        => IsWeapon
            ? new ImcIdentifier(Id, variant, ObjectType.Weapon, Body, EquipSlot.Unknown, BodySlot.Body)
            : new ImcIdentifier(Slot, Id, variant);

    /// <summary> The second weapon of a pair has its own model, but the game hides its parts together with those of the first. </summary>
    public GearModel GetPartOwner()
        => IsWeapon && ItemData.AdaptOffhandImc(Id, out var owner) ? this with { Id = owner } : this;

    /// <summary> Finds the item that the character wore with this model. </summary>
    public WornItem? FindWorn(IReadOnlyDictionary<EquipSlot, WornItem> worn)
    {
        var gear = this;
        EquipSlot[] slots = IsWeapon ? [EquipSlot.MainHand, EquipSlot.OffHand]
            : Slot == EquipSlot.Head ? [Slot, WornItem.GlassesSlot]
            : [Slot];
        return Find(item => item == gear) ?? Find(item => item.GetPartOwner() == gear);

        WornItem? Find(Func<GearModel, bool> isMatch)
        {
            foreach (var slot in slots)
                if (worn.TryGetValue(slot, out var item) && isMatch(new GearModel(item.Id, gear.Slot, item.Body)))
                    return item;
            return null;
        }
    }

    public string GetName(IReadOnlyDictionary<EquipSlot, WornItem> worn)
        => $"{(IsGlasses(worn) ? "Glasses" : GetSlotName())} - {FindWorn(worn)?.Name ?? GetFileName()}";

    private bool IsGlasses(IReadOnlyDictionary<EquipSlot, WornItem> worn)
        => Slot == EquipSlot.Head && worn.TryGetValue(WornItem.GlassesSlot, out var glasses) && glasses.Id == Id
           && (!worn.TryGetValue(EquipSlot.Head, out var hat) || hat.Id != Id);

    private string GetSlotName()
        => Slot switch
        {
            EquipSlot.Unknown => "Weapon",
            EquipSlot.RFinger => "Right Ring",
            EquipSlot.LFinger => "Left Ring",
            _ => Slot.ToString()
        };

    private string GetFileName()
        => IsWeapon ? $"w{Id.Id:D4}b{Body.Id:D4}" : $"{(Slot.IsAccessory() ? 'a' : 'e')}{Id.Id:D4}";

    private static ushort ParseNumber(Match match, string group)
        => ushort.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(
        @"^chara/(equipment/e|accessory/a)(?<id>\d{4})/(model|material|texture)/(.*/)?[^/]*c\d{4}[ea]\k<id>_(?<slot>[a-z]{3})[_.][^/]*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GearFileRegex();

    [GeneratedRegex(@"^chara/weapon/w(?<id>\d{4})/obj/body/b(?<body>\d{4})/(model|material|texture)/", RegexOptions.IgnoreCase)]
    private static partial Regex WeaponFileRegex();
}
