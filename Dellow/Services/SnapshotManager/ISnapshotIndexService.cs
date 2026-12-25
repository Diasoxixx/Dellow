namespace Dellow.Services.SnapshotManager;

public interface ISnapshotIndexService
{
    void RefreshSnapshotIndex();
    string? FindSnapshotPathForActor(ICharacter character);

    /// <param name="worldId"> The home world, or null if it is not known. </param>
    /// <param name="worldName"> The name of the home world, for snapshots that do not have its number. </param>
    string? FindSnapshotPath(string actorName, int? worldId, string? worldName);
}