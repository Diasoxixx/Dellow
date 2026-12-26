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
        DrawSaveButton(new Vector2(ImGui.GetContentRegionAvail().X, saveHeight));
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
                _snapshotSaveTask == null ? FontAwesomeIcon.Camera : null,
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
    private void SaveLookOf(ICharacter charToSnap, bool isAutomatic = false)
    {
        var isLocalPlayer = Player.Object != null && charToSnap.Address == Player.Object.Address;
        var actorDisplayName = GetActorDisplayName(charToSnap);
        var picture = StartAutomaticPicture(charToSnap);
        if (!isAutomatic)
            Notify.Info($"Saving the look of {actorDisplayName} in the background...");
        _snapshotSaveTask = _dellow.ExecuteTrackedTask("Saving look", async task =>
        {
            try
            {
                var updatedSnapshotPath = await _snapshotFileService.UpdateSnapshotAsync(charToSnap, isLocalPlayer,
                    task.Report);
                if (picture != null && updatedSnapshotPath != null)
                {
                    await SaveAutomaticPictureAsync(updatedSnapshotPath, picture).ConfigureAwait(false);
                    picture = null;
                }

                _dellow.QueueAction(() =>
                {
                    _snapshotSaveTask = null;
                    if (updatedSnapshotPath != null)
                        _dellow.InvokeSnapshotsUpdated();
                });
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Failed to capture snapshot for {actorDisplayName}: {ex}");
                _dellow.QueueAction(() =>
                {
                    _snapshotSaveTask = null;
                    Notify.Error($"Could not save the look of {actorDisplayName}.\n{ex.Message}");
                });
            }
            finally
            {
                if (picture != null)
                    SnapshotPreviewService.Discard(picture);
            }
        });
    }
}
