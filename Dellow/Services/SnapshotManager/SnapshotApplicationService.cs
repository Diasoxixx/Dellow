using ECommons.GameHelpers;
using Glamourer.Api.Enums;
using Dellow.Common;
using Penumbra.GameData.Structs;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotApplicationService : ISnapshotApplicationService
{
    private readonly IActiveSnapshotManager _activeSnapshotManager;
    private readonly Configuration _configuration;
    private readonly IIpcManager _ipcManager;
    private readonly MareSnapshotDataBuilder _mareSnapshotDataBuilder;
    // Changed characters are normally back within a second or two. The look is applied either way.
    private static readonly TimeSpan RedrawTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RedrawCheckInterval = TimeSpan.FromMilliseconds(100);

    private const string EmptyCustomizePlusProfileJson = "{\"Bones\":{}}";

    public SnapshotApplicationService(IIpcManager ipcManager, IActiveSnapshotManager activeSnapshotManager,
        Configuration configuration)
    {
        _configuration = configuration;
        _mareSnapshotDataBuilder = new MareSnapshotDataBuilder(ipcManager);
        _ipcManager = ipcManager;
        _activeSnapshotManager = activeSnapshotManager;
    }

    public async Task<bool> LoadSnapshotAsync(
        ICharacter characterApplyTo,
        int objIdx,
        string path,
        GlamourerHistoryEntry? glamourerOverride = null,
        CustomizeHistoryEntry? customizeOverride = null,
        SnapshotLoadComponents loadComponents = SnapshotLoadComponents.All,
        SnapshotLookPart part = SnapshotLookPart.All,
        bool notifySuccess = true
    )
    {
        var target = await Svc.Framework.RunOnFrameworkThread(() => FindLoadTarget(characterApplyTo, objIdx))
            .ConfigureAwait(false);
        if (target == null)
        {
            Notify.Error("Invalid character selected for snapshot loading.");
            return false;
        }

        SnapshotLoadPlan plan;
        try
        {
            if (!TryBuildLoadPlan(path, objIdx, glamourerOverride, customizeOverride, loadComponents, part,
                    target.IsCustomizePlusAvailable, out plan, out var errorMessage))
            {
                Notify.Error(errorMessage);
                return false;
            }
        }
        catch (Exception ex)
        {
            Notify.Error($"Could not load snapshot: {ex.Message}");
            PluginLog.Error($"Failed to build snapshot load plan for '{path}': {ex}");
            return false;
        }

        if (!await ApplyLoadPlanAsync(characterApplyTo, objIdx, target, plan, "load snapshot").ConfigureAwait(false))
            return false;

        var snapshotName = Path.GetFileName(path);
        // Missing blobs are already omitted from the load plan and logged at Debug/Warning.
        // Do not toast about them — load success is enough (e.g. intentionally incomplete Mare captures).
        var loadedPart = part switch
        {
            SnapshotLookPart.Outfit => "the outfit of ",
            SnapshotLookPart.Character => "the character of ",
            _ when loadComponents == SnapshotLoadComponents.Files => "the mods of ",
            _ => string.Empty
        };
        if (notifySuccess)
            Notify.Success($"Loaded {loadedPart}snapshot '{snapshotName}' onto {target.Name}.");

        if (plan.OutfitMayNotFit)
            NotifyOutfitMayNotFit(target.Name);

        return true;
    }

    private async Task<bool> ApplyLoadPlanAsync(ICharacter characterApplyTo, int objIdx, LoadTarget target,
        SnapshotLoadPlan plan, string action)
    {
        var applied = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            // The character may have left, or GPose may have ended, while the files were checked.
            if (FindLoadTarget(characterApplyTo, objIdx) is not { } current || current.Name != target.Name
                || current.IsInGpose != target.IsInGpose)
            {
                Notify.Error($"Could not {action}: The character is no longer there.");
                return false;
            }

            if (ApplyLoadPlan(characterApplyTo, objIdx, current.IsOnLocalPlayer, plan))
                return true;

            Notify.Error($"Could not {action}: Penumbra rejected the temporary collection.");
            return false;
        }).ConfigureAwait(false);
        if (!applied)
            return false;

        await WaitForRedrawAsync(objIdx, characterApplyTo.Address).ConfigureAwait(false);
        return true;
    }

    /// <summary> Returns null if the character is not in the game anymore. Only for the main thread. </summary>
    private LoadTarget? FindLoadTarget(ICharacter character, int objIdx)
    {
        // Compared with the object table first, because the memory of a character that left may not be read.
        if (Svc.Objects[objIdx]?.Address != character.Address || !character.IsValid())
            return null;

        var localPlayer = Player.Object;
        var isOnLocalPlayer = (localPlayer != null && character.ObjectIndex == localPlayer.ObjectIndex) ||
                              character.ObjectIndex == ObjectIndex.GPosePlayer.Index;
        return new LoadTarget(character.Name.TextValue, isOnLocalPlayer, PluginUtil.IsInGpose(),
            _ipcManager.IsCustomizePlusAvailable());
    }

    /// <summary> Waits until the game shows the character, but not longer than a few seconds. </summary>
    internal static async Task WaitForRedrawAsync(int objIdx, nint address)
    {
        var deadline = DateTime.UtcNow + RedrawTimeout;
        do
        {
            await Task.Delay(RedrawCheckInterval).ConfigureAwait(false);
        } while (DateTime.UtcNow < deadline
                 && await Svc.Framework.RunOnFrameworkThread(() => IsBeingDrawn(objIdx, address))
                     .ConfigureAwait(false));
    }

    private static unsafe bool IsBeingDrawn(int objIdx, nint address)
    {
        if (address == nint.Zero || Svc.Objects[objIdx]?.Address != address)
            return false;

        var gameObject = (GameObject*)address;
        var drawObject = (CharacterBase*)gameObject->DrawObject;
        return drawObject == null || gameObject->RenderFlags != 0 || drawObject->HasModelInSlotLoaded != 0
               || drawObject->HasModelFilesInSlotLoaded != 0;
    }

    private bool ApplyLoadPlan(ICharacter characterApplyTo, int objIdx, bool isOnLocalPlayer, SnapshotLoadPlan plan)
    {
        var existingSnapshot = _activeSnapshotManager.GetSnapshotForCharacter(characterApplyTo);
        var isOutfitReadable = plan.ReplacesOutfit || GetOutfitAccess(characterApplyTo) != OutfitAccess.None;
        var penumbraCollectionId = existingSnapshot?.PenumbraCollectionId;
        if (plan.ApplyFiles)
        {
            if (penumbraCollectionId.HasValue &&
                !_ipcManager.PenumbraRemoveTemporaryCollection(penumbraCollectionId.Value))
                return false;

            penumbraCollectionId = null;
            if (plan.ModdedPaths.Any() || !string.IsNullOrEmpty(plan.ResolvedManipulations))
            {
                if (!_ipcManager.PenumbraSetTempMods(characterApplyTo, objIdx,
                        plan.ModdedPaths, plan.ResolvedManipulations, out var collectionId))
                    return false;
                penumbraCollectionId = collectionId;
            }
        }

        _activeSnapshotManager.RemoveAllSnapshotsForCharacter(characterApplyTo);
        Guid? cplusProfileId = null;
        if (plan.CustomizePlusAvailable)
        {
            _ipcManager.ClearCustomizePlusTemporaryProfile(characterApplyTo.ObjectIndex);

            if (!string.IsNullOrEmpty(plan.CustomizeDataToApply))
            {
                string cplusJson;
                try
                {
                    cplusJson = Encoding.UTF8.GetString(Convert.FromBase64String(plan.CustomizeDataToApply));
                }
                catch
                {
                    cplusJson = plan.CustomizeDataToApply;
                }

                if (CustomizePlusUtil.TryNormalizeIpcProfileJson(cplusJson, out var normalizedProfileJson))
                    cplusJson = normalizedProfileJson;

                cplusProfileId = _ipcManager.SetCustomizePlusScale(characterApplyTo.Address, cplusJson);
            }
            else if (isOnLocalPlayer)
            {
                // Apply a temporary empty profile to neutralize local C+ when the snapshot has no C+ data.
                cplusProfileId = _ipcManager.SetCustomizePlusScale(characterApplyTo.Address,
                    EmptyCustomizePlusProfileJson);
            }
        }

        var appliedGlamourerState = false;
        if (!string.IsNullOrEmpty(plan.GlamourerString))
        {
            _ipcManager.ApplyGlamourerState(plan.GlamourerString, characterApplyTo, plan.GlamourerFlags);
            appliedGlamourerState = true;
        }

        var shouldRedraw = plan.ApplyFiles || appliedGlamourerState;
        if (shouldRedraw)
            _ipcManager.PenumbraRedraw(objIdx);

        var hasGlamourerState = appliedGlamourerState || existingSnapshot?.HasGlamourerState == true;
        var isGlamourerLocked = appliedGlamourerState
            ? true
            : existingSnapshot?.IsGlamourerLocked ?? false;
        var finalCplusProfileId = plan.CustomizePlusAvailable
            ? cplusProfileId
            : existingSnapshot?.CustomizePlusProfileId;

        // After loading only a part, the character matches neither the previous nor the new entry.
        var changedLook = plan.ApplyFiles || appliedGlamourerState;
        var appliedCustomizeTracked = plan.CustomizePlusAvailable && plan.AppliedCustomizeTimestamp != null;
        _activeSnapshotManager.AddSnapshot(new ActiveSnapshot(characterApplyTo.ObjectIndex, finalCplusProfileId,
            isOnLocalPlayer, characterApplyTo.Name.TextValue, isGlamourerLocked, penumbraCollectionId,
            hasGlamourerState)
        {
            IsOutfitReadable = isOutfitReadable,
            GlamourerSnapshotPath = changedLook
                ? plan.AppliedGlamourerTimestamp != null ? plan.SnapshotPath : null
                : existingSnapshot?.GlamourerSnapshotPath,
            GlamourerHistoryTimestamp = changedLook
                ? plan.AppliedGlamourerTimestamp
                : existingSnapshot?.GlamourerHistoryTimestamp,
            CustomizeSnapshotPath = plan.CustomizePlusAvailable
                ? appliedCustomizeTracked ? plan.SnapshotPath : null
                : existingSnapshot?.CustomizeSnapshotPath,
            CustomizeHistoryTimestamp = plan.CustomizePlusAvailable
                ? plan.AppliedCustomizeTimestamp
                : existingSnapshot?.CustomizeHistoryTimestamp
        });
        PluginLog.Debug(
            $"Snapshot loaded for index {characterApplyTo.ObjectIndex}. 'IsOnLocalPlayer' flag set to: {isOnLocalPlayer}.");
        return true;
    }

    private bool TryBuildLoadPlan(
        string path,
        int objIdx,
        GlamourerHistoryEntry? glamourerOverride,
        CustomizeHistoryEntry? customizeOverride,
        SnapshotLoadComponents loadComponents,
        SnapshotLookPart part,
        bool isCustomizePlusAvailable,
        out SnapshotLoadPlan plan,
        out string errorMessage)
    {
        plan = null!;
        errorMessage = string.Empty;

        var paths = SnapshotPaths.From(path);
        var snapshotInfo = JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).GetAwaiter().GetResult();
        if (snapshotInfo == null)
        {
            errorMessage = $"Could not load snapshot: {Constants.SnapshotFileName} not found or invalid in {path}";
            return false;
        }

        var glamourerHistory =
            JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile).GetAwaiter().GetResult() ??
            new GlamourerHistory();
        var customizeHistory =
            JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile).GetAwaiter().GetResult() ??
            new CustomizeHistory();

        var applyFiles = loadComponents.HasFlag(SnapshotLoadComponents.Files);
        var applyGlamourer = loadComponents.HasFlag(SnapshotLoadComponents.Glamourer);
        var applyCustomize = loadComponents.HasFlag(SnapshotLoadComponents.CustomizePlus);

        var glamourerToApply = applyGlamourer ? glamourerOverride ?? glamourerHistory.Entries.LastOrDefault() : null;
        var glamourerString = glamourerToApply?.GlamourerString ?? string.Empty;
        if (part != SnapshotLookPart.All && applyGlamourer
                                         && !SnapshotMixer.TryGetPartialDesign(glamourerString, part, out glamourerString))
        {
            errorMessage = "Could not load snapshot: This entry has no complete Glamourer look to take a part from.";
            return false;
        }

        string? customizeDataToApply = null;
        CustomizeHistoryEntry? customizeEntryApplied = null;
        if (applyCustomize)
        {
            if (customizeOverride != null)
            {
                customizeEntryApplied = customizeOverride;
                customizeDataToApply = customizeOverride.CustomizeData;
            }
            else if (applyGlamourer && glamourerToApply != null)
            {
                if (glamourerToApply.CustomizeData != null)
                {
                    customizeDataToApply = glamourerToApply.CustomizeData;
                    customizeEntryApplied =
                        FindCustomizeEntryByData(customizeHistory.Entries, glamourerToApply.CustomizeData);
                }
                else
                {
                    customizeEntryApplied =
                        FindClosestCustomizeEntry(customizeHistory.Entries, glamourerToApply);
                    customizeDataToApply = customizeEntryApplied?.CustomizeData;
                }
            }
            else
            {
                customizeEntryApplied = customizeHistory.Entries.LastOrDefault();
                customizeDataToApply = customizeEntryApplied?.CustomizeData;
            }
        }

        var resolvedFileMap = new Dictionary<string, string>();
        var resolvedFileSwaps = new Dictionary<string, string>();
        var resolvedManipulations = string.Empty;
        if (applyFiles)
        {
            var mapIdToUse = (glamourerToApply ?? glamourerOverride)?.FileMapId ?? snapshotInfo.CurrentFileMapId;
            resolvedFileMap = FileMapUtil.ResolveFileMap(snapshotInfo, mapIdToUse);
            resolvedFileSwaps = FileMapUtil.ResolveFileSwaps(snapshotInfo, mapIdToUse);
            resolvedManipulations = FileMapUtil.ResolveManipulation(snapshotInfo, mapIdToUse);
        }

        var customizePlusAvailable = applyCustomize && isCustomizePlusAvailable;
        var hasAnyData = applyFiles
                         || !string.IsNullOrEmpty(glamourerString)
                         || customizePlusAvailable;
        if (!hasAnyData)
        {
            errorMessage = "Could not load snapshot: No data (files, glamour, C+) to apply.";
            return false;
        }

        var moddedPaths = new Dictionary<string, string>();
        var missingFileCount = 0;
        if (applyFiles && resolvedFileMap.Any())
        {
            var missingGamePaths = new List<string>();
            foreach (var (gamePath, hash) in resolvedFileMap)
            {
                var hashedFilePath = paths.ResolveHashedFilePath(hash, gamePath);

                if (File.Exists(hashedFilePath))
                    moddedPaths[gamePath] = hashedFilePath;
                else
                    missingGamePaths.Add(gamePath);
            }

            if (missingGamePaths.Count > 0)
            {
                missingFileCount = missingGamePaths.Count;
                var loggedPaths = string.Join(", ", missingGamePaths.Take(10));
                var omittedCount = missingGamePaths.Count - Math.Min(missingGamePaths.Count, 10);
                PluginLog.Warning(
                    $"Snapshot '{path}' will be applied without these missing files: {loggedPaths}"
                    + (omittedCount > 0 ? $" (and {omittedCount} more)" : string.Empty));
            }
        }

        if (applyFiles)
            foreach (var (gamePath, swapPath) in resolvedFileSwaps)
                if (!string.IsNullOrWhiteSpace(gamePath) && !string.IsNullOrWhiteSpace(swapPath))
                    moddedPaths[gamePath] = swapPath;

        var outfitMayNotFit = part == SnapshotLookPart.Outfit
                              && OutfitMayNotFit(objIdx, glamourerToApply!.GlamourerString, moddedPaths);
        if (applyFiles && part != SnapshotLookPart.All
                       && !TryKeepCurrentMods(objIdx, part, ref moddedPaths, ref resolvedManipulations))
        {
            errorMessage = "Could not load snapshot: The mod settings could not be combined with the current ones.";
            return false;
        }

        var appliedGlamourerTimestamp = part == SnapshotLookPart.All ? glamourerToApply?.Timestamp : null;
        var glamourerFlags = part switch
        {
            SnapshotLookPart.Outfit => ApplyFlag.Equipment | ApplyFlag.Lock,
            SnapshotLookPart.Character => ApplyFlag.Customization | ApplyFlag.Lock,
            _ => ApplyFlagEx.StateDefault
        };
        string? appliedCustomizeTimestamp = applyCustomize ? customizeEntryApplied?.Timestamp : null;

        plan = new SnapshotLoadPlan(glamourerString, glamourerFlags, customizeDataToApply, moddedPaths,
            resolvedManipulations, applyFiles, customizePlusAvailable, missingFileCount, Path.GetFullPath(path),
            appliedGlamourerTimestamp, appliedCustomizeTimestamp,
            applyFiles && glamourerString.Length > 0 && part != SnapshotLookPart.Character, outfitMayNotFit);
        return true;
    }

    /// <summary>
    /// Loading replaces all mods of the character, so the current ones of the other part are carried over. They come
    /// from the previously loaded snapshot if there is one, which allows combining parts of several snapshots.
    /// </summary>
    private bool TryKeepCurrentMods(int objIdx, SnapshotLookPart part, ref Dictionary<string, string> moddedPaths,
        ref string manipulations)
    {
        var (currentPaths, currentManipulations) = Svc.Framework.RunOnFrameworkThread(() =>
            (GetCurrentModdedPaths(objIdx), _ipcManager.GetMetaManipulations(objIdx))).GetAwaiter().GetResult();

        var isOutfit = part == SnapshotLookPart.Outfit;
        moddedPaths = isOutfit
            ? SnapshotMixer.MixModdedPaths(moddedPaths, currentPaths)
            : SnapshotMixer.MixModdedPaths(currentPaths, moddedPaths);
        return isOutfit
            ? SnapshotMixer.TryMixManipulations(manipulations, currentManipulations, out manipulations)
            : SnapshotMixer.TryMixManipulations(currentManipulations, manipulations, out manipulations);
    }

    private Dictionary<string, string> GetCurrentModdedPaths(int objIdx)
    {
        var collectionFiles = _ipcManager.PenumbraGetCollectionResolvedFiles(objIdx);
        if (collectionFiles.Count > 0)
            return collectionFiles;

        // The collection cannot always be read. The files that the character is using right now are the next best.
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (resolvedPath, gamePaths) in _ipcManager.PenumbraGetGameObjectResourcePaths(objIdx))
            foreach (var gamePath in gamePaths)
                if (!string.Equals(gamePath, resolvedPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    result[gamePath] = resolvedPath;

        return result;
    }

    private sealed record LoadTarget(string Name, bool IsOnLocalPlayer, bool IsInGpose, bool IsCustomizePlusAvailable);

    private sealed record SnapshotLoadPlan(
        string GlamourerString,
        ApplyFlag GlamourerFlags,
        string? CustomizeDataToApply,
        Dictionary<string, string> ModdedPaths,
        string ResolvedManipulations,
        bool ApplyFiles,
        bool CustomizePlusAvailable,
        int MissingFileCount,
        string SnapshotPath,
        string? AppliedGlamourerTimestamp,
        string? AppliedCustomizeTimestamp,
        bool ReplacesOutfit,
        bool OutfitMayNotFit);

    private static CustomizeHistoryEntry? FindClosestCustomizeEntry(IReadOnlyList<CustomizeHistoryEntry> entries,
        GlamourerHistoryEntry glamourerEntry)
    {
        if (entries.Count == 0)
            return null;

        if (!HistoryEntryUtil.TryParseTimestamp(glamourerEntry.Timestamp, out var glamourerTimestamp))
            return entries.LastOrDefault();

        CustomizeHistoryEntry? closest = null;
        var closestDelta = TimeSpan.MaxValue;
        foreach (var entry in entries)
        {
            if (!HistoryEntryUtil.TryParseTimestamp(entry.Timestamp, out var entryTimestamp))
                continue;

            var delta = (entryTimestamp - glamourerTimestamp).Duration();
            if (delta < closestDelta)
            {
                closestDelta = delta;
                closest = entry;
            }
        }

        return closest ?? entries.LastOrDefault();
    }

    private static CustomizeHistoryEntry? FindCustomizeEntryByData(IReadOnlyList<CustomizeHistoryEntry> entries,
        string customizeData)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (string.Equals(entries[i].CustomizeData, customizeData, StringComparison.Ordinal))
                return entries[i];
        }

        return null;
    }

}
