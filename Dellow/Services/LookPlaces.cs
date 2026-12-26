namespace Dellow.Services;

/// <summary> A kind of place where the own characters can wear a look of its own. </summary>
/// <param name="Id"> Is in the settings, so it may not change. </param>
/// <param name="Uses"> What the game calls the purpose of its zones, see TerritoryIntendedUse in FFXIVClientStructs. </param>
public sealed record LookPlaceKind(string Id, string Name, string Description, IReadOnlyList<uint> Uses);

/// <summary> One key of <see cref="Configuration.JobLooks"/>. </summary>
/// <param name="Character"> The name and the number of the world. </param>
/// <param name="Id"> The number of a job, or a place. </param>
public sealed record LookPlaceKey(string Text, string Character, string Id);

/// <summary> The keys of the places in <see cref="Configuration.JobLooks"/>. The ones of jobs are only numbers. </summary>
public static class LookPlaces
{
    private const string ZonePrefix = "zone";

    public static IReadOnlyList<LookPlaceKind> Kinds { get; } =
    [
        new("cities", "Cities", "All cities", [0]),
        new("inns", "Inns", "The rooms of all inns", [2]),
        new("houses", "Housing", "All residential areas, houses, apartments and rooms", [13, 14]),
        new("open-world", "Open world", "All zones between the cities", [1]),
        new("duties", "Duties", "Dungeons, trials, raids and deep dungeons", [3, 4, 7, 8, 10, 16, 17, 31, 33, 36, 57, 58])
    ];

    public static string GetZone(uint territory)
        => string.Create(CultureInfo.InvariantCulture, $"{ZonePrefix}{territory}");

    /// <summary> Returns the number of the zone, or null for a job or a kind of place. </summary>
    public static uint? ReadZone(string id)
        => id.StartsWith(ZonePrefix, StringComparison.Ordinal)
           && uint.TryParse(id.AsSpan(ZonePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var territory)
            ? territory
            : null;

    /// <summary> The jobs of a character come first, then the kinds of places and the zones. </summary>
    /// <param name="ownName"> This character comes before the others. </param>
    public static IReadOnlyList<LookPlaceKey> Sort(IEnumerable<string> keys, string? ownName)
        => keys.Select(key => key.LastIndexOf('/') is var end and >= 0 ? new LookPlaceKey(key, key[..end], key[(end + 1)..]) : new LookPlaceKey(key, string.Empty, key))
            .OrderByDescending(key => key.Character.Split('@')[0] == ownName).ThenBy(key => key.Character, StringComparer.CurrentCulture)
            .ThenBy(key => ReadZone(key.Id) != null ? 2 : Kinds.Any(kind => kind.Id == key.Id) ? 1 : 0)
            .ThenBy(key => ReadZone(key.Id) ?? (uint.TryParse(key.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var job) ? job : 0)).ToArray();

    /// <summary> What can have a look at a place, with the most exact one first. </summary>
    public static IReadOnlyList<string> GetIds(uint territory, uint? use)
        => territory == 0 ? [] : [GetZone(territory), .. Kinds.Where(kind => use is { } known && kind.Uses.Contains(known)).Select(kind => kind.Id)];
}
