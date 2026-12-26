namespace Dellow.Services.SnapshotManager;

/// <summary> How a look is saved, and what came of it. </summary>
public sealed class LookSaveRequest
{
    /// <summary> Saves it as a look of its own with this name, or null to add a version to the look of the character. </summary>
    public string? NewName { get; init; }

    /// <summary> The files that a sync plugin did not have yet, or null if the look is complete. </summary>
    public MissingLookFiles? Missing { get; set; }
}

/// <param name="FileMapId"> Which state of the look they belong to. </param>
/// <param name="Files"> The hashes by their path in the game. </param>
public sealed record MissingLookFiles(string SnapshotPath, string FileMapId, IReadOnlyDictionary<string, string> Files);
