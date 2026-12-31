using Dellow.Common;
using ECommons.GameHelpers;
using Newtonsoft.Json.Linq;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotApplicationService
{
    public Task<bool> ApplyDesignToSelfAsync(string glamourerString, SnapshotLookPart part, string lookName)
        => part == SnapshotLookPart.Outfit
            ? ApplyGearToSelfAsync(glamourerString, lookName)
            : RunForSelfAsync("change your Glamourer look", player =>
            {
                var design = MixIntoOwnDesign(glamourerString, _ipcManager.GetGlamourerState(player), part);
                ChangeOwnDesign(player, design);
                NotifyOwnDesign(player, "customizations", lookName);
            });

    /// <summary>
    /// Glamourer can lose or mix up advanced dyes that are applied while the old ones are still there and the gear is still
    /// loading. So the gear is put on without any first, and gets its dyes when the game shows it.
    /// </summary>
    private async Task<bool> ApplyGearToSelfAsync(string glamourerString, string lookName)
    {
        const string action = "change your Glamourer look";
        var (current, design, hasDyes, index, address) = (string.Empty, string.Empty, false, 0, nint.Zero);
        var isChanged = await RunForSelfAsync(action, player =>
        {
            current = _ipcManager.GetGlamourerState(player);
            design = MixIntoOwnDesign(glamourerString, current, SnapshotLookPart.Outfit);
            var withoutDyes = SnapshotMixer.TakeOffDyes(design, current, out hasDyes);
            (index, address) = (player.ObjectIndex, player.Address);
            ChangeOwnDesign(player, withoutDyes);
            // Glamourer does not draw gear again that only lost its advanced dyes.
            _ipcManager.PenumbraRedraw(index);
            if (!hasDyes)
                NotifyOwnDesign(player, "gear", lookName);
        }).ConfigureAwait(false);
        if (!isChanged || !hasDyes)
            return isChanged;

        await WaitForRedrawAsync(index, address).ConfigureAwait(false);
        return await RunForSelfAsync(action, player =>
        {
            try
            {
                ChangeOwnDesign(player, design);
            }
            catch
            {
                _ipcManager.ChangeGlamourerState(current, player, GetOwnKey(player));
                throw;
            }

            NotifyOwnDesign(player, "gear", lookName);
        }).ConfigureAwait(false);
    }

    private static string MixIntoOwnDesign(string glamourerString, string current, SnapshotLookPart part)
        => SnapshotMixer.TryMixIntoCurrentDesign(glamourerString, current, part, out var design)
            ? design
            : throw new InvalidDataException("Glamourer has no complete look for this version or for your character.");

    private void ChangeOwnDesign(ICharacter player, string design)
    {
        if (!_ipcManager.ChangeGlamourerState(design, player, GetOwnKey(player)))
            throw new InvalidOperationException("Glamourer did not accept the design. Another plugin may have locked your look.");
    }

    /// <summary> Without this key, Glamourer does not change a character that wears a look of Dellow. </summary>
    private uint GetOwnKey(ICharacter player)
        => _activeSnapshotManager.IsActorLockedByDellow(player) ? Constants.GlamourerLockKey : 0;

    private void NotifyOwnDesign(ICharacter player, string name, string lookName)
        => Notify.Success($"Your Glamourer look now has the {name} of '{lookName}'."
                          + (_activeSnapshotManager.IsActorLockedByDellow(player)
                              ? "\nIt goes away when you take off the look that you are wearing from Dellow."
                              : string.Empty));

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
