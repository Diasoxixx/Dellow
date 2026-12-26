using Dellow.Services.SnapshotManager;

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
        (SnapshotSortMode.ModifiedOldestFirst, FontAwesomeIcon.SortNumericUpAlt, "Modified (oldest first)"),
        (SnapshotSortMode.WornNewestFirst, FontAwesomeIcon.Tshirt, "Worn (latest first)"),
        (SnapshotSortMode.WornOldestFirst, FontAwesomeIcon.Hourglass, "Not worn for the longest time"),
        (SnapshotSortMode.SizeLargestFirst, FontAwesomeIcon.Hdd, "Size on your disk (largest first)")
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
                    _dellow.ModelViewerWindow.RenameKeptOutfits(Path.GetFileName(oldPath), newName);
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
        (status, paths) =>
        {
            if (status)
                ImportCharacters(paths.Where(File.Exists).ToArray());
        },
        // As many as wanted.
        0,
        _dellow.Configuration.WorkingDirectory
    );

    /// <summary> One after the other. Each says itself how it went. </summary>
    private void ImportCharacters(string[] files)
    {
        if (files.Length == 0)
            return;

        var known = Array.ConvertAll(_snapshotList, item => item.Value.FullName);
        _dellow.ExecuteTrackedTask(files.Length == 1 ? "Importing look" : $"Importing {files.Length} looks", async task =>
        {
            var added = new List<string>();
            foreach (var (index, file) in files.Index())
            {
                var path = Path.GetExtension(file).ToLowerInvariant() switch
                {
                    ".pcp" => _pcpManager.ImportPcp(file, Report),
                    ".mcdf" => _mcdfManager.ImportMcdf(file, Report),
                    _ => null
                };
                if (path != null)
                    added.Add(path);
                else if (Path.GetExtension(file).ToLowerInvariant() is not (".pcp" or ".mcdf"))
                    Notify.Error($"'{Path.GetFileName(file)}' is not a .mcdf or .pcp file.");

                void Report(float progress)
                    => task.Report((index + progress) / files.Length);
            }

            await TellAboutDoublesAsync(added, known).ConfigureAwait(false);
        });
    }

    /// <summary> The same file can be imported twice, or be of a look that was saved from the person already. </summary>
    private static async Task TellAboutDoublesAsync(IReadOnlyList<string> added, IEnumerable<string> known)
    {
        var doubles = await LookDoubles.FindSameAsync(added, known).ConfigureAwait(false);
        if (doubles.Count > 0)
            Notify.Info($"You had {(doubles.Count == 1 ? "this look" : "these looks")} already:\n{string.Join('\n', doubles.Select(look => $"'{Path.GetFileName(look.Path)}' is the same as '{Path.GetFileName(look.Same)}'."))}");
    }
}
