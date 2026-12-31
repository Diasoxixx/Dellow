using Dellow.Common;
using ECommons.GameHelpers;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Structs;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotApplicationService
{
    public Task<bool> ApplyDesignToSelfAsync(string snapshotPath, GlamourerHistoryEntry entry, SnapshotLookPart part)
        => part == SnapshotLookPart.Outfit
            ? ApplyGearToSelfAsync(snapshotPath, entry)
            : RunForSelfAsync("change your Glamourer look", player =>
            {
                var design = MixIntoOwnDesign(entry.GlamourerString, _ipcManager.GetGlamourerState(player), part);
                ChangeOwnDesign(player, design);
                NotifyOwnDesign(player, "customizations", Path.GetFileName(snapshotPath));
            });

    /// <summary>
    /// Glamourer mixes new advanced dyes with the ones that are still there. So all of them are reset first, and the gear is
    /// pasted when the game shows that, like users do it by hand.
    /// </summary>
    private async Task<bool> ApplyGearToSelfAsync(string snapshotPath, GlamourerHistoryEntry entry)
    {
        const string action = "change your Glamourer look";
        const int maximumTries = 3;
        var lookName = Path.GetFileName(snapshotPath);
        var game = GameRaceData.FromGame();
        var materials = await ReadWornMaterialsAsync(game, snapshotPath, entry).ConfigureAwait(false);
        var fit = FitDyes(entry.GlamourerString, materials, [], game);
        var (current, missing) = (string.Empty, 0);
        for (var attempt = 1; attempt <= maximumTries; ++attempt)
        {
            if (!await RunForSelfAsync(action, player =>
                {
                    if (current.Length == 0)
                        current = _ipcManager.GetGlamourerState(player);
                    ResetOwnDyes(player, fit.Design);
                }).ConfigureAwait(false))
                return false;

            await WaitForOwnRedrawAsync().ConfigureAwait(false);
            if (!await RunForSelfAsync(action, player => PutOnOwnGear(player, fit.Design, current)).ConfigureAwait(false))
                return false;

            await WaitForOwnRedrawAsync().ConfigureAwait(false);
            var state = string.Empty;
            var files = new Dictionary<string, HashSet<string>>();
            if (!await RunForSelfAsync(action, player =>
                {
                    state = _ipcManager.GetGlamourerState(player);
                    files = _ipcManager.PenumbraGetGameObjectResourcePaths((GetShownSelf() ?? player).ObjectIndex);
                }).ConfigureAwait(false))
                return false;

            (var count, missing) = SnapshotMixer.CompareDyes(fit.Design, state);
            // Now that the gear is on, its own models are known.
            var isFirst = attempt == 1;
            var next = isFirst ? FitDyes(entry.GlamourerString, materials, files, game) : fit;
            PluginLog.Information($"Own gear: try {attempt} applied {count - missing} of {count} advanced dyes. {next.LeftOut} are for "
                                  + $"materials that are not there, {next.Moved} have to move. "
                                  + $"Other mods: {(next.Different.Count > 0 ? string.Join(", ", next.Different) : "none")}.");
            var isDone = missing == 0 && (!isFirst || next.Moved == 0);
            fit = next;
            if (isDone)
                break;
        }

        return await RunForSelfAsync(action, player =>
        {
            NotifyOwnDesign(player, "gear", lookName);
            if (missing > 0)
                Notify.Warning($"Glamourer did not keep {missing} advanced dye(s) of '{lookName}'.");
            if (fit.Different.Count > 0)
                Notify.Warning($"You have other mods than '{lookName}' for: {string.Join(", ", fit.Different)}.\nSo their colors can look "
                               + "different. Outfit only, in the history of the look, also brings its mods.");
        }).ConfigureAwait(false);
    }

    private void ResetOwnDyes(ICharacter player, string design)
    {
        var before = _ipcManager.GetGlamourerState(player);
        var isReset = _ipcManager.ResetGlamourerAdvancedDyes(player);
        if (!isReset)
        {
            ChangeOwnDesign(player, SnapshotMixer.TakeOffDyes(MixIntoOwnDesign(design, before, SnapshotLookPart.Outfit), before, out _));
            // Glamourer does not draw gear again that only lost its advanced dyes.
            _ipcManager.PenumbraRedraw(player.ObjectIndex);
        }

        PluginLog.Information($"Own gear: had {CountDyes(before)} advanced dyes, reset by {(isReset ? "Glamourer" : "the design")}, "
                              + $"{CountDyes(_ipcManager.GetGlamourerState(player))} are left.");

        static int CountDyes(string state)
            => SnapshotMixer.CompareDyes(state, state).Count;
    }

    /// <param name="previous"> What the character had before, for the case that Glamourer does not accept the design. </param>
    private void PutOnOwnGear(ICharacter player, string design, string previous)
    {
        if (_ipcManager.PasteGlamourerGear(design, player))
        {
            PluginLog.Information("Own gear: pasted by Glamourer.");
            return;
        }

        try
        {
            ChangeOwnDesign(player, MixIntoOwnDesign(design, _ipcManager.GetGlamourerState(player), SnapshotLookPart.Outfit));
            PluginLog.Information("Own gear: applied as a design.");
        }
        catch
        {
            _ipcManager.ChangeGlamourerState(previous, player, GetOwnKey(player));
            throw;
        }
    }

    /// <summary> Without them, the dyes are used the way they are. </summary>
    private async Task<IReadOnlyList<WornMaterial>> ReadWornMaterialsAsync(GameRaceData game, string snapshotPath, GlamourerHistoryEntry entry)
    {
        try
        {
            var reader = await SnapshotModelReader.OpenAsync(game, _changedItemService, snapshotPath, entry).ConfigureAwait(false);
            return reader.GetWornMaterials();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"The gear of the look could not be read: {ex}");
            return [];
        }
    }

    private static (string Design, int LeftOut, int Moved, IReadOnlyList<string> Different) FitDyes(string design,
        IReadOnlyList<WornMaterial> materials, Dictionary<string, HashSet<string>> ownFiles, GameRaceData game)
    {
        try
        {
            if (GlamourerDesignUtil.TryDecodeDesignJson(design, out var json) && json != null)
            {
                var fit = GearDyeFitter.Fit(json, materials, ownFiles,
                    file => Path.IsPathRooted(file) ? File.ReadAllBytes(file) : game.ReadFile(file.Replace('\\', '/')));
                if (GlamourerDesignUtil.TryEncodeDesignJson(fit.Design, out var fitting))
                    return (fitting, fit.LeftOut, fit.Moved, fit.Different);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"The advanced dyes could not be compared with the gear: {ex}");
        }

        return (design, 0, 0, []);
    }

    /// <summary> In GPose, the character there is shown and redrawn instead of the one in the world. </summary>
    private static IGameObject? GetShownSelf()
        => (PluginUtil.IsInGpose() ? Svc.Objects[ObjectIndex.GPosePlayer.Index] : null) ?? Player.Object;

    private static async Task WaitForOwnRedrawAsync()
    {
        var (index, address) = await GameThread.RunAsync(() =>
        {
            var shown = GetShownSelf();
            return ((int)(shown?.ObjectIndex ?? 0), shown?.Address ?? nint.Zero);
        }).ConfigureAwait(false);
        await Task.Delay(RedrawCheckInterval).ConfigureAwait(false);
        await WaitForRedrawAsync(index, address).ConfigureAwait(false);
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
