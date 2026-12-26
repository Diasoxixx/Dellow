namespace Dellow.Services.SnapshotManager;

/// <summary> Gives the looks of a scene to other characters of it, for a surprise. </summary>
public static class SceneShuffle
{
    /// <summary> Everyone gets what someone else would wear. Who it is for and where they stand stays the same. </summary>
    public static IReadOnlyList<GroupSceneEntry> MixLooks(IReadOnlyList<GroupSceneEntry> entries, Random random)
        => Mix(entries, _ => true, (entry, other) => other with { CharacterName = entry.CharacterName, Place = entry.Place }, random);

    /// <summary> Everyone keeps their character, and gets the outfit of someone else. </summary>
    public static IReadOnlyList<GroupSceneEntry> MixOutfits(IReadOnlyList<GroupSceneEntry> entries, Random random)
        => Mix(entries, HasOutfit, (entry, other) =>
        {
            var (name, timestamp) = GetOutfit(other);
            return entry.Part == SnapshotLookPart.Outfit
                ? entry with { SnapshotName = name, LookTimestamp = timestamp }
                : entry with { OutfitName = name, OutfitTimestamp = timestamp };
        }, random);

    /// <summary> Someone who only gets a character keeps the clothes that they wear already. </summary>
    public static bool HasOutfit(GroupSceneEntry entry)
        => entry.Part != SnapshotLookPart.Character;

    private static (string Name, string? Timestamp) GetOutfit(GroupSceneEntry entry)
        => entry.Part == SnapshotLookPart.All && entry.OutfitName is { Length: > 0 } outfit
            ? (outfit, entry.OutfitTimestamp)
            : (entry.SnapshotName, entry.LookTimestamp);

    private static GroupSceneEntry[] Mix(IReadOnlyList<GroupSceneEntry> entries, Func<GroupSceneEntry, bool> takesPart,
        Func<GroupSceneEntry, GroupSceneEntry, GroupSceneEntry> combine, Random random)
    {
        var result = entries.ToArray();
        var order = Enumerable.Range(0, result.Length).Where(i => takesPart(result[i])).ToArray();
        random.Shuffle(order);
        // Everyone takes from the next one in a circle, so that nobody gets their own.
        foreach (var (position, index) in order.Index())
            result[index] = combine(entries[index], entries[order[(position + 1) % order.Length]]);
        return result;
    }
}
