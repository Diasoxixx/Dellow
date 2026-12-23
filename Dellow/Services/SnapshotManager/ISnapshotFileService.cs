namespace Dellow.Services.SnapshotManager;

public interface ISnapshotFileService
{
    Task<string?> UpdateSnapshotAsync(ICharacter character, bool isLocalPlayer, Action<float>? progress = null);

    /// <summary> Waits until no snapshot is being saved and prevents it until disposed. Not for the main thread. </summary>
    IDisposable BlockChanges();

    void RenameSnapshot(string oldPath, string newName);

    Task<HistoryEntryDeletionResult> DeleteHistoryEntryAsync(string snapshotPath, HistoryEntryBase entry,
        bool deleteUniqueGlamourerFiles);

    void SaveSnapshotToDisk(string snapshotPath, SnapshotInfo info, GlamourerHistory glamourerHistory,
        CustomizeHistory customizeHistory);
}
