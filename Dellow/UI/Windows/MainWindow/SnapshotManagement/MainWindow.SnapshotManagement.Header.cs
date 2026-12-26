namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private static readonly (SnapshotSortMode Mode, FontAwesomeIcon Icon, string Label)[] SnapshotSortModes =
    [
        (SnapshotSortMode.NameAscending, FontAwesomeIcon.SortAlphaDown, "Name (A to Z)"),
        (SnapshotSortMode.NameDescending, FontAwesomeIcon.SortAlphaUpAlt, "Name (Z to A)"),
        (SnapshotSortMode.DateNewestFirst, FontAwesomeIcon.SortAmountDown, "Created (newest first)"),
        (SnapshotSortMode.DateOldestFirst, FontAwesomeIcon.SortAmountUpAlt, "Created (oldest first)"),
        (SnapshotSortMode.ModifiedNewestFirst, FontAwesomeIcon.SortNumericDown, "Modified (newest first)"),
        (SnapshotSortMode.ModifiedOldestFirst, FontAwesomeIcon.SortNumericUpAlt, "Modified (oldest first)")
    ];

    private void HandleSnapshotRename()
    {
        var newName = _tempSnapshotName.Trim();
        if (_selectedSnapshot == null || newName == _selectedSnapshot.Name || newName.Length == 0)
        {
            _isRenamingSnapshot = false;
            return;
        }

        // Only other capital letters are still the same name.
        if (!string.Equals(newName, _selectedSnapshot.Name, StringComparison.OrdinalIgnoreCase)
            && GetNewSnapshotNameProblem(newName) is { } problem)
        {
            // Still open, so that the name does not have to be typed again.
            Notify.Error(problem);
            return;
        }

        _isRenamingSnapshot = false;
        var oldPath = _selectedSnapshot.FullName;

        _dellow.ExecuteTrackedTask("Renaming look", async _ =>
        {
            var isRenamed = await Task.Run(() => _snapshotFileService.RenameSnapshot(oldPath, newName));
            _dellow.QueueAction(() =>
            {
                var newPath = Path.Combine(Path.GetDirectoryName(oldPath)!, newName);
                if (_selectedSnapshot == null)
                    _pathToSelect = isRenamed ? newPath : oldPath;
                if (isRenamed)
                {
                    _activeSnapshotManager.OnSnapshotMoved(oldPath, newPath);
                    RenameWornLooks(oldPath, newPath);
                    RenameJobLooks(Path.GetFileName(oldPath), newName);
                    _dellow.GroupSceneService.OnSnapshotRenamed(Path.GetFileName(oldPath), newName);
                    _dellow.SceneWindow.OnSnapshotRenamed(Path.GetFileName(oldPath), newName);
                    if (IsFavorite(Path.GetFileName(oldPath)))
                    {
                        SetFavorite(Path.GetFileName(oldPath), false);
                        SetFavorite(newName, true);
                    }
                }

                _dellow.InvokeSnapshotsUpdated();
            });
        });

        // Nothing may read the files of the look while its folder is renamed.
        ClearSnapshotSelection();
    }

    private void OpenImportDialog()
        => _dellow.FileDialogManager.OpenFileDialog(
        "Import MCDF/PCP",
        "Character Packages{.mcdf,.pcp},MCDF{.mcdf},PCP{.pcp}",
        (status, path) =>
        {
            if (!status || !path.Any())
                return;
            var selected = path[0];
            if (!File.Exists(selected))
                return;

            var ext = Path.GetExtension(selected).ToLowerInvariant();
            if (ext == ".pcp")
                _dellow.ExecuteTrackedTask("Importing PCP", task =>
                {
                    _pcpManager.ImportPcp(selected, task.Report);
                    return Task.CompletedTask;
                });
            else if (ext == ".mcdf")
                _dellow.ExecuteTrackedTask("Importing MCDF", task =>
                {
                    _mcdfManager.ImportMcdf(selected, task.Report);
                    return Task.CompletedTask;
                });
            else
                Notify.Error("Unsupported file type. Please select a .mcdf or .pcp file.");
        },
        1,
        _dellow.Configuration.WorkingDirectory
    );
}
