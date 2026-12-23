using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void DrawPlayerFilter()
    {
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(width);
        if (Im.Input.Text("##playerFilter", ref _playerFilter, "Filter Players..."))
        {
            _playerFilterLower = _playerFilter.ToLowerInvariant();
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
            ApplySelectableSelection(selectablePlayer, row.Label, selectablePlayer.ObjectIndex, isSelected);
        }
        else if (row.IsLightless)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.LightlessSync);
            ApplySelectableSelection(selectablePlayer, row.Label, selectablePlayer.ObjectIndex, isSelected);
        }
        else if (row.IsPlayerSync)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.PlayerSync);
            ApplySelectableSelection(selectablePlayer, row.Label, selectablePlayer.ObjectIndex, isSelected);
        }
        else if (row.IsLaci)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, MareForkColors.LaciSynchroni);
            ApplySelectableSelection(selectablePlayer, row.Label, selectablePlayer.ObjectIndex, isSelected);
        }
        else
        {
            ApplySelectableSelection(selectablePlayer, row.Label, selectablePlayer.ObjectIndex, isSelected);
        }
    }

    private void ApplySelectableSelection(ICharacter selectablePlayer, string label, int objIdx, bool isSelected)
    {
        if (!Im.Selectable(label, isSelected))
            return;

        if (isSelected)
        {
            ClearSelectedActorState();
            return;
        }

        _objIdxSelected = objIdx;
        _selectedActorAddress = selectablePlayer.Address;
        UpdateSelectedActorStateIfNeeded(true);
    }


    private void DrawPlayerSelector()
    {
        using var group = ImRaii.Group();
        DrawPlayerFilter();
        var rows = GetVisibleActorRows();

        var buttonHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y;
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
            }
        }

        var (buttonText, tooltipText, isButtonDisabled) = GetSnapshotButtonState();
        var (lockIcon, lockTooltip, isLockDisabled) = GetLockButtonState();

        var lockButtonSize = new Vector2(ImGui.GetFrameHeight(), 0);
        var spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        var saveButtonWidth = ImGui.GetContentRegionAvail().X - lockButtonSize.X - spacing;
        var saveButtonSize = new Vector2(saveButtonWidth, 0);

        var saveButtonTopLeft = ImGui.GetCursorScreenPos();
        if (PluginUtil.IsInGpose() && _snapshotSaveTask == null)
        {
            DrawCopyOutfitButton(saveButtonSize);
        }
        else if (
            UiHelpers.ButtonEx(
                buttonText,
                tooltipText,
                saveButtonSize,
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
                var charToSnap = selectedActor;
                var isLocalPlayer = Player.Object != null && charToSnap.Address == Player.Object.Address;
                var actorDisplayName = GetActorDisplayName(charToSnap);
                var picture = StartAutomaticPicture(charToSnap);
                Notify.Info($"Snapshotting {actorDisplayName} in the background...");
                _snapshotSaveTask = _dellow.ExecuteTrackedTask("Saving snapshot", async task =>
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
                            Notify.Error($"Failed to snapshot {actorDisplayName}.\n{ex.Message}");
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

        if (_snapshotSaveTask != null)
            UiHelpers.DrawLoadingCircle(saveButtonTopLeft + ImGui.GetStyle().FramePadding,
                ImGui.GetTextLineHeight(), _snapshotSaveTask.Progress);

        ImGui.SameLine(0, spacing);
        if (UiHelpers.IconButton(lockIcon, lockTooltip, lockButtonSize, isLockDisabled))
        {
            if (_isActorLockedByDellow && TryGetSelectedActor(out var selectedActor))
            {
                var isCurrentlyLocked = _activeSnapshotManager.IsActorGlamourerLocked(selectedActor);
                if (isCurrentlyLocked)
                    _activeSnapshotManager.UnlockActorGlamourer(selectedActor);
                else
                    _activeSnapshotManager.LockActorGlamourer(selectedActor);
            }
        }
    }
}
