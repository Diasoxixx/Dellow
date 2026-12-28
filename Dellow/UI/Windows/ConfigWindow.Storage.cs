using System.Threading;
using Dalamud.Interface.Colors;
using Dellow.Services;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public sealed partial class ConfigWindow
{
    internal const string DefaultBackupDirectoryName = ".dellow_backups";

    // With fewer looks, the search would only be in the way.
    private const int MinimumRecycledForSearch = 6;

    private string _recycledSearch = string.Empty;

    // Null until it was read for the first time.
    private IReadOnlyList<RecycledSnapshot>? _recycledSnapshots;
    private volatile bool _isRecycleBinOutdated = true;
    private bool _isReadingRecycleBin;
    private RunningTask? _storageTask;
    private bool _isDeletingPermanently;

    private const string RestorePopupId = "Restore a Backup";
    private const string BackupPopupId = "Back Up Looks";
    private readonly HashSet<string> _chosenLooks = new(StringComparer.OrdinalIgnoreCase);
    private BackedUpLook[] _openBackupLooks = [];
    // Null while choosing what to back up.
    private string? _openBackup;
    private string _backupFilter = string.Empty;
    private bool _opensBackupPopup;
    // Pictures for the skin that are in the open backup, but not here.
    private int _missingPictures;
    private bool _restoresPictures;
    // The same for color sets, scenes and job looks.
    private BackedUpChoices _missingChoices = new();
    private bool _restoresChoices;

    /// <param name="IsThere"> Whether there is a look with this name already, which stays as it is. </param>
    private sealed record BackedUpLook(string Name, long Size, bool IsThere);

    private readonly CancellationTokenSource _storageCancellation = new();

    // Not right at the start, when the game is busy loading.
    private DateTime _nextAutomaticBackupCheckUtc = DateTime.UtcNow + TimeSpan.FromMinutes(2);

    private void OnSnapshotsUpdated()
        => _isRecycleBinOutdated = true;

    private void DrawStorageTab()
    {
        if (!_configuration.HasLookFolder)
        {
            DrawInlineWarning("Select a looks folder in the main window first.");
            return;
        }

        DrawBackupSection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawCheckSection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawSharingSection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawPhotoSection();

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
        DrawBackupPopup();

        ImGui.Spacing();
        DrawAutomaticBackupSettings();
    }

    private void DrawBackupButtons()
    {
        var buttonSize = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0);
        if (Im.Button("Back Up Looks...", buttonSize))
            ChooseLooksToBackUp();
        Im.Tooltip.OnHover(
            "Saves all looks or only some of them, with their mod files and pictures, to one file.\n"
            + "Another computer with Dellow can restore it too. Hearts are included.\n"
            + "With all looks, it also has your scenes, color sets, looks for jobs and places, kept outfits and \"My pictures\". The recycle bin and other settings are not in it.");

        ImGui.SameLine();
        if (Im.Button("Restore a Backup...", buttonSize))
            _dellow.FileDialogManager.OpenFileDialog(
                "Restore a Backup",
                "Dellow Backup{.zip}",
                (status, path) =>
                {
                    if (status && path.Count > 0)
                        ReadBackup(path[0]);
                },
                1);
        Im.Tooltip.OnHover(
            "Shows the looks in a backup, so that you can choose which ones to add.\nLooks that you already have under the same name are not changed.");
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
        if (!_configuration.HasLookFolder)
            return;

        var workingDirectory = _configuration.WorkingDirectory;
        var backupDirectory = GetAutomaticBackupDirectory();
        var copies = _configuration.AutomaticBackupCopies;
        var favorites = _configuration.FavoriteSnapshots.ToArray();
        var choices = BackedUpChoices.From(_configuration);
        RunStorageTask("Backing up", "make the weekly backup", task =>
        {
            if (!_configuration.IsValid() || !SnapshotBackupService.IsAutomaticBackupDue(workingDirectory, backupDirectory, now))
                return;

            // Retried tomorrow instead of every hour if it fails, for example because the disk is full.
            _nextAutomaticBackupCheckUtc = now + TimeSpan.FromDays(1);
            var count = SnapshotBackupService.Create(workingDirectory,
                SnapshotBackupService.GetAutomaticBackupPath(backupDirectory, now),
                _dellow.SnapshotFileService.BlockChanges, task.Report, _storageCancellation.Token, favorites: favorites,
                pictures: _dellow.KeptPictures, choices: choices);
            SnapshotBackupService.DeleteOldAutomaticBackups(backupDirectory, copies, now);
            Notify.Success($"Weekly backup finished. Backed up {count} look(s).");
        });
    }

    private void ChooseLooksToBackUp()
    {
        var workingDirectory = _configuration.WorkingDirectory;
        RunStorageTask("Reading looks", "read the looks", _ =>
        {
            var looks = SnapshotBackupService.ReadCurrent(workingDirectory).Select(look => new BackedUpLook(look.Name, look.Size, false)).ToArray();
            _dellow.QueueAction(() => OpenBackupPopup(null, looks));
        });
    }

    private void OpenBackupPopup(string? backup, BackedUpLook[] looks, int missingPictures = 0, BackedUpChoices? choices = null)
    {
        _missingChoices = choices?.GetMissing(_configuration) ?? new BackedUpChoices();
        _restoresChoices = !_missingChoices.IsEmpty;
        (_missingPictures, _restoresPictures) = (missingPictures, missingPictures > 0);
        (_openBackup, _openBackupLooks, _backupFilter, _opensBackupPopup) = (backup, looks, string.Empty, true);
        _chosenLooks.Clear();
        _chosenLooks.UnionWith(looks.Where(look => !look.IsThere).Select(look => look.Name));
    }

    internal void AskWhereToBackUp(IReadOnlySet<string>? names)
        => _dellow.FileDialogManager.SaveFileDialog(
            "Back Up Looks",
            ".zip",
            names is { Count: 1 } ? $"{names.First()}.zip" : $"Dellow Backup {DateTime.Now:yyyy-MM-dd}.zip",
            ".zip",
            (status, path) =>
            {
                if (status && !string.IsNullOrEmpty(path))
                    CreateBackup(path, names);
            });

    private void CreateBackup(string path, IReadOnlySet<string>? names)
    {
        var workingDirectory = _configuration.WorkingDirectory;
        var favorites = _configuration.FavoriteSnapshots.ToArray();
        // A few looks can be for somebody else, who has no use for these and the pictures.
        var choices = names == null ? BackedUpChoices.From(_configuration) : null;
        RunStorageTask("Backing up", "create the backup", task =>
        {
            var count = SnapshotBackupService.Create(workingDirectory, path, _dellow.SnapshotFileService.BlockChanges,
                task.Report, _storageCancellation.Token, names, favorites,
                names == null ? _dellow.KeptPictures : null, choices);
            Notify.Success($"Backed up {count} look(s).");
        });
    }

    private void ReadBackup(string path)
    {
        var workingDirectory = _configuration.WorkingDirectory;
        RunStorageTask("Reading backup", "read the backup", _ =>
        {
            var looks = SnapshotBackupService.Read(path)
                .Select(look => new BackedUpLook(look.Name, look.Size, Directory.Exists(Path.Combine(workingDirectory, look.Name))))
                .OrderBy(look => look.IsThere).ToArray();
            var pictures = _dellow.KeptPictures.CountMissing(path);
            var choices = SnapshotBackupService.ReadChoices(path);
            _dellow.QueueAction(() => OpenBackupPopup(path, looks, pictures, choices));
        });
    }

    /// <summary> Chooses which looks to back up, or which ones to restore. </summary>
    private void DrawBackupPopup()
    {
        var popupId = _openBackup == null ? BackupPopupId : RestorePopupId;
        if (_opensBackupPopup)
        {
            _opensBackupPopup = false;
            ImGui.OpenPopup(popupId);
        }

        using var modal = ImRaii.PopupModal(popupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!modal)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(380f, 300f) * scale;
        Im.Text(_openBackup == null ? "Choose the looks that you want to back up."
            : _openBackupLooks.All(look => look.IsThere)
            ? "You already have all looks of this backup."
            : "Choose the looks that you want back.");
        ImGui.SetNextItemWidth(size.X);
        Im.Input.Text("##BackupFilter", ref _backupFilter, $"Search {_openBackupLooks.Length} looks...");
        var shown = _openBackupLooks.Where(look => look.Name.Contains(_backupFilter.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        using (var list = ImRaii.Child("BackupLooks", size, true))
        {
            if (list)
                foreach (var look in shown)
                {
                    var isChosen = _chosenLooks.Contains(look.Name);
                    using var disabled = ImRaii.Disabled(look.IsThere);
                    if (ImGui.Checkbox($"{look.Name}##{look.Name}", ref isChosen) && !_chosenLooks.Remove(look.Name))
                        _chosenLooks.Add(look.Name);
                    ImGui.SameLine();
                    ImGui.TextDisabled(look.IsThere ? "already there" : GetSizeText(look.Size));
                }
        }

        if (Im.Button("All"))
            _chosenLooks.UnionWith(shown.Where(look => !look.IsThere).Select(look => look.Name));
        ImGui.SameLine();
        if (Im.Button("None"))
            _chosenLooks.ExceptWith(shown.Select(look => look.Name));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled($"{_chosenLooks.Count} chosen, {GetSizeText(_openBackupLooks.Where(look => _chosenLooks.Contains(look.Name)).Sum(look => look.Size))}");
        if (_missingPictures > 0)
            ImGui.Checkbox($"Also bring back {_missingPictures} picture(s) of \"My pictures\"", ref _restoresPictures);
        if (!_missingChoices.IsEmpty)
        {
            ImGui.Checkbox($"Also bring back {_missingChoices}", ref _restoresChoices);
            Im.Tooltip.OnHover("What you do not have now. Scenes and looks for jobs or places also need the looks that they were made with.");
        }

        ImGui.Separator();

        var buttonSize = new Vector2(120f * scale, 0f);
        var problem = _chosenLooks.Count == 0 && !_restoresPictures && !_restoresChoices ? "Choose at least one look first."
            : _storageTask != null ? "Wait until Dellow is finished with the current backup, restore or check."
            : null;
        if (_openBackup == null)
        {
            if (UiHelpers.ButtonEx("Back Up...", problem ?? "Choose where to save the chosen looks.", buttonSize, problem != null))
            {
                // All of them also means the ones that are added meanwhile.
                AskWhereToBackUp(_chosenLooks.Count == _openBackupLooks.Length ? null : _chosenLooks.ToHashSet(StringComparer.OrdinalIgnoreCase));
                ImGui.CloseCurrentPopup();
            }
        }
        else if (UiHelpers.ButtonEx("Restore", problem ?? "Adds the chosen looks. Nothing that you have now is changed.", buttonSize, problem != null))
        {
            RestoreBackup(_openBackup, _chosenLooks.ToHashSet(StringComparer.OrdinalIgnoreCase), _restoresPictures,
                _restoresChoices ? _missingChoices : null);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (Im.Button("Cancel", buttonSize))
            ImGui.CloseCurrentPopup();
    }

    private static string GetSizeText(long bytes)
        => LookSizes.Describe(bytes);

    private void RestoreBackup(string path, IReadOnlySet<string> names, bool restoresPictures, BackedUpChoices? choices)
    {
        var workingDirectory = _configuration.WorkingDirectory;
        RunStorageTask("Restoring", "restore the backup", task =>
        {
            var result = SnapshotBackupService.Restore(workingDirectory, path, names,
                _dellow.SnapshotFileService.BlockChanges, task.Report, _storageCancellation.Token);
            if (result.Favorites.Count > 0 || choices != null)
                _dellow.QueueAction(() =>
                {
                    choices?.AddTo(_configuration);
                    _configuration.FavoriteSnapshots.UnionWith(result.Favorites);
                    _configuration.Save();
                });
            if (result.SkippedNames.Count > 0)
                PluginLog.Information(
                    $"Skipped looks that already exist: {string.Join(", ", result.SkippedNames)}");

            var pictures = restoresPictures ? _dellow.KeptPictures.Restore(path) : 0;
            var text = $"Restored {result.RestoredCount} look(s){(pictures > 0 ? $" and {pictures} picture(s)" : string.Empty)}."
                           + (choices != null ? $" Brought back {choices}." : string.Empty)
                           + (result.SkippedNames.Count > 0 ? $" Skipped {result.SkippedNames.Count} that you already have." : string.Empty);
            if (result.DamagedNames.Count == 0)
                Notify.Success(text);
            else
                Notify.Warning($"{text}\nThese are damaged in the backup and were left out: {string.Join(", ", result.DamagedNames)}");
            _dellow.InvokeSnapshotsUpdated();
        });
    }

    private void RunStorageTask(string label, string description, Action<RunningTask> action)
    {
        // The file dialog stays usable while another task runs.
        if (_storageTask != null)
        {
            Notify.Warning("Wait until Dellow is finished with the current backup, restore or check.");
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

        ReadRecycleBinIfNeeded();
        if (_recycledSnapshots is not { } entries)
        {
            UiHelpers.DrawLoadingText("Reading the recycle bin...");
            return;
        }

        if (entries.Count == 0)
        {
            Im.Text("The recycle bin is empty."u8);
            return;
        }

        if (entries.Count >= MinimumRecycledForSearch)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            ImGui.InputTextWithHint("##RecycledSearch", $"Search {entries.Count} deleted looks...", ref _recycledSearch, 100);
            entries = [.. entries.Where(entry => LookSearch.HasAllWords(entry.Name, _recycledSearch))];
            if (entries.Count == 0)
            {
                ImGui.TextDisabled("No deleted look has this name.");
                return;
            }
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
            if (ImGui.IsItemHovered())
                DrawRecycledTooltip(entry);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var daysLeft = SnapshotRecycleBin.RetentionDays - (int)(DateTime.UtcNow - entry.DeletedUtc).TotalDays;
            Im.Text(daysLeft > 1 ? $"{daysLeft} days left" : "Last day");

            ImGui.TableNextColumn();
            if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Restore this look.", default,
                    _isDeletingPermanently))
            {
                _dellow.MainWindow.RestoreLooks([entry]);
                _isRecycleBinOutdated = true;
            }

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
                    _isRecycleBinOutdated = true;
                });
            }

            return Task.CompletedTask;
        });
    }

    /// <summary> The photo helps when several looks have almost the same name. </summary>
    private void DrawRecycledTooltip(RecycledSnapshot entry)
        => _dellow.MainWindow.PreviewCache.DrawTooltip(entry.SnapshotPath, $"{entry.Name}\nDeleted on {entry.DeletedUtc.ToLocalTime():g}");

    /// <summary> Reads it in the background, because a disk that sleeps would stop the game. The old list is shown until then. </summary>
    private void ReadRecycleBinIfNeeded()
    {
        if (!_isRecycleBinOutdated || _isReadingRecycleBin)
            return;

        // Before it is read, so that a change in the meantime is not missed.
        _isRecycleBinOutdated = false;
        _isReadingRecycleBin = true;
        var workingDirectory = _configuration.WorkingDirectory;
        _dellow.ExecuteBackgroundTask(() =>
        {
            IReadOnlyList<RecycledSnapshot> entries = [];
            try
            {
                entries = SnapshotRecycleBin.List(workingDirectory);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not read the recycle bin: {ex}");
            }

            _dellow.QueueAction(() => (_recycledSnapshots, _isReadingRecycleBin) = (entries, false));
            return Task.CompletedTask;
        });
    }
}
