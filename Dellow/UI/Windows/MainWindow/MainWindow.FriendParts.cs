using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> The buttons on the Friends page that make a mod out of single parts of a look. </summary>
public partial class MainWindow
{
    private PartsExport? _friendPartsExport;
    private ItemMove? _friendItemMove;

    private void DrawFriendPartButtons(SyncedLookEntry look, string? problem, Vector2 size)
    {
        using var id = ImRaii.PushId("FriendParts");
        _friendPartsExport ??= new PartsExport(_dellow, this);
        _friendPartsExport.Draw(UnnamedLook, look.Folder, () => ReadFriendLookForExport(look), null, problem, size, () => ExportFriendLook(look),
            _isUsingFriendLook);
        ImGui.SameLine();

        // Nothing is read before the click. Both ways to the files then use the same copy of the list.
        var path = new Lazy<Task<string>>(() => Task.Run(() => ReadFriendLookForExport(look)));
        _friendItemMove ??= new ItemMove(_dellow);
        const string moveText = "Move to another item...";
        _friendItemMove.Draw(UnnamedLook, look.Folder, async () => await SnapshotMixer.ReadLookAsync(await path.Value.ConfigureAwait(false)).ConfigureAwait(false),
            () =>
            {
                var (workingDirectory, modDirectory) = (_dellow.Configuration.WorkingDirectory, _dellow.IpcManager.PenumbraGetModDirectory());
                return async changed =>
                {
                    var folder = await path.Value.ConfigureAwait(false);
                    var (looks, shownLook) = await SnapshotModelReader.ReadLooksAsync(folder, null).ConfigureAwait(false);
                    return await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _snapshotChangedItemService, changed, looks, shownLook,
                        new BodyLibrary(folder, workingDirectory, modDirectory)).ConfigureAwait(false);
                };
            }, problem, size: size, saveProblem: "This look is not in your album, so it can get no new version. Save the piece as a mod, or add the look to your album first.",
            text: AlbumUi.GetButtonWidth(moveText, FontAwesomeIcon.ExchangeAlt) <= size.X ? moveText : "Move a piece...");
    }

    /// <summary> Lists where the files of a look are, without copying them. Not for the main thread. </summary>
    /// <returns> The look, which stays until the plugin closes, since an export can need it for a while. </returns>
    private string ReadFriendLookForExport(SyncedLookEntry entry)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        lock (_friendExportFolders)
            _friendExportFolders.Add(folder);
        var (look, files) = ReadFriendLook(entry);
        return _snapshotFileService.ReadUnsavedSyncedLook(look, files, folder);
    }
}
