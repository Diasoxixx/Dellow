namespace Dellow.Services.SnapshotManager;

public interface ISnapshotFileService
{
    Task<string?> UpdateSnapshotAsync(ICharacter character, bool isLocalPlayer, Action<float>? progress = null);

    /// <summary> Waits until no snapshot is being saved and prevents it until disposed. Not for the main thread. </summary>
    IDisposable BlockChanges();

    /// <summary> Shows its own errors. Returns whether the look has the new name now. </summary>
    bool RenameSnapshot(string oldPath, string newName);

    Task<HistoryEntryDeletionResult> DeleteHistoryEntryAsync(string snapshotPath, HistoryEntryBase entry,
        bool deleteUniqueGlamourerFiles);

    /// <summary> Reads the newest state of a look, changes it and saves it again. </summary>
    Task ChangeSnapshotAsync(string snapshotPath, Action<SnapshotInfo, GlamourerHistory, CustomizeHistory> change);

    void SaveSnapshotToDisk(string snapshotPath, SnapshotInfo info, GlamourerHistory glamourerHistory,
        CustomizeHistory customizeHistory);
}
