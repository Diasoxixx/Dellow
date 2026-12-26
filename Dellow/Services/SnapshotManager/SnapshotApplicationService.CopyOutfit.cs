using Dalamud.Game.ClientState.Objects.SubKinds;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotApplicationService
{
    private enum OutfitAccess
    {
        None,

        /// <summary> Not changed by another plugin, so only what Glamourer shares without a key is read. </summary>
        Unlocked,

        /// <summary> Read from Glamourer and Penumbra, like a snapshot with live data. </summary>
        Live,

        /// <summary> Read from the sync plugin, like a normal snapshot of a paired player. </summary>
        Mare
    }

    private sealed record CapturedOutfit(string Glamourer, string Manipulations, Lazy<Dictionary<string, string>> Paths,
        SnapshotData? MareData);

    public async Task<bool> CopyOutfitAsync(ICharacter source, string sourceName, ICharacter target, string targetName)
    {
        var (loadTarget, objIdx, outfit) = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            // The memory of an actor that left may not be read, not even for its index.
            if (!Svc.Objects.Any(item => item.Address == source.Address)
                || !Svc.Objects.Any(item => item.Address == target.Address))
                return (null, 0, null);

            var index = (int)target.ObjectIndex;
            return (FindLoadTarget(target, index), index, CaptureOutfit(source));
        }).ConfigureAwait(false);
        if (loadTarget == null)
        {
            Notify.Error("Could not copy the outfit: One of the actors is no longer there.");
            return false;
        }

        if (outfit == null)
        {
            Notify.Error(
                $"Could not copy the outfit of {sourceName}. Dellow can only read the outfits of players that you could also save a look of.");
            return false;
        }

        var currentGlamourer = GetCurrentGlamourerState(objIdx);
        if (!SnapshotMixer.TryMixIntoCurrentDesign(outfit.Glamourer, currentGlamourer, SnapshotLookPart.Outfit,
                out var design))
        {
            Notify.Error($"Could not copy the outfit: Glamourer did not return the looks of {sourceName} and {targetName}.");
            return false;
        }

        var paths = outfit.MareData == null ? outfit.Paths.Value : ResolveMarePaths(outfit.MareData, outfit.Paths.Value);
        var outfitMayNotFit = OutfitMayNotFit(outfit.Glamourer, currentGlamourer, paths);
        var manipulations = outfit.Manipulations;
        if (!TryKeepCurrentMods(objIdx, SnapshotLookPart.Outfit, ref paths, ref manipulations))
        {
            Notify.Error("Could not copy the outfit: The mod settings of the actors could not be combined.");
            return false;
        }

        var plan = new SnapshotLoadPlan(design, null, paths, manipulations,
            true, false, 0, string.Empty, null, null, true, outfitMayNotFit);
        if (!await ApplyLoadPlanAsync(target, objIdx, loadTarget, plan, "copy the outfit").ConfigureAwait(false))
            return false;

        Notify.Success($"Copied the outfit of {sourceName} onto {targetName}.");
        if (outfitMayNotFit)
            NotifyOutfitMayNotFit(targetName);
        return true;
    }

    private static void NotifyOutfitMayNotFit(string targetName)
        => Notify.Warning(
            $"The outfit was made for another race or gender than {targetName}. Modded gear without a version for them shows the normal game model.");

    private static bool OutfitMayNotFit(string glamourerString, string currentGlamourerString,
        Dictionary<string, string> moddedPaths)
        => SnapshotMixer.HasOutfitMods(moddedPaths)
           && SnapshotMixer.UseDifferentGearModels(glamourerString, currentGlamourerString);

    private string GetCurrentGlamourerState(int objIdx)
        => Svc.Framework.RunOnFrameworkThread(() => Svc.Objects[objIdx] is ICharacter character
            ? _ipcManager.GetGlamourerState(character)
            : string.Empty).GetAwaiter().GetResult();

    /// <summary> Returns null if the outfit may not be read. Only for the main thread. </summary>
    private CapturedOutfit? CaptureOutfit(ICharacter source)
    {
        var access = GetOutfitAccess(source);
        if (access == OutfitAccess.None)
            return null;

        if (access == OutfitAccess.Mare)
        {
            var original = FindOriginal(source)!;
            return _mareSnapshotDataBuilder.BuildFromMare(original) is { } data
                ? new CapturedOutfit(data.Glamourer, data.Manipulation, GetCurrentModdedPaths(original.ObjectIndex),
                    data)
                : null;
        }

        return new CapturedOutfit(access == OutfitAccess.Unlocked
                ? _ipcManager.GetUnlockedGlamourerState(source)
                : _ipcManager.GetGlamourerState(source),
            _ipcManager.GetMetaManipulations(source.ObjectIndex), GetCurrentModdedPaths(source.ObjectIndex), null);
    }

    /// <summary>
    /// Follows the rules for saving snapshots. GPose only has copies of the players, so those are checked with the
    /// player they were made from. Only for the main thread.
    /// </summary>
    private OutfitAccess GetOutfitAccess(ICharacter source)
    {
        // The collection of a loaded look belongs to Dellow, so it does not tell where the outfit came from.
        if (_activeSnapshotManager.GetSnapshotForCharacter(source) is { } activeSnapshot)
            return activeSnapshot.IsOutfitReadable ? OutfitAccess.Live : OutfitAccess.None;

        if (source.ObjectIndex == ObjectIndex.GPosePlayer.Index || source.Address == Player.Object?.Address)
            return OutfitAccess.Live;

        if (FindOriginal(source) is { } original && _ipcManager.IsMarePairedAddress(original.Address))
            return _configuration.UseLiveSnapshotData ? OutfitAccess.Live : OutfitAccess.Mare;

        if (!_ipcManager.PenumbraHasTemporaryCollection(source.ObjectIndex))
            return OutfitAccess.Unlocked;

        return _configuration is { UseLiveSnapshotData: true, IncludeVisibleTempCollectionActors: true }
            ? OutfitAccess.Live
            : OutfitAccess.None;
    }

    private static ICharacter? FindOriginal(ICharacter source)
    {
        if (source.ObjectIndex < ObjectIndex.GPosePlayer.Index)
            return source;

        return Svc.Objects
            .Where(item => item.ObjectIndex < ObjectIndex.GPosePlayer.Index)
            .OfType<IPlayerCharacter>()
            .FirstOrDefault(item => item.Name.TextValue == source.Name.TextValue
                                    && (source is not IPlayerCharacter player
                                        || player.HomeWorld.RowId == item.HomeWorld.RowId));
    }

    private Dictionary<string, string> ResolveMarePaths(SnapshotData data, Dictionary<string, string> currentPaths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cachePaths = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, hash) in data.FileReplacements)
        {
            if (!cachePaths.TryGetValue(hash, out var filePath))
            {
                filePath = _ipcManager.GetMareFileCachePath(hash);
                cachePaths[hash] = filePath;
            }

            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                result[gamePath] = filePath;
            else if (currentPaths.TryGetValue(gamePath, out var currentPath))
                result[gamePath] = currentPath;
        }

        foreach (var (gamePath, swapPath) in data.FileSwaps)
            result[gamePath] = swapPath;

        return result;
    }
}
