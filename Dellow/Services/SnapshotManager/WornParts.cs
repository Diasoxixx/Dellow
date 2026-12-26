namespace Dellow.Services.SnapshotManager;

/// <summary> A look, or a part of it, that was put on a character. </summary>
/// <param name="Name"> The folder name of the look. </param>
/// <param name="Timestamp"> The version, or null for the newest one. </param>
public sealed record WornPart(string Name, string? Timestamp, SnapshotLoadComponents Components, SnapshotLookPart Part);

/// <summary> A part that is on a character now, with the folder of its look and the version that was asked for. </summary>
public sealed record LoadedPart(string Path, GlamourerHistoryEntry? Version, WornPart Part);

/// <summary> Turns what was put on one after the other into one row of a scene, and back. </summary>
public static class WornParts
{
    private const SnapshotLoadComponents OutfitComponents = SnapshotLoadComponents.Files | SnapshotLoadComponents.Glamourer;

    /// <returns> A row without the name of the character, or null if there is nothing that a scene can remember. </returns>
    public static GroupSceneEntry? Combine(IEnumerable<WornPart> parts)
    {
        WornPart? character = null, outfit = null;
        // Something like only a Customize+ profile has no place in a scene.
        foreach (var part in parts.Where(part => (part.Components & OutfitComponents) == OutfitComponents))
        {
            if (part.Part != SnapshotLookPart.Outfit)
                character = part;
            if (part.Part != SnapshotLookPart.Character)
                outfit = part;
        }

        if ((character ?? outfit) is not { } main)
            return null;

        var result = new GroupSceneEntry { SnapshotName = main.Name, LookTimestamp = main.Timestamp };
        if (character == null || outfit == null)
            return result with { Part = character == null ? SnapshotLookPart.Outfit : SnapshotLookPart.Character };

        return ReferenceEquals(character, outfit) || (character.Name == outfit.Name && character.Timestamp == outfit.Timestamp)
            ? result
            : result with { OutfitName = outfit.Name, OutfitTimestamp = outfit.Timestamp };
    }

    /// <summary> What has to be put on for a row, in this order. </summary>
    public static IReadOnlyList<WornPart> Split(GroupSceneEntry entry)
    {
        var main = new WornPart(entry.SnapshotName, entry.LookTimestamp,
            entry.Part == SnapshotLookPart.Outfit ? OutfitComponents : SnapshotLoadComponents.All, entry.Part);
        return entry.Part == SnapshotLookPart.All && entry.OutfitName is { Length: > 0 } outfit
            ? [main, new WornPart(outfit, entry.OutfitTimestamp, OutfitComponents, SnapshotLookPart.Outfit)]
            : [main];
    }
}
