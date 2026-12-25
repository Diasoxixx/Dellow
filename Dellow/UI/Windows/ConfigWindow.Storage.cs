using System.Threading;
using Dalamud.Interface.Colors;
using Dellow.Services;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public sealed partial class ConfigWindow
{
    internal const string DefaultBackupDirectoryName = ".dellow_backups";

    private IReadOnlyList<RecycledSnapshot>? _recycledSnapshots;
    private RunningTask? _storageTask;
    private bool _isDeletingPermanently;
    private readonly CancellationTokenSource _storageCancellation = new();

    // Not right at the start, when the game is busy loading.
    private DateTime _nextAutomaticBackupCheckUtc = DateTime.UtcNow + TimeSpan.FromMinutes(2);

    private void OnSnapshotsUpdated()
        => _recycledSnapshots = null;

    private void DrawStorageTab()
    {
        if (!_configuration.IsValid())
        {
            DrawInlineWarning("Select a looks folder in the main window first.");
            return;
        }

        DrawBackupSection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawRecycleBinSection();
    }

    private void DrawBackupSection()
    {
        Im.Text("Backup"u8);
        ImGui.Spacing();

        if (_storageTask != null)
            UiHelpers.DrawRunningTask(_storageTask);
        else
            DrawBackupButtons();

        ImGui.Spacing();
        DrawAutomaticBackupSettings();
    }

    private void DrawBackupButtons()
    {
        var buttonSize = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0);
        if (Im.Button("Back Up All Looks...", buttonSize))
            _dellow.FileDialogManager.SaveFileDialog(
                "Back Up All Looks",
                ".zip",
                $"Dellow Backup {DateTime.Now:yyyy-MM-dd}.zip",
                ".zip",
                (status, path) =>
                {
                    if (status && !string.IsNullOrEmpty(path))
                        CreateBackup(path);
                });
        Im.Tooltip.OnHover(
            "Saves all looks, with their mod files and pictures, to one file.\n"
            + "The recycle bin and Dellow's settings are not included.");

        ImGui.SameLine();
        if (Im.Button("Restore a Backup...", buttonSize))
            _dellow.FileDialogManager.OpenFileDialog(
                "Restore a Backup",
                "Dellow Backup{.zip}",
                (status, path) =>
                {
                    if (status && path.Count > 0)
                        RestoreBackup(path[0]);
                },
                1);
        Im.Tooltip.OnHover(
            "Adds the looks from a backup.\nLooks that you already have under the same name are not changed.");
    }

    private void DrawAutomaticBackupSettings()
    {
        var automatic = _configuration.AutomaticBackups;
        if (Im.Checkbox("Back up automatically every week", ref automatic))
        {
            _configuration.AutomaticBackups = automatic;
            _configuration.Save();
            _nextAutomaticBackupCheckUtc = DateTime.UtcNow;
        }

        Im.Tooltip.OnHover(
            "Runs in the background while you play. Every copy contains all looks, so it can use a lot of disk space.");

        if (!automatic)
            return;

        using var indent = Im.Indent();

        var copies = _configuration.AutomaticBackupCopies;
        ImGui.SetNextItemWidth(120f * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("Copies to keep", ref copies, 1, 10))
            _configuration.AutomaticBackupCopies = Math.Clamp(copies, 1, 10);
        if (ImGui.IsItemDeactivatedAfterEdit())
            _configuration.Save();
        Im.Tooltip.OnHover("Older automatic backups are deleted after a new one was made.");

        var directory = GetAutomaticBackupDirectory();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight()
                                                               - ImGui.GetStyle().ItemSpacing.X);
        Im.Input.Text("##AutomaticBackupFolder", ref directory, flags: InputTextFlags.ReadOnly);
        Im.Tooltip.OnHover(directory);

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Folder,
                "Choose the backup folder.\nA folder on another drive also protects you when this drive fails."))
            _dellow.FileDialogManager.OpenFolderDialog(
                "Where do you want to keep automatic backups?",
                (status, path) =>
                {
                    if (!status || string.IsNullOrEmpty(path) || !Directory.Exists(path))
                        return;

                    _configuration.AutomaticBackupDirectory = path;
                    _configuration.Save();
                });
    }

    private string GetAutomaticBackupDirectory()
        => string.IsNullOrEmpty(_configuration.AutomaticBackupDirectory)
            ? Path.Combine(_configuration.WorkingDirectory, DefaultBackupDirectoryName)
            : _configuration.AutomaticBackupDirectory;

    /// <summary> Called every frame, also while this window is closed. </summary>
    public void RunAutomaticBackupIfDue()
    {
        var now = DateTime.UtcNow;
        if (!_configuration.AutomaticBackups || _storageTask != null || now < _nextAutomaticBackupCheckUtc)
            return;

        _nextAutomaticBackupCheckUtc = now + TimeSpan.FromHours(1);
        if (!_configuration.IsValid())
            return;

        var workingDirectory = _configuration.WorkingDirectory;
        var backupDirectory = GetAutomaticBackupDirectory();
        var copies = _configuration.AutomaticBackupCopies;
        RunStorageTask("Backing up", "make the weekly backup", task =>
        {
            if (!SnapshotBackupService.IsAutomaticBackupDue(workingDirectory, backupDirectory, now))
                return;

            // Retried tomorrow instead of every hour if it fails, for example because the disk is full.
            _nextAutomaticBackupCheckUtc = now + TimeSpan.FromDays(1);
            var count = SnapshotBackupService.Create(workingDirectory,
                SnapshotBackupService.GetAutomaticBackupPath(backupDirectory, now),
                _dellow.SnapshotFileService.BlockChanges, task.Report, _storageCancellation.Token);
            SnapshotBackupService.DeleteOldAutomaticBackups(backupDirectory, copies, now);
            Notify.Success($"Weekly backup finished. Backed up {count} look(s).");
        });
    }

    private void CreateBackup(string path)
    {
        var workingDirectory = _configuration.WorkingDirectory;
        RunStorageTask("Backing up", "create the backup", task =>
        {
            var count = SnapshotBackupService.Create(workingDirectory, path, _dellow.SnapshotFileService.BlockChanges,
                task.Report, _storageCancellation.Token);
            Notify.Success($"Backed up {count} look(s).");
        });
    }

    private void RestoreBackup(string path)
    {
        var workingDirectory = _configuration.WorkingDirectory;
        RunStorageTask("Restoring", "restore the backup", task =>
        {
            var result = SnapshotBackupService.Restore(workingDirectory, path,
                _dellow.SnapshotFileService.BlockChanges, task.Report, _storageCancellation.Token);
            if (result.SkippedNames.Count > 0)
                PluginLog.Information(
                    $"Skipped looks that already exist: {string.Join(", ", result.SkippedNames)}");

            Notify.Success(result.SkippedNames.Count == 0
                ? $"Restored {result.RestoredCount} look(s)."
                : $"Restored {result.RestoredCount} look(s). Skipped {result.SkippedNames.Count} that you already have.");
            _dellow.InvokeSnapshotsUpdated();
        });
    }

    private void RunStorageTask(string label, string description, Action<RunningTask> action)
    {
        // The file dialog stays usable while another task runs.
        if (_storageTask != null)
        {
            Notify.Warning("Wait until the current backup or restore is finished.");
            return;
        }

        _storageTask = _dellow.ExecuteTrackedTask(label, task =>
        {
            try
            {
                action(task);
            }
            catch (OperationCanceledException) when (_storageCancellation.IsCancellationRequested)
            {
                // The plugin is unloading.
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not {description}.\n{ex.Message}");
                PluginLog.Error($"Could not {description}: {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _storageTask = null);
            }

            return Task.CompletedTask;
        });
    }

    private void DrawRecycleBinSection()
    {
        Im.Text("Recycle Bin"u8);
        using (var grey = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.TextWrapped(
                $"Deleted looks stay here for {SnapshotRecycleBin.RetentionDays} days and use disk space until then.");
        ImGui.Spacing();

        var entries = _recycledSnapshots ??= LoadRecycledSnapshots();
        if (entries.Count == 0)
        {
            Im.Text("The recycle bin is empty."u8);
            return;
        }

        using var table = ImRaii.Table("DellowRecycleBin", 3,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersOuter,
            // Still shows a few looks in a small window, where the page scrolls.
            ImGui.GetContentRegionAvail() with
            {
                Y = Math.Max(ImGui.GetContentRegionAvail().Y, ImGui.GetFrameHeightWithSpacing() * Math.Min(entries.Count, 5))
            });
        if (!table)
            return;

        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Time left", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed);

        foreach (var entry in entries)
        {
            using var id = ImRaii.PushId(entry.EntryPath);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            Im.Text(entry.Name);
            Im.Tooltip.OnHover($"{entry.Name}\nDeleted on {entry.DeletedUtc.ToLocalTime():g}");

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var daysLeft = SnapshotRecycleBin.RetentionDays - (int)(DateTime.UtcNow - entry.DeletedUtc).TotalDays;
            Im.Text(daysLeft > 1 ? $"{daysLeft} days left" : "Last day");

            ImGui.TableNextColumn();
            if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Restore this look.", default,
                    _isDeletingPermanently))
                ChangeRecycleBin("restore the look", () =>
                {
                    var isFavorite = SnapshotRecycleBin.IsFavorite(entry);
                    var restoredPath = SnapshotRecycleBin.Restore(_configuration.WorkingDirectory, entry);
                    if (isFavorite)
                    {
                        _configuration.FavoriteSnapshots.Add(Path.GetFileName(restoredPath));
                        _configuration.Save();
                    }

                    _activeSnapshotManager.OnSnapshotMoved(entry.SnapshotPath, restoredPath);
                    Notify.Success($"Restored '{Path.GetFileName(restoredPath)}'.");
                    _dellow.InvokeSnapshotsUpdated();
                });

            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash,
                    "Delete permanently. This cannot be undone.\nHold Ctrl and click.", default,
                    _isDeletingPermanently || !ImGui.GetIO().KeyCtrl))
                DeletePermanently(entry);
        }
    }

    private void DeletePermanently(RecycledSnapshot entry)
    {
        _isDeletingPermanently = true;
        _dellow.ExecuteTrackedTask("Deleting look", _ =>
        {
            try
            {
                SnapshotRecycleBin.DeletePermanently(entry);
                Notify.Success($"Permanently deleted '{entry.Name}'.");
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not delete the look.\n{ex.Message}");
                PluginLog.Error($"Could not delete the snapshot: {ex}");
            }
            finally
            {
                _dellow.QueueAction(() =>
                {
                    _isDeletingPermanently = false;
                    _recycledSnapshots = null;
                });
            }

            return Task.CompletedTask;
        });
    }

    private void ChangeRecycleBin(string description, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Notify.Error($"Could not {description}.\n{ex.Message}");
            PluginLog.Error($"Could not {description}: {ex}");
        }

        _recycledSnapshots = null;
    }

    private IReadOnlyList<RecycledSnapshot> LoadRecycledSnapshots()
    {
        try
        {
            return SnapshotRecycleBin.List(_configuration.WorkingDirectory);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not read the recycle bin: {ex}");
            return [];
        }
    }
}
