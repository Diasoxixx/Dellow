using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.Services.LookTools;

/// <summary> The two dyes of a piece, or 0 for none. </summary>
public sealed record DyePair(byte First, byte Second)
{
    public byte this[int channel]
        => channel == 0 ? First : Second;
}

/// <summary> The dyes of a whole outfit, to use them on other looks. </summary>
public sealed class ColorSet
{
    public const string DefaultName = "Colors";

    public string Name { get; set; } = string.Empty;

    /// <summary> Only the pieces that were worn. </summary>
    public Dictionary<EquipSlot, DyePair> Dyes
    {
        get;
        set => field = value ?? [];
    } = [];

    [JsonIgnore]
    public string ShownName
        => string.IsNullOrWhiteSpace(Name) ? DefaultName : Name;

    /// <summary> All dyes that are in it, from top to bottom. </summary>
    [JsonIgnore]
    public IEnumerable<byte> Colors
        => LookDyer.Slots.Where(Dyes.ContainsKey).SelectMany(slot => new[] { Dyes[slot].First, Dyes[slot].Second }).Where(dye => dye != 0).Distinct();

    /// <summary>
    /// Pieces with advanced dyes are left out, since these belong to a single mod and cover the dyes of the game.
    /// Returns null if nothing is dyed.
    /// </summary>
    public static ColorSet? Create(string name, JObject design, IEnumerable<EquipSlot> worn)
    {
        var result = new ColorSet
        {
            Name = name,
            Dyes = worn.Where(slot => !LookDyer.HasAdvancedDyes(design, slot))
                .ToDictionary(slot => slot, slot => new DyePair(LookDyer.GetDye(design, slot, 0), LookDyer.GetDye(design, slot, 1)))
        };
        return result.Colors.Any() ? result : null;
    }

    /// <summary> What has to change on a look. Pieces that the set does not know keep their colors. </summary>
    public IReadOnlyList<DyeChoice> GetChoices(JObject design, IEnumerable<EquipSlot> worn)
    {
        var result = new List<DyeChoice>();
        foreach (var slot in worn)
        {
            if (!Dyes.TryGetValue(slot, out var dyes))
                continue;

            var isCovered = LookDyer.HasAdvancedDyes(design, slot);
            for (var channel = 0; channel < LookDyer.ChannelCount; ++channel)
                if (isCovered || LookDyer.GetDye(design, slot, channel) != dyes[channel])
                    result.Add(new DyeChoice(slot, channel, dyes[channel]));
        }

        return result;
    }

    public bool HasSameDyes(ColorSet other)
        => Dyes.Count == other.Dyes.Count && Dyes.All(dye => other.Dyes.TryGetValue(dye.Key, out var pair) && pair == dye.Value);
}
