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

    /// <summary> The folder name of the snapshot in the working directory. </summary>
    public string SnapshotName { get; set; } = string.Empty;

    /// <summary> The timestamp of the chosen Glamourer entry, or null for the newest one. </summary>
    public string? LookTimestamp { get; set; }

    /// <summary> Where this one stood when the scene was saved, or null if that was not remembered. </summary>
    public ScenePlace? Place { get; set; }
}
