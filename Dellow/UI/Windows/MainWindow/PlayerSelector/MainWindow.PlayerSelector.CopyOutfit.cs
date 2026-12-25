namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string CopyOutfitPopupId = "CopyOutfitPopup";

    /// <summary> Takes the place of the save button in GPose, where saving is not possible. </summary>
    private void DrawCopyOutfitButton(Vector2 size)
    {
        var hasSource = TryGetSelectedActor(out var source);
        var tooltip = _isSnapshotLoadInProgress
            ? "Another look is being loaded..."
            : hasSource
                ? $"Put the current outfit of {GetActorDisplayName(source)} onto your character or another actor.\nTheir face, hair and body stay the same."
                : "Select the actor that wears the outfit first.";
        if (AlbumUi.Button("Copy outfit to...", FontAwesomeIcon.Tshirt, tooltip, size, AlbumButton.Primary,
                !hasSource || _isSnapshotLoadInProgress))
            ImGui.OpenPopup(CopyOutfitPopupId);

        using var popup = ImRaii.Popup(CopyOutfitPopupId);
        if (!popup || !hasSource)
            return;

        var hasTarget = false;
        // The list may be a moment old, and the memory of an actor that left may not be read.
        var addresses = Svc.Objects.Select(item => item.Address).ToHashSet();
        foreach (var row in _cachedActorRows)
        {
            if (row.Actor.Address == source.Address || !addresses.Contains(row.Actor.Address)
                || !_actorService.IsPerson(row.Actor))
                continue;

            hasTarget = true;
            using var id = ImRaii.PushId(row.Actor.ObjectIndex);
            if (ImGui.Selectable(row.Label) && !_isSnapshotLoadInProgress)
                CopyOutfit(source, row.Actor);
        }

        if (!hasTarget)
            Im.Text("There is no other actor in GPose."u8);
    }

    private void CopyOutfit(ICharacter source, ICharacter target)
    {
        var sourceName = GetActorDisplayName(source);
        var targetName = GetActorDisplayName(target);
        _isSnapshotLoadInProgress = true;
        _dellow.ExecuteTrackedTask("Copying outfit", async _ =>
        {
            try
            {
                await _snapshotApplicationService.CopyOutfitAsync(source, sourceName, target, targetName)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not copy the outfit: {ex.Message}");
                PluginLog.Error($"Failed to copy the outfit of '{sourceName}' onto '{targetName}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _isSnapshotLoadInProgress = false);
            }
        });
    }
}
