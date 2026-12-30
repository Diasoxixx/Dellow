using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> The pages can show the look of a friend that is not in the album. </summary>
public partial class MainWindow
{
    /// <param name="Previous"> The look of the album that was chosen before, which comes back afterwards. </param>
    /// <param name="Copy"> What all pages work with, or null if the files are only listed, which is enough for an export. </param>
    private sealed record FriendExport(Snapshot? Previous, FriendCopy? Copy = null);

    // Null while the pages show a look of the album.
    private FriendExport? _friendExport;
    // Only have lists of files. An export can still need them after another look was opened, so they stay until the plugin closes.
    private readonly List<string> _friendExportFolders = [];

    internal const string UnnamedLook = "Look";

    /// <summary> What exported files are called at first. Mods can be shared, so they do not get the name of a person who is not in the album. </summary>
    internal static string GetExportName(Snapshot look)
        => UnsavedLookFiles.HidesName(look.FullName) ? UnnamedLook : look.Name;

    private void ExportFriendLook(SyncedLookEntry entry)
        => ReadUnsavedFriendLook(entry, "open the look of {0} for an export", (path, folder) =>
        {
            if (path == null)
            {
                DeleteUnsavedLook(folder);
                return;
            }

            lock (_friendExportFolders)
                _friendExportFolders.Add(folder);
            var previous = SelectedAlbumLook;
            // Then the list on the page notices every choice, also the one that was chosen before.
            ClearSnapshotSelection();
            _friendExport = new FriendExport(previous);
            _selectedSnapshot = new Snapshot(path);
            BeginLoadHistoryForSelectedSnapshot();
            _page = AlbumPage.Export;
        });

    /// <summary> Goes back to the look of the album when the page that is open does not show the one of a friend. </summary>
    private void LeaveFriendExport()
    {
        if (_friendExport is not { } export || KeepsFriendLook(export))
            return;

        if (export.Copy is { } copy)
            copy.IsChanged |= _glamourerHistory.Entries.Count > 1;
        ClearSnapshotSelection();
        _lookPage = LookPage.Overview;
        if (export.Previous is { } previous)
            _snapshotCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == previous.FullName));
    }

    private void DrawFriendExportNote()
    {
        if (_friendExport is not { Copy: null })
            return;

        AlbumUi.DrawMessage("This look of a friend is not in your album. Nothing is copied, except into the files that you export.");
        if (AlbumUi.Button("Back to Friends", FontAwesomeIcon.ArrowLeft))
            _page = AlbumPage.Friends;
    }
}
