using Dellow.Services.SnapshotManager;

namespace Dellow.Models;

/// <summary> A saved group: which snapshot goes on which character. </summary>
public sealed class GroupScene
{
    public string Name { get; set; } = string.Empty;
    public List<GroupSceneEntry> Entries { get; set; } = new();
}

public sealed record GroupSceneEntry
{
    /// <summary> The preferred character. If it is empty or not there, anyone without a look gets this one. </summary>
    public string CharacterName { get; set; } = string.Empty;

    /// <summary> The folder name of the snapshot in the working directory, or an outfit in the way that jobs have it. </summary>
    public string SnapshotName { get; set; } = string.Empty;

    /// <summary> The timestamp of the chosen Glamourer entry, or null for the newest one. </summary>
    public string? LookTimestamp { get; set; }

    /// <summary> What of the look is put on. The rest stays as the character has it. </summary>
    public SnapshotLookPart Part { get; set; }

    /// <summary> Another look that the outfit is taken from, or null. Only used together with a whole look. </summary>
    public string? OutfitName { get; set; }

    /// <summary> The version of the other look, or null for the newest one. </summary>
    public string? OutfitTimestamp { get; set; }

    /// <summary> Every look that is needed for this one. </summary>
    [Newtonsoft.Json.JsonIgnore]
    public IEnumerable<string> LookNames
        => Part == SnapshotLookPart.All && OutfitName is { Length: > 0 } outfit ? [SnapshotName, outfit] : [SnapshotName];

    public void Rename(string oldName, string newName)
    {
        if (string.Equals(SnapshotName, oldName, StringComparison.OrdinalIgnoreCase))
            SnapshotName = newName;
        if (string.Equals(OutfitName, oldName, StringComparison.OrdinalIgnoreCase))
            OutfitName = newName;
    }

    /// <summary> Where this one stood when the scene was saved, or null if that was not remembered. </summary>
    public ScenePlace? Place { get; set; }
}
