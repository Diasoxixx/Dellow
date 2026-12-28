using ECommons.ExcelServices;
using Dellow.Services.SnapshotManager;
using Luna;
using Dellow.Common;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void OnSnapshotsChanged()
    {
        RefreshSnapshotsInBackground();
    }

    private void OnSnapshotSelectionChanged(
        IFileSystemData<Snapshot>? oldSelection,
        IFileSystemData<Snapshot>? newSelection
    )
    {
        var newSnapshot = newSelection?.Value;
        if (_selectedSnapshot == newSnapshot)
            return;

        // Another look was chosen on the Export page.
        _friendExport = null;

        // Saving again gives the same look other dates.
        if (_selectedSnapshot?.FullName != newSnapshot?.FullName)
        {
            _isRenamingSnapshot = false;
            _lookPage = LookPage.Overview;
            _versionFilter = string.Empty;
        }

        var isSameLook = _selectedSnapshot != null && _selectedSnapshot.FullName == newSnapshot?.FullName;
        _selectedSnapshot = newSnapshot;
        BeginLoadHistoryForSelectedSnapshot(isSameLook);
    }

    private void LoadSnapshots()
        => LoadSnapshots(EnumerateSnapshots() ?? []);

    private void RefreshSnapshotsInBackground()
    {
        var refreshVersion = ++_snapshotRefreshVersion;
        _dellow.ExecuteBackgroundTask(() =>
        {
            var snapshots = EnumerateSnapshots();
            _dellow.QueueAction(() =>
            {
                // The looks are most likely still there if the folder could not be read for a moment.
                if (refreshVersion != _snapshotRefreshVersion || snapshots == null)
                    return;

                var loadVersion = _historyLoadVersion;
                LoadSnapshots(snapshots);
                // Already read again if the selection changed, such as to the same look with another date.
                if (loadVersion == _historyLoadVersion && _selectedSnapshot != null && Directory.Exists(_selectedSnapshot.FullName))
                    BeginLoadHistoryForSelectedSnapshot(true);
                if (_objIdxSelected != null || _selectedActorAddress != null)
                    UpdateSelectedActorStateIfNeeded(true);
            });
            return Task.CompletedTask;
        });
    }

    /// <summary> Returns null if the folder is there, but could not be read. </summary>
    private IReadOnlyList<Snapshot>? EnumerateSnapshots()
    {
        var directory = _dellow.Configuration.WorkingDirectory;
        if (!Directory.Exists(directory))
            return [];

        try
        {
            return Directory.EnumerateDirectories(directory)
                .Where(path => File.Exists(Path.Combine(path, Constants.SnapshotFileName)))
                .Select(path => new Snapshot(path)
                {
                    CreatedUtc = GetCreationTimeUtc(path),
                    ModifiedUtc = GetModifiedTimeUtc(path),
                    PreviewChangedUtc = GetPreviewTimeUtc(path),
                    Note = LookNotes.Read(path),
                    WornUtc = LookWearTimes.Read(path)
                })
                .ToArray();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Failed to enumerate snapshots in '{directory}': {ex.Message}");
            return null;
        }
    }

    private static DateTime GetCreationTimeUtc(string snapshotPath)
    {
        try
        {
            return Directory.GetCreationTimeUtc(snapshotPath);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Failed to read the creation time of '{snapshotPath}': {ex.Message}");
            return DateTime.MinValue;
        }
    }

    private static DateTime? GetPreviewTimeUtc(string snapshotPath)
    {
        var file = new FileInfo(SnapshotPaths.From(snapshotPath).PreviewFile);
        return file.Exists ? file.LastWriteTimeUtc : null;
    }

    private static DateTime GetModifiedTimeUtc(string snapshotPath)
    {
        var paths = SnapshotPaths.From(snapshotPath);
        var modified = DateTime.MinValue;
        foreach (var file in new[] { paths.SnapshotFile, paths.GlamourerHistoryFile, paths.CustomizeHistoryFile })
        {
            try
            {
                if (!File.Exists(file))
                    continue;

                var writeTime = File.GetLastWriteTimeUtc(file);
                if (writeTime > modified)
                    modified = writeTime;
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Failed to read the write time of '{file}': {ex.Message}");
            }
        }

        return modified;
    }

    private void LoadSnapshots(IReadOnlyList<Snapshot> snapshots)
    {
        var fs = _dellow.SnapshotFS;
        var selectedPath = _selectedSnapshot?.FullName ?? _pathToSelect;
        _pathToSelect = null;

        _previewCache.InvalidateChanged(snapshots);
        _previewCache.AnyPreviews = snapshots.Any(s => s.PreviewChangedUtc != null);

        foreach (var child in fs.Root.GetChildren(ISortMode.Lexicographical).ToList())
            fs.Delete(child);

        foreach (var snapshot in snapshots)
            fs.CreateDataNode(fs.Root, snapshot.Name, snapshot);

        _snapshotList = SortSnapshots(
            fs.Root.GetChildren(ISortMode.Lexicographical).OfType<IFileSystemData<Snapshot>>());

        var newSelection = Array.Find(_snapshotList, s => s.Value.FullName == selectedPath);
        _snapshotCombo.SetSelection(newSelection);
    }

    private IFileSystemData<Snapshot>[] SortSnapshots(IEnumerable<IFileSystemData<Snapshot>> snapshots)
        => _dellow.Configuration.SnapshotSortMode switch
        {
            SnapshotSortMode.NameDescending => snapshots
                .OrderByDescending(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.DateNewestFirst => snapshots
                .OrderByDescending(s => s.Value.CreatedUtc)
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.DateOldestFirst => snapshots
                .OrderBy(s => s.Value.CreatedUtc)
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.ModifiedNewestFirst => snapshots
                .OrderByDescending(s => s.Value.ModifiedUtc)
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.ModifiedOldestFirst => snapshots
                .OrderBy(s => s.Value.ModifiedUtc)
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.WornNewestFirst => snapshots
                .OrderByDescending(s => LookWearTimes.Get(s.Value))
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.WornOldestFirst => snapshots
                .OrderBy(s => LookWearTimes.Get(s.Value))
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            SnapshotSortMode.SizeLargestFirst => snapshots
                .OrderByDescending(s => _lookSizes.GetValueOrDefault(s.Value.FullName))
                .ThenBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray(),
            _ => snapshots
                .OrderBy(s => s.Value.Name, NaturalComparer.Instance)
                .ToArray()
        };

    private void SetSnapshotSortMode(SnapshotSortMode mode)
    {
        if (_dellow.Configuration.SnapshotSortMode == mode)
            return;

        _dellow.Configuration.SnapshotSortMode = mode;
        _dellow.Configuration.Save();
        _snapshotList = SortSnapshots(_snapshotList);
        // The first looks are why it was sorted.
        _albumPhotoPage = 0;
    }

    private void ClearSnapshotSelection()
    {
        // The list does not have this one, so it would not notice.
        if (_friendExport != null)
        {
            _friendExport = null;
            _selectedSnapshot = null;
            BeginLoadHistoryForSelectedSnapshot();
        }

        _snapshotCombo.SetSelection(null);
    }

    public void ClearActorSelection()
    {
        ClearSelectedActorState();
    }

    // The files of the look that is shown or being read, and when they were changed.
    private string? _historyStamp;

    /// <summary> Changes with every change of what is read of a look. </summary>
    private static string? GetHistoryStamp(string? snapshotPath)
    {
        if (string.IsNullOrEmpty(snapshotPath))
            return null;

        var paths = SnapshotPaths.From(snapshotPath);
        try
        {
            // Files that are not there have a time as well.
            return string.Join('|', new[] { paths.SnapshotFile, paths.GlamourerHistoryFile, paths.CustomizeHistoryFile, paths.MaterialFixesFile }
                .Select(file => File.GetLastWriteTimeUtc(file).Ticks).Prepend(0L)) + snapshotPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <param name="onlyIfChanged">
    /// Keeps what is shown if the files are still the same. The album is read again after every change of any look, and what was
    /// chosen for an export would be lost each time.
    /// </param>
    private void BeginLoadHistoryForSelectedSnapshot(bool onlyIfChanged = false)
    {
        var snapshotPath = _selectedSnapshot?.FullName;
        if (onlyIfChanged && _historyStamp != null && _selectedSnapshotError == null && GetHistoryStamp(snapshotPath) == _historyStamp)
            return;

        // Comes with what is read. A disk that sleeps would stop the game here.
        _historyStamp = null;
        var loadVersion = ++_historyLoadVersion;
        ResetSelectedSnapshotHistory();

        if (string.IsNullOrEmpty(snapshotPath))
            return;

        _dellow.ExecuteTrackedTask("Reading look",
            _ => LoadHistoryForSelectedSnapshotAsync(snapshotPath, loadVersion));
    }

    private void ResetSelectedSnapshotHistory()
    {
        _glamourerHistory = new GlamourerHistory();
        _customizeHistory = new CustomizeHistory();
        _selectedSnapshotInfo = null;
        _selectedSnapshotError = null;
        _pcpGlamourerCombo.SetSelection(null);
        _pcpCustomizeCombo.SetSelection(null);
        _pcpPlayerNameOverride = string.Empty;
        _pcpSelectedWorldIdOverride = null;
        _pmpChangedItems = null;
        CancelModSearch();
        _pmpItemSelection.Clear();
        _pmpHistoryCombo.SetSelection(null);
        _pmpIsBuilding = false;
        _pmpBuildError = null;
        _pmpNeedsRebuild = true;
        _pmpBuildToken++;
    }

    private async Task LoadHistoryForSelectedSnapshotAsync(string snapshotPath, int loadVersion)
    {
        var paths = SnapshotPaths.From(snapshotPath);
        // From before the files are read, so that a change in the meantime is noticed.
        var stamp = GetHistoryStamp(snapshotPath);

        try
        {
            var snapshotInfo = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile)
                               ?? throw new InvalidDataException($"Look state is missing from '{snapshotPath}'.");
            var glamourerHistory = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile) ??
                                   new GlamourerHistory();
            var customizeHistory = await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile) ??
                                   new CustomizeHistory();

            _dellow.QueueAction(() =>
            {
                if (!IsCurrentHistoryLoad(snapshotPath, loadVersion))
                    return;

                _historyStamp = stamp;
                _selectedSnapshotInfo = snapshotInfo;
                _glamourerHistory = glamourerHistory;
                _customizeHistory = customizeHistory;
                _pcpPlayerNameOverride = snapshotInfo.SourceActor ?? string.Empty;
                _pcpSelectedWorldIdOverride = snapshotInfo.SourceWorldId;
            });
        }
        catch (Exception e)
        {
            _dellow.QueueAction(() =>
            {
                if (!IsCurrentHistoryLoad(snapshotPath, loadVersion))
                    return;

                // It was deleted or got another name in the meantime, so nothing is damaged.
                if (!Directory.Exists(snapshotPath))
                {
                    _selectedSnapshotError = "This look is not in your album anymore.";
                    PluginLog.Debug($"'{snapshotPath}' was gone before it was read: {e.Message}");
                    return;
                }

                var snapshotName = _selectedSnapshot?.Name ?? Path.GetFileName(snapshotPath);
                _selectedSnapshotError = $"This look could not be read. Its files may be damaged.\n{e.Message}";
                Notify.Error($"Could not read the look '{snapshotName}'.\n{e.Message}");
                PluginLog.Error($"Failed to load history for {snapshotName}: {e}");
            });
        }
    }

    private bool IsCurrentHistoryLoad(string snapshotPath, int loadVersion)
        => loadVersion == _historyLoadVersion
           && string.Equals(_selectedSnapshot?.FullName, snapshotPath, StringComparison.OrdinalIgnoreCase);

    private void SaveSourceActorName()
    {
        if (_selectedSnapshot == null || string.IsNullOrWhiteSpace(_tempSourceActorName))
            return;

        var snapshotName = _selectedSnapshot.Name;
        var snapshotPath = _selectedSnapshot.FullName;
        var sourceActor = _tempSourceActorName.Trim();
        var worldId = _tempSourceWorldId > 0 ? _tempSourceWorldId : (int?)null;
        var worldName = worldId is { } id ? ExcelWorldHelper.GetName((uint)id) : null;
        if (string.IsNullOrWhiteSpace(worldName))
            worldName = null;

        _dellow.ExecuteTrackedTask("Saving look", async _ =>
        {
            try
            {
                await _snapshotFileService.ChangeSnapshotAsync(snapshotPath, (info, _, _) =>
                {
                    info.SourceActor = sourceActor;
                    info.SourceWorldId = worldId;
                    info.SourceWorldName = worldName;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not change whose look '{snapshotName}' is.\n{ex.Message}");
                PluginLog.Error($"Failed to update the source actor of '{snapshotPath}': {ex}");
                return;
            }

            var worldLabel = worldName ?? worldId?.ToString() ?? "none";
            PluginLog.Debug($"Updated source for snapshot '{snapshotName}' to '{sourceActor}' @ {worldLabel}.");
            Notify.Success($"'{snapshotName}' is now a look of {sourceActor}{(worldName == null ? string.Empty : $" from {worldName}")}.");
            _dellow.InvokeSnapshotsUpdated();
        });
    }
}
