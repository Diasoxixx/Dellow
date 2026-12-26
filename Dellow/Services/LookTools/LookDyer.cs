using Dellow.Features.Pmp;
using Lumina.Excel.Sheets;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.Services.LookTools;

/// <summary> A dye of the game. </summary>
/// <param name="Shade"> Similar colors have the same number. </param>
public sealed record GameDye(byte Id, string Name, Vector3 Color, int Shade)
{
    /// <summary> All dyes in the order of the game. </summary>
    public static IReadOnlyList<GameDye> ReadAll()
        => Svc.Data.GetExcelSheet<Stain>().Where(stain => stain.RowId is > 0 and <= byte.MaxValue && stain.Name.ExtractText().Length > 0)
            .OrderBy(stain => stain.Shade).ThenBy(stain => stain.SubOrder)
            .Select(stain => new GameDye((byte)stain.RowId, stain.Name.ExtractText(),
                new Vector3((stain.Color >> 16) & 0xFF, (stain.Color >> 8) & 0xFF, stain.Color & 0xFF) / 255f, stain.Shade)).ToArray();
}

/// <summary> Another dye for a piece of a look. </summary>
/// <param name="Channel"> Pieces have up to two of them, from 0. </param>
/// <param name="Dye"> The number of the dye, or 0 for none. </param>
public sealed record DyeChoice(EquipSlot Slot, int Channel, byte Dye);

/// <summary> Changes the dyes in a Glamourer look. </summary>
public static class LookDyer
{
    public const int ChannelCount = 2;

    private static readonly string[] Keys = ["Stain", "Stain2"];

    /// <summary> Everything that can be dyed, from top to bottom. </summary>
    public static readonly IReadOnlyList<EquipSlot> Slots =
    [
        EquipSlot.Head, EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet, EquipSlot.Ears, EquipSlot.Neck, EquipSlot.Wrists,
        EquipSlot.RFinger, EquipSlot.LFinger, EquipSlot.MainHand, EquipSlot.OffHand
    ];

    /// <summary> The slots with something that can be dyed. </summary>
    internal static EquipSlot[] GetWornSlots(IReadOnlyDictionary<EquipSlot, WornItem> items)
        => Slots.Where(slot => items.TryGetValue(slot, out var item) && item.Id.Id != 0).ToArray();

    public static byte GetDye(JObject design, EquipSlot slot, int channel)
        => (design["Equipment"] as JObject)?[slot.ToString()]?[Keys[channel]] is JValue { Type: JTokenType.Integer } value
           && value.Value<long>() is var number and >= 0 and <= byte.MaxValue
            ? (byte)number
            : (byte)0;

    /// <summary> Whether single colors of a piece were chosen in Glamourer. They cover the dyes of the game. </summary>
    public static bool HasAdvancedDyes(JObject design, EquipSlot slot)
        => design["Materials"] is JObject materials && materials.Properties().Any(property => IsFor(property.Name, slot));

    /// <summary>
    /// Returns a copy with other dyes. Advanced dyes of these pieces are taken off, since the new ones could not be seen below them.
    /// </summary>
    public static JObject Apply(JObject design, IReadOnlyList<DyeChoice> dyes)
    {
        var result = (JObject)design.DeepClone();
        foreach (var (slot, channel, dye) in dyes)
        {
            if ((result["Equipment"] as JObject)?[slot.ToString()] is not JObject item)
                continue;

            item[Keys[channel]] = dye;
            item["ApplyStain"] = true;
            if (result["Materials"] is JObject materials)
                foreach (var property in materials.Properties().Where(property => IsFor(property.Name, slot)).ToArray())
                    property.Remove();
        }

        return result;
    }

    /// <summary> The first two numbers of a key say which part of the character it is for. </summary>
    private static bool IsFor(string key, EquipSlot slot)
        => uint.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number) && number >> 16 == slot switch
        {
            EquipSlot.MainHand => 0x200u,
            EquipSlot.OffHand => 0x300u,
            _ => 0x100u | slot.ToIndex()
        };
}
