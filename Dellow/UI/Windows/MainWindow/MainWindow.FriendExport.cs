using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> The Export page can show the look of a friend that is not in the album. </summary>
public partial class MainWindow
{
    /// <param name="Previous"> The look of the album that was chosen before, which comes back afterwards. </param>
    private sealed record FriendExport(Snapshot? Previous);

    // Null while the Export page shows a look of the album.
    private FriendExport? _friendExport;
    // Only have lists of files. An export can still need them after another look was opened, so they stay until the plugin closes.
    private readonly List<string> _friendExportFolders = [];

    internal const string UnnamedLook = "Look";

    /// <summary> What exported files are called at first. Mods can be shared, so they do not get the name of a person who is not in the album. </summary>
    internal static string GetExportName(Snapshot look)
        => UnsavedLookFiles.Contains(look.FullName) ? UnnamedLook : look.Name;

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
            var previous = SelectedSnapshot;
            // Then the list on the page notices every choice, also the one that was chosen before.
            ClearSnapshotSelection();
            _friendExport = new FriendExport(previous);
            _selectedSnapshot = new Snapshot(path);
            BeginLoadHistoryForSelectedSnapshot();
            _page = AlbumPage.Export;
        });

    /// <summary> The other pages change looks, so they only work with the ones of the album. </summary>
    private void LeaveFriendExport()
    {
        if (_friendExport is not { } export)
            return;

        ClearSnapshotSelection();
        if (export.Previous is { } previous)
            _snapshotCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == previous.FullName));
    }

    private void DrawFriendExportNote()
    {
        if (_friendExport == null)
            return;

        AlbumUi.DrawMessage("This look of a friend is not in your album. Nothing is copied, except into the files that you export.");
        if (AlbumUi.Button("Back to Friends", FontAwesomeIcon.ArrowLeft))
            _page = AlbumPage.Friends;
    }
}
