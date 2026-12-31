using Dellow.Common;
using ECommons.GameHelpers;
using Newtonsoft.Json.Linq;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotApplicationService
{
    public Task<bool> ApplyDesignToSelfAsync(string glamourerString, SnapshotLookPart part, string lookName)
        => RunForSelfAsync("change your Glamourer look", player =>
        {
            var current = _ipcManager.GetGlamourerState(player);
            if (!SnapshotMixer.TryMixIntoCurrentDesign(glamourerString, current, part, out var design))
                throw new InvalidDataException("Glamourer has no complete look for this version or for your character.");

            design = SnapshotMixer.RemoveOldDyes(design, current, out var hasRemovedDyes);
            // Without this key, Glamourer does not change a character that wears a look of Dellow.
            var isWearingLook = _activeSnapshotManager.IsActorLockedByDellow(player);
            var key = isWearingLook ? Constants.GlamourerLockKey : 0;
            // Glamourer mixes new advanced dyes with the ones that are still there, so all of them are reset first.
            var hasReset = part == SnapshotLookPart.Outfit && SnapshotMixer.TakeOffDyes(current) is { } withoutDyes
                           && _ipcManager.ChangeGlamourerState(withoutDyes, player, key);
            if (!_ipcManager.ChangeGlamourerState(design, player, key))
            {
                if (hasReset)
                    _ipcManager.ChangeGlamourerState(current, player, key);
                throw new InvalidOperationException("Glamourer did not accept the design. Another plugin may have locked your look.");
            }

            // Glamourer does not draw gear again that only lost its advanced dyes.
            if (hasRemovedDyes)
                _ipcManager.PenumbraRedraw(player.ObjectIndex);

            var name = part == SnapshotLookPart.Outfit ? "gear" : "customizations";
            Notify.Success($"Your Glamourer look now has the {name} of '{lookName}'."
                           + (isWearingLook ? "\nIt goes away when you take off the look that you are wearing from Dellow." : string.Empty));
        });

    public Task<bool> AddCustomizePlusProfileToSelfAsync(CustomizeHistoryEntry entry, string lookName)
        => RunForSelfAsync("add the Customize+ profile", player =>
        {
            if (!_ipcManager.IsCustomizePlusAvailable())
                throw new InvalidOperationException("Customize+ is not available.");
            if (!CustomizePlusUtil.TryNormalizeIpcProfileJson(CustomizePlusUtil.GetProfileJson(entry), out var profileJson))
                throw new InvalidDataException("The profile could not be read.");

            var isNew = _ipcManager.AddCustomizePlusProfileToPlayer(profileJson, lookName);
            // The profile of a look that is worn from Dellow would stay in front of all others.
            _ipcManager.ClearCustomizePlusTemporaryProfile(player.ObjectIndex);
            Notify.Success(isNew
                ? $"Added the profile '{lookName}' to Customize+ and turned it on for you."
                : $"Turned the profile '{lookName}' on again in Customize+.");
        });

    private static async Task<bool> RunForSelfAsync(string action, Action<ICharacter> change)
    {
        try
        {
            await GameThread.RunAsync(() =>
            {
                if (Player.Object is not { } player || !player.IsValid())
                    throw new InvalidOperationException("Your character is not in the game.");

                change(player);
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Notify.Error($"Could not {action}: {ex.Message}");
            PluginLog.Error($"Could not {action}: {ex}");
            return false;
        }
    }
}
