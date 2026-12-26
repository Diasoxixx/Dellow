using Dalamud.Interface.Colors;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const int MaximumListedUses = 6;

    private void HandlePopups()
    {
        DrawMixPopup();

        var buttonSize = new Vector2(120f * ImGuiHelpers.GlobalScale, 0f);
        if (_historyEntryToDelete != null)
        {
            ImGui.OpenPopup("Delete History Entry");
            var historyDeletePopupWidth = 390f * ImGuiHelpers.GlobalScale;
            var parentWindowCenter = ImGui.GetWindowPos() + ImGui.GetWindowSize() / 2f;
            ImGui.SetNextWindowPos(parentWindowCenter, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
            ImGui.SetNextWindowSizeConstraints(
                new Vector2(historyDeletePopupWidth, 0),
                new Vector2(historyDeletePopupWidth, float.MaxValue));
        }
        if (_openDeleteSnapshotPopup)
        {
            ImGui.OpenPopup("Delete Look");
            _openDeleteSnapshotPopup = false;
        }

        if (_openRenameActorPopup)
        {
            if (_selectedSnapshotInfo != null)
            {
                _tempSourceActorName = _selectedSnapshotInfo.SourceActor;
                _tempSourceWorldId = _selectedSnapshotInfo.SourceWorldId is > 0
                    ? _selectedSnapshotInfo.SourceWorldId.Value
                    : 0;
                ImGui.OpenPopup("Whose Look Is It?");
            }

            _openRenameActorPopup = false;
        }

        using (
            var modal = ImRaii.PopupModal(
                "Delete History Entry",
                ImGuiWindowFlags.AlwaysAutoResize
            )
        )
        {
            if (modal)
            {
                var isGlamourerEntry = _historyEntryToDelete is GlamourerHistoryEntry;
                var deleteUniqueFiles = isGlamourerEntry
                                        && _dellow.Configuration.DeleteUniqueFilesWithGlamourerHistoryEntry;
                var entryType = isGlamourerEntry ? "Glamourer" : "Customize+";
                Im.Text($"Delete this {entryType} history entry?");
                ImGui.Spacing();

                if (deleteUniqueFiles)
                {
                    using (var warningColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
                    {
                        Im.Text("Unused files will also be deleted.");
                    }

                    using (var mutedColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                    {
                        Im.Text("Files used by other Glamourer entries will stay.");
                        Im.Text("Turn off cleanup in Settings to keep all files.");
                    }
                }
                else
                {
                    using (var keptColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen))
                    {
                        Im.Text("The files will stay on disk.");
                    }

                    using (var mutedColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                    {
                        Im.Text("Only the history entry will be removed.");
                        if (isGlamourerEntry)
                            Im.Text("Optional cleanup is available in Dellow Settings.");
                    }
                }

                if (isGlamourerEntry && _selectedSnapshot != null && LookUses.FindScenesWithVersion(_dellow.Configuration, _selectedSnapshot.Name,
                        _historyEntryToDelete!.Timestamp) is { Count: > 0 } scenes)
                {
                    ImGui.Spacing();
                    using var usedColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow);
                    Im.TextWrapped($"These scenes use this version and cannot load it afterwards: {string.Join(", ", scenes)}");
                }

                ImGui.Spacing();
                using (var warningColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed))
                {
                    Im.Text("This cannot be undone.");
                }
                ImGui.Separator();
                if (Im.Button("Delete Entry", buttonSize))
                {
                    var entryToDelete = _historyEntryToDelete;
                    var snapshotPath = _selectedSnapshot?.FullName;
                    _historyEntryToDelete = null;
                    ImGui.CloseCurrentPopup();

                    if (entryToDelete == null || string.IsNullOrEmpty(snapshotPath))
                    {
                        Notify.Error("Failed to delete the history entry because the look is no longer selected.");
                        return;
                    }

                    _historyDeleteInProgress = true;
                    _dellow.ExecuteTrackedTask("Deleting history entry", async _ =>
                    {
                        var result = await _snapshotFileService.DeleteHistoryEntryAsync(snapshotPath, entryToDelete,
                            deleteUniqueFiles).ConfigureAwait(false);
                        _dellow.QueueAction(() => CompleteHistoryEntryDeletion(snapshotPath, result));
                    });
                }

                ImGui.SameLine();
                if (Im.Button("Cancel", buttonSize))
                {
                    _historyEntryToDelete = null;
                    ImGui.CloseCurrentPopup();
                }
            }
        }

        using (
            var modal = ImRaii.PopupModal(
                "Delete Look",
                ImGuiWindowFlags.AlwaysAutoResize
            )
        )
        {
            // The look can be gone by now, for example because its folder was removed.
            if (_selectedSnapshot == null && modal)
            {
                ImGui.CloseCurrentPopup();
            }
            else if (modal)
            {
                Im.Text(
                    $"Move the look '{_selectedSnapshot?.Name}' to the recycle bin?\nYou can restore it for {SnapshotRecycleBin.RetentionDays} days in Settings > Storage.\nIt keeps using disk space until then."
                );
                if (_selectedSnapshot != null)
                    DrawUsesOfDeleted([_selectedSnapshot]);
                ImGui.Separator();
                if (Im.Button("Move to Recycle Bin", buttonSize with { X = 180f * ImGuiHelpers.GlobalScale }))
                {
                    if (_selectedSnapshot != null)
                        MoveToRecycleBin([_selectedSnapshot]);
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (Im.Button("Cancel", buttonSize)) ImGui.CloseCurrentPopup();
            }
        }

        using (
            var modal = ImRaii.PopupModal(
                "Whose Look Is It?",
                ImGuiWindowFlags.AlwaysAutoResize
            )
        )
        {
            if (_selectedSnapshot == null && modal)
            {
                ImGui.CloseCurrentPopup();
            }
            else if (modal)
            {
                Im.Text("Saving this character again adds a version to this look.");
                Im.Text("The name and home world have to be the ones of the character.");
                ImGui.Separator();

                Im.Text("Character"u8);
                ImGui.SetNextItemWidth(300 * ImGuiHelpers.GlobalScale);
                var enterPressed = Im.Input.Text(
                    "##SourceActorName"u8,
                    ref _tempSourceActorName,
                    flags: InputTextFlags.EnterReturnsTrue | InputTextFlags.AutoSelectAll
                );
                if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere(-1);

                ImGui.Spacing();
                Im.Text("Home World"u8);
                ImGui.SetNextItemWidth(300 * ImGuiHelpers.GlobalScale);
                _renameSourceWorldSelector.Draw(ref _tempSourceWorldId);
                Im.Tooltip.OnHover(
                    "Finds the right character when several have the same name."u8);

                ImGui.Separator();

                var isInvalidName = string.IsNullOrWhiteSpace(_tempSourceActorName);

                using (var d = ImRaii.Disabled(isInvalidName))
                {
                    if (
                        Im.Button("Save", buttonSize)
                        || (enterPressed && !isInvalidName)
                    )
                    {
                        SaveSourceActorName();
                        ImGui.CloseCurrentPopup();
                    }
                }

                ImGui.SameLine();
                if (Im.Button("Cancel", buttonSize)) ImGui.CloseCurrentPopup();
            }
        }
    }

    /// <summary> Says what would miss the looks. Nothing is changed there, so that all of it works again once they are restored. </summary>
    private void DrawUsesOfDeleted(IReadOnlyList<Snapshot> looks)
    {
        var configuration = _dellow.Configuration;
        var uses = looks.Select(look => (look.Name, Uses: LookUses.Find(configuration, look.Name, DescribeLookPlace)))
            .Where(look => look.Uses.Count > 0).ToArray();
        if (uses.Length == 0)
            return;

        ImGui.Spacing();
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + 420f * ImGuiHelpers.GlobalScale);
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
            ImGui.TextUnformatted(looks.Count == 1 ? "This look is still used here:" : $"{uses.Length} of them are still used:");
        foreach (var (name, lines) in uses.Take(MaximumListedUses))
            ImGui.TextUnformatted(looks.Count == 1 ? string.Join('\n', lines) : $"{name} ({string.Join("; ", lines)})");
        if (uses.Length > MaximumListedUses)
            ImGui.TextDisabled($"and {uses.Length - MaximumListedUses} more");
        ImGui.Spacing();
    }

    private void MoveToRecycleBin(IReadOnlyList<Snapshot> looks)
    {
        var items = looks.Select(look => (look.FullName, IsFavorite(look.Name))).ToArray();
        _dellow.ExecuteTrackedTask(items.Length == 1 ? "Deleting look" : "Deleting looks", task =>
        {
            var moved = new List<RecycledSnapshot>();
            foreach (var (index, (path, isFavorite)) in items.Index())
            {
                task.Report(index / (float)items.Length);
                if (MoveToRecycleBin(path, isFavorite) is { } recycled)
                    moved.Add(recycled);
            }

            if (moved.Count > 0)
            {
                Notify.Success(moved.Count == 1 ? $"Look '{moved[0].Name}' moved to the recycle bin." : $"Moved {moved.Count} looks to the recycle bin.");
                _dellow.QueueAction(() => OfferRestore([.. moved]));
            }

            _dellow.QueueAction(_dellow.InvokeSnapshotsUpdated);
            return Task.CompletedTask;
        });

        // Nothing may read the files of the looks while their folders are moved.
        _chosenLooks.Clear();
        ClearSnapshotSelection();
    }

    /// <summary> Returns where the look is now, or null if it could not be moved. </summary>
    private RecycledSnapshot? MoveToRecycleBin(string snapshotPath, bool isFavorite)
    {
        try
        {
            RecycledSnapshot recycled;
            // A save that is still running would make the folder again, but only with a part of the files.
            using (_snapshotFileService.BlockChanges())
                recycled = SnapshotRecycleBin.MoveToBin(snapshotPath, DateTime.UtcNow);
            if (isFavorite)
                MoveFavoriteToBin(recycled);
            _dellow.QueueAction(() => _activeSnapshotManager.OnSnapshotMoved(snapshotPath, recycled.SnapshotPath));
            return recycled;
        }
        catch (Exception e)
        {
            _dellow.QueueAction(() => _pathToSelect ??= snapshotPath);
            Notify.Error($"Could not move '{Path.GetFileName(snapshotPath)}' to the recycle bin.\n{e.Message}");
            PluginLog.Error($"Could not move the snapshot to the recycle bin: {e}");
            return null;
        }
    }

    /// <summary> The heart goes along, and comes back if the look is restored. </summary>
    private void MoveFavoriteToBin(RecycledSnapshot recycled)
    {
        try
        {
            SnapshotRecycleBin.KeepFavorite(recycled);
            _dellow.QueueAction(() => SetFavorite(recycled.Name, false));
        }
        catch (Exception ex)
        {
            // The look is in the bin all the same, and its name keeps the heart.
            PluginLog.Warning($"Could not note that '{recycled.Name}' was a favorite: {ex.Message}");
        }
    }

    private void CompleteHistoryEntryDeletion(string snapshotPath, HistoryEntryDeletionResult result)
    {
        _historyDeleteInProgress = false;
        if (string.Equals(_selectedSnapshot?.FullName, snapshotPath, StringComparison.OrdinalIgnoreCase))
            BeginLoadHistoryForSelectedSnapshot();

        if (!result.Success)
        {
            Notify.Error($"Failed to delete the history entry.\n{result.ErrorMessage}");
            return;
        }

        if (!string.IsNullOrEmpty(result.CleanupSkippedReason))
        {
            Notify.Warning($"History entry deleted, but its files were kept for safety: {result.CleanupSkippedReason}");
            return;
        }

        if (result.FailedFileCount > 0)
        {
            Notify.Warning(
                $"History entry deleted. Removed {result.DeletedFileCount} unique file(s), but {result.FailedFileCount} file(s) could not be removed.");
            return;
        }

        var fileMessage = result.DeletedFileCount > 0
            ? $" Removed {result.DeletedFileCount} unique file(s)."
            : string.Empty;
        if (result.KeptFileCount > 0)
            fileMessage += $" Kept {result.KeptFileCount} file(s) that a character is still wearing.";
        Notify.Success("History entry deleted." + fileMessage);
    }
}
