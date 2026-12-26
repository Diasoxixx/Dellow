namespace Dellow.Services.SnapshotManager;

public interface IActiveSnapshotManager
{
    bool HasActiveSnapshots { get; }

    /// <summary> Set when the plugin closes. A look that is put on after that would stay on the character. </summary>
    bool IsClosing { get; set; }
    /// <summary> Puts everything on again that was lost because Penumbra or Glamourer was loaded again. Has to be called often. </summary>
    void RestoreAfterReload();
    void AddSnapshot(ActiveSnapshot snapshot);
    ActiveSnapshot? GetSnapshotForCharacter(ICharacter character);
    void RemoveAllSnapshotsForCharacter(ICharacter character);
    void RevertAllSnapshots(bool notify = true);
    void RevertAllSnapshotsOnGposeExit();
    void RevertSnapshotForCharacter(ICharacter character);
    bool IsActorLockedByDellow(ICharacter character);
    bool IsActorGlamourerLocked(ICharacter character);
    void LockActorGlamourer(ICharacter character);
    void UnlockActorGlamourer(ICharacter character);

    /// <summary> The files that characters are wearing. Can be called from any thread. </summary>
    IReadOnlyCollection<string> GetFilesInUse();

    /// <summary> Lets characters that wear the look use the files in its new folder. Only for the main thread. </summary>
    void OnSnapshotMoved(string oldPath, string newPath);

    void OnGPoseEntered();
    void OnGPoseExited();
}
