using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawPlayerFilter()
    {
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(width);
        if (Im.Input.Text("##playerFilter", ref _playerFilter, "Search people..."))
        {
            _playerFilterLower = _playerFilter.Trim().ToLowerInvariant();
            _actorFilterDirty = true;
        }
    }


    private void DrawSelectable(ActorRow row)
    {
        var selectablePlayer = row.Actor;
        if (!selectablePlayer.IsValid())
            return;

        var isSelected = _selectedActorAddress == selectablePlayer.Address;

        if (row.IsSnowcloak)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.Snowcloak);
            ApplySelectableSelection(selectablePlayer, row.Label, row.ObjectIndex, isSelected);
        }
        else if (row.IsLightless)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.LightlessSync);
            ApplySelectableSelection(selectablePlayer, row.Label, row.ObjectIndex, isSelected);
        }
        else if (row.IsPlayerSync)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.PlayerSync);
            ApplySelectableSelection(selectablePlayer, row.Label, row.ObjectIndex, isSelected);
        }
        else if (row.IsLaci)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.LaciSynchroni);
            ApplySelectableSelection(selectablePlayer, row.Label, row.ObjectIndex, isSelected);
        }
        else
        {
            ApplySelectableSelection(selectablePlayer, row.Label, row.ObjectIndex, isSelected);
        }
    }

    private void ApplySelectableSelection(ICharacter selectablePlayer, string label, int objIdx, bool isSelected)
    {
        var isClicked = Im.Selectable(label, isSelected);
        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover((ImGui.CalcTextSize(label).X > ImGui.GetContentRegionAvail().X ? $"{label}\n" : string.Empty)
                               + "Click with the right mouse button to see what you can do with them.");
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            OpenPersonMenu(selectablePlayer, objIdx);
        if (!isClicked)
            return;

        // Without anyone selected, the own character is selected again right away.
        if (isSelected)
            return;

        SelectActor(objIdx, selectablePlayer.Address);
        UpdateSelectedActorStateIfNeeded(true);
    }


    private void DrawPlayerSelector()
    {
        using var group = ImRaii.Group();
        DrawPlayerFilter();
        var rows = GetVisibleActorRows();

        var saveHeight = 42f * ImGuiHelpers.GlobalScale;
        var buttonHeight = ImGui.GetFrameHeightWithSpacing() * 2f + saveHeight + ImGui.GetStyle().ItemSpacing.Y;
        var listHeight = ImGui.GetContentRegionAvail().Y - buttonHeight;

        using (
            var child = ImRaii.Child(
                "ActorList",
                new Vector2(ImGui.GetContentRegionAvail().X, listHeight),
                false
            )
        )
        {
            if (child)
            {
                if (rows.Count > 0)
                {
                    var lineHeight = ImGui.GetTextLineHeightWithSpacing();
                    using var clipper = new Im.ListClipper(rows.Count, lineHeight);
                    foreach (var i in clipper)
                        DrawSelectable(rows[i]);
                }
                else if (_useFilteredActorRows)
                {
                    AlbumUi.DrawMessage("Nobody here has this name.");
                }
            }
        }

        DrawPersonMenu();
        DrawSaveButtons(new Vector2(ImGui.GetContentRegionAvail().X, saveHeight));
        DrawSaveAsNewPopup();
        DrawViewPersonButton();
        DrawLockButton();
    }

    private void DrawLockButton()
    {
        var (icon, tooltip, isDisabled) = GetLockButtonState();
        if (!AlbumUi.Button("Lock the look", icon, tooltip, new Vector2(ImGui.GetContentRegionAvail().X, 0f), disabled: isDisabled)
            || !_isActorLockedByDellow || !TryGetSelectedActor(out var selectedActor))
            return;

        if (_activeSnapshotManager.IsActorGlamourerLocked(selectedActor))
            _activeSnapshotManager.UnlockActorGlamourer(selectedActor);
        else
            _activeSnapshotManager.LockActorGlamourer(selectedActor);
    }

    private void DrawSaveButtons(Vector2 size)
    {
        if (PluginUtil.IsInGpose())
        {
            DrawSaveButton(size);
            return;
        }

        var newWidth = 34f * ImGuiHelpers.GlobalScale;
        DrawSaveButton(size with { X = size.X - newWidth - ImGui.GetStyle().ItemSpacing.X });
        ImGui.SameLine();
        var (_, tooltip, isDisabled) = GetSnapshotButtonState();
        if (AlbumUi.Button("##SaveAsNew", FontAwesomeIcon.Plus, isDisabled ? tooltip : SaveAsNewTooltip, size with { X = newWidth }, disabled: isDisabled)
            && TryGetSelectedActor(out var person))
            OpenSaveAsNew(person);
    }

    /// <summary> Saves the look of the selected person. </summary>
    private void DrawSaveButton(Vector2 size)
    {
        var (buttonText, tooltipText, isButtonDisabled) = GetSnapshotButtonState();
        var topLeft = ImGui.GetCursorScreenPos();
        if (PluginUtil.IsInGpose() && _snapshotSaveTask == null)
        {
            DrawCopyOutfitButton(size);
        }
        else if (
            AlbumUi.Button(
                $"{buttonText}##Save",
                // The words are more important if there is no room for both.
                _snapshotSaveTask == null && AlbumUi.GetButtonWidth(buttonText, FontAwesomeIcon.Camera) <= size.X ? FontAwesomeIcon.Camera : null,
                tooltipText,
                size,
                AlbumButton.Primary,
                isButtonDisabled
            )
        )
        {
            if (!TryGetSelectedActor(out var selectedActor))
            {
                ClearSelectedActorState();
            }
            else
            {
                SaveLookOf(selectedActor);
            }
        }

        if (_snapshotSaveTask != null)
            UiHelpers.DrawLoadingCircle(
                topLeft + new Vector2(size.Y - ImGui.GetTextLineHeight()) / 2f,
                ImGui.GetTextLineHeight(), _snapshotSaveTask.Progress);
    }

    /// <param name="isAutomatic"> Whether nobody asked for it right now. </param>
    /// <param name="onSaved"> Gets the path of the look on the main thread. </param>
    /// <param name="note"> Written into the new look. </param>
    private void SaveLookOf(ICharacter charToSnap, bool isAutomatic = false, LookSaveRequest? request = null, Action<string>? onSaved = null,
        Action? onFailed = null, string? note = null)
    {
        var isLocalPlayer = Player.Object != null && charToSnap.Address == Player.Object.Address;
        var actorDisplayName = GetActorDisplayName(charToSnap);
        if (!isAutomatic)
            Notify.Info($"Saving the look of {actorDisplayName} in the background...");
        request ??= new LookSaveRequest();
        _snapshotSaveTask = _dellow.ExecuteTrackedTask("Saving look", async task =>
        {
            try
            {
                var updatedSnapshotPath = await _snapshotFileService.UpdateSnapshotAsync(charToSnap, isLocalPlayer,
                    task.Report, request);
                if (updatedSnapshotPath != null && !string.IsNullOrWhiteSpace(note))
                    WriteNoteOfSaved(updatedSnapshotPath, note);
                if (request.Missing is { } missing)
                    _ = _lateLookFiles.WaitForAsync(missing);
                if (updatedSnapshotPath != null && _dellow.Configuration.TakePictureWhenSaving)
                    _dellow.SyncedLookPhotographer.AddOfSaved(updatedSnapshotPath);

                _dellow.QueueAction(() =>
                {
                    _snapshotSaveTask = null;
                    if (updatedSnapshotPath == null)
                    {
                        onFailed?.Invoke();
                        return;
                    }

                    onSaved?.Invoke(updatedSnapshotPath);
                    _dellow.InvokeSnapshotsUpdated();
                });
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Failed to capture snapshot for {actorDisplayName}: {ex}");
                _dellow.QueueAction(() =>
                {
                    _snapshotSaveTask = null;
                    onFailed?.Invoke();
                    Notify.Error($"Could not save the look of {actorDisplayName}.\n{ex.Message}");
                });
            }
        });
    }

    private static void WriteNoteOfSaved(string path, string note)
    {
        try
        {
            LookNotes.Write(path, note);
        }
        catch (Exception ex)
        {
            // The look itself is there.
            PluginLog.Error($"Could not save the note of '{path}': {ex}");
            Notify.Warning($"The look is saved, but not its note.\n{ex.Message}");
        }
    }

    /// <summary> A friend's look has files now that were missing when it was saved. </summary>
    private void OnLookCompleted(string path)
        => _dellow.QueueAction(() =>
        {
            if (!Directory.Exists(path))
                return;

            Notify.Success($"The missing files of '{Path.GetFileName(path)}' have arrived. The look is complete now.");
            if (_dellow.Configuration.TakePictureWhenSaving)
                _dellow.SyncedLookPhotographer.AddOfSaved(path);
            _dellow.InvokeSnapshotsUpdated();
        });
}
