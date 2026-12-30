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

    private void DrawFriendPartButtons(SyncedLookEntry look, string? problem, float width, float height)
    {
        using var id = ImRaii.PushId("FriendParts");
        const string exportText = "Export...";
        const string moveText = "Move a piece...";
        // Each one gets the same room around its text.
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var texts = new[] { (exportText, FontAwesomeIcon.FileExport), (PartsExport.ButtonText, FontAwesomeIcon.BoxOpen), (moveText, FontAwesomeIcon.ExchangeAlt) };
        var widths = Array.ConvertAll(texts, text => AlbumUi.GetButtonWidth(text.Item1, text.Item2));
        var extra = (width - spacing * 2f - widths.Sum()) / widths.Length;
        if (AlbumUi.Button(exportText, texts[0].Item2,
                problem ?? "Make a mod for Penumbra, a .pcp or a .mcdf of this look, and choose what is in it. Nothing is copied to your album.",
                new Vector2(widths[0] + extra, height), disabled: problem != null))
            OpenExport();
        ImGui.SameLine();
        _friendPartsExport ??= new PartsExport(_dellow, this);
        _friendPartsExport.Draw(UnnamedLook, look.Folder, () => ReadFriendLookForExport(look), null, problem, new Vector2(widths[1] + extra, height), OpenExport,
            _isUsingFriendLook);
        ImGui.SameLine();

        // Nothing is read before the click. Both ways to the files then use the same copy of the list.
        var path = new Lazy<Task<string>>(() => Task.Run(() => ReadFriendLookForExport(look)));
        _friendItemMove ??= new ItemMove(_dellow);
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
            }, problem, size: new Vector2(widths[2] + extra, height), saveProblem: "This look is not in your album, so it can get no new version. Save the piece as a mod, or add the look to your album first.",
            text: moveText);
        return;

        void OpenExport()
        {
            if (GetChangedCopy(look) != null)
                OpenFriendCopy(look, AlbumPage.Export);
            else
                ExportFriendLook(look);
        }
    }

    /// <summary> Lists where the files of a look are, without copying them, or gives the copy that was changed. Not for the main thread. </summary>
    /// <returns> The look, which stays until the plugin closes, since an export can need it for a while. </returns>
    private string ReadFriendLookForExport(SyncedLookEntry entry)
    {
        if (GetChangedCopy(entry) is { } copy && Directory.Exists(copy.Path))
            return copy.Path;

        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        lock (_friendExportFolders)
            _friendExportFolders.Add(folder);
        var (look, files) = ReadFriendLook(entry);
        return _snapshotFileService.ReadUnsavedSyncedLook(look, files, folder);
    }
}
