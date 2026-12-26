using Dellow.Services.SyncedLooks;

namespace Dellow.Services.SnapshotManager;

public interface ISnapshotFileService
{
    /// <param name="request"> Also gets to know what is missing. </param>
    Task<string?> UpdateSnapshotAsync(ICharacter character, bool isLocalPlayer, Action<float>? progress = null, LookSaveRequest? request = null);

    /// <summary> Adds files that a sync plugin has downloaded after a look was saved. </summary>
    /// <returns> What is still missing, or null if the look was changed or deleted in the meantime. </returns>
    Task<MissingLookFiles?> AddMissingFilesAsync(MissingLookFiles missing);

    /// <summary>
    /// Prepares the current look of a character to be shown, without saving it. The folder only gets the list of its files.
    /// Returns the path of the look, which works like a saved one with <see cref="UnsavedLookFiles"/>.
    /// </summary>
    Task<string?> ReadUnsavedLookAsync(ICharacter character, bool isLocalPlayer, string parentFolder);

    /// <summary> Saves a look that a synced player wore before, with copies of the files that are still there. </summary>
    /// <param name="files"> The files that are there, by the hash that the look has for them. </param>
    /// <param name="unlistedPath"> A folder outside of the album for a look that is only worn, or null to add it to the album. </param>
    Task<string?> SaveSyncedLookAsync(SyncedLook look, IReadOnlyDictionary<string, SyncedFile> files, Action<float>? progress = null,
        string? ownName = null, string? unlistedPath = null);

    /// <summary> Like <see cref="ReadUnsavedLookAsync"/>, for a look that a synced player wore before. </summary>
    string ReadUnsavedSyncedLook(SyncedLook look, IReadOnlyDictionary<string, SyncedFile> files, string parentFolder);

    /// <summary> Waits until no snapshot is being saved and prevents it until disposed. Not for the main thread. </summary>
    IDisposable BlockChanges();

    /// <summary> Shows its own errors. Returns whether the look has the new name now. </summary>
    bool RenameSnapshot(string oldPath, string newName);

    /// <summary> Makes a copy with all versions and files next to a look, and returns its path. </summary>
    Task<string> CopySnapshotAsync(string snapshotPath, string newName, Action<float>? progress = null);

    Task<HistoryEntryDeletionResult> DeleteHistoryEntryAsync(string snapshotPath, HistoryEntryBase entry,
        bool deleteUniqueGlamourerFiles);

    /// <summary> Deletes the files that no version of a look needs anymore. Those that someone is wearing stay. </summary>
    Task<HistoryEntryDeletionResult> DeleteUnusedFilesAsync(string snapshotPath);

    /// <summary> Reads the newest state of a look, changes it and saves it again. </summary>
    Task ChangeSnapshotAsync(string snapshotPath, Action<SnapshotInfo, GlamourerHistory, CustomizeHistory> change);

    void SaveSnapshotToDisk(string snapshotPath, SnapshotInfo info, GlamourerHistory glamourerHistory,
        CustomizeHistory customizeHistory);
}
