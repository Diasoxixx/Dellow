using Newtonsoft.Json.Linq;

namespace Dellow.Services.SyncedLooks;

/// <summary> Reads out of a Glamourer design what makes a look, without what changes while the same clothes are worn. </summary>
internal static class SyncedLookDesign
{
    // Job changes and fights change these all the time.
    private static readonly string[] PassingEquipment = ["MainHand", "OffHand", "Weapon", "Visor"];
    // The keys of advanced dyes start with what they belong to. 01 is the character.
    private static readonly string[] WeaponMaterials = ["02", "03"];

    /// <summary> A text that is the same for the same look, or the design as it is if it cannot be read. </summary>
    public static string GetLasting(string glamourer)
    {
        if (!GlamourerDesignUtil.TryDecodeDesignJson(glamourer, out var design) || design == null)
            return glamourer;

        design.Remove("FileVersion");
        if (design["Equipment"] is JObject equipment)
            foreach (var name in PassingEquipment)
                equipment.Remove(name);
        (design["Customize"] as JObject)?.Remove("Wetness");
        if (design["Materials"] is JObject materials)
            foreach (var material in materials.Properties().ToArray())
                if (WeaponMaterials.Any(start => material.Name.StartsWith(start, StringComparison.Ordinal)))
                    material.Remove();
        return design.ToString(Formatting.None);
    }
}
