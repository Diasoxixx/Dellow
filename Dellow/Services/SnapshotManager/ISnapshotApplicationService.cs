namespace Dellow.Services.SnapshotManager;

public interface ISnapshotApplicationService
{
    /// <summary>
    /// Reads the snapshot in the background, applies it on the main thread and waits until the game shows the
    /// character again. Can be called from any thread.
    /// </summary>
    Task<bool> LoadSnapshotAsync(ICharacter characterApplyTo, int objIdx, string path,
        GlamourerHistoryEntry? glamourerOverride = null, CustomizeHistoryEntry? customizeOverride = null,
        SnapshotLoadComponents loadComponents = SnapshotLoadComponents.All,
        SnapshotLookPart part = SnapshotLookPart.All, bool notifySuccess = true);

    /// <summary>
    /// Puts the current outfit of one actor onto another one, without saving it. Can be called from any thread.
    /// </summary>
    Task<bool> CopyOutfitAsync(ICharacter source, string sourceName, ICharacter target, string targetName);

    /// <summary>
    /// Changes the own Glamourer look of the user to the gear or the customizations of a design, also outside of GPose.
    /// It is not a look that Dellow takes back later. Can be called from any thread.
    /// </summary>
    /// <param name="snapshotPath"> The snapshot of the look. </param>
    /// <param name="entry"> The version of it to use. </param>
    Task<bool> ApplyDesignToSelfAsync(string snapshotPath, GlamourerHistoryEntry entry, SnapshotLookPart part);

    /// <summary> Adds a profile to Customize+ and turns it on for the own character. Can be called from any thread. </summary>
    Task<bool> AddCustomizePlusProfileToSelfAsync(CustomizeHistoryEntry entry, string lookName);
}
