using System.IO.Compression;
using Newtonsoft.Json.Linq;
using Dellow.Common;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.MaterialFixes;

namespace Dellow.Features.Pcp;

internal sealed class PcpExportService(ISnapshotChangedItemService changedItemService, LookCompleter? completer = null)
{
    public async Task ExportPcp(
        string snapshotPath,
        string outputPath,
        GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize,
        string? playerNameOverride,
        int? homeWorldIdOverride,
        Action<float>? progress)
    {
        var pcpOutputPath = outputPath.EndsWith(".pcp", StringComparison.OrdinalIgnoreCase) ? outputPath : $"{outputPath}.pcp";
        try
        {
            var missingFiles = await WritePcpAsync(snapshotPath, pcpOutputPath, selectedGlamourer, selectedCustomize,
                playerNameOverride, homeWorldIdOverride, progress);
            if (missingFiles == null)
                Notify.Success($"Successfully exported PCP: {pcpOutputPath}");
            else
                Notify.Warning($"Exported PCP: {pcpOutputPath}\n{missingFiles}");
        }
        catch (Exception ex)
        {
            Notify.Error($"Failed during PCP export: {ex.Message}");
            PluginLog.Error($"Failed during PCP export for '{snapshotPath}': {ex}");
        }
    }

    public async Task<string?> WritePcpAsync(
        string snapshotPath,
        string outputPath,
        GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize,
        string? playerNameOverride,
        int? homeWorldIdOverride,
        Action<float>? progress)
    {
        string? temporaryOutput = null;
        try
        {
            var paths = SnapshotPaths.From(snapshotPath);

            var snapshotInfo = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile);
            if (snapshotInfo == null)
                throw new InvalidDataException("The look cannot be read.");

            var glamourerHistory = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile) ??
                                   new GlamourerHistory();
            var customizeHistory = await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile) ??
                                   new CustomizeHistory();

            var glamourerEntry = selectedGlamourer ?? glamourerHistory.Entries.LastOrDefault();
            var fileMapId = glamourerEntry?.FileMapId ?? snapshotInfo.CurrentFileMapId;
            var resolvedFileMap = FileMapUtil.ResolveFileMap(snapshotInfo, fileMapId);
            var resolvedFileSwaps = FileMapUtil.ResolveFileSwaps(snapshotInfo, fileMapId);
            foreach (var gamePath in resolvedFileSwaps.Keys)
                resolvedFileMap.Remove(gamePath);
            MaterialFixStore.Apply(paths, resolvedFileMap, resolvedFileSwaps);
            var resolvedManipulations = FileMapUtil.ResolveManipulation(snapshotInfo, fileMapId);
            var worn = await changedItemService.GetWornItemsAsync(glamourerEntry?.GlamourerString);
            var wornGear = await changedItemService.GetWornGearAsync(glamourerEntry?.GlamourerString);
            foreach (var leftover in LeftoverEffects.FromGame(worn, resolvedManipulations, wornGear.Unknown).Find(resolvedFileMap, paths.FilesDirectory))
                resolvedFileMap.Remove(leftover);
            var gamePaths = resolvedFileMap.Keys.Concat(resolvedFileSwaps.Keys).ToArray();
            completer?.AddMissingFiles(snapshotPath, resolvedFileMap, resolvedFileSwaps.Keys);
            var missingFiles = SnapshotBlobUtil.RemoveMissingFiles(paths.FilesDirectory, resolvedFileMap);
            // Penumbra stops with the whole file if it cannot read one of these.
            var damaged = resolvedFileMap.Where(file => !PmpExportPlan.IsReadable(file.Key, SnapshotBlobUtil.ResolveBlobPath(paths.FilesDirectory, file.Value, file.Key)))
                .Select(file => file.Key).ToArray();
            foreach (var path in damaged)
                resolvedFileMap.Remove(path);
            if (damaged.Length > 0)
            {
                PluginLog.Warning($"[PCP] Left out damaged files: {string.Join(", ", damaged.Take(10))}");
                var note = $"{damaged.Length} damaged file(s) were left out, because Penumbra cannot add them.";
                missingFiles = missingFiles == null ? note : $"{missingFiles} {note}";
            }

            List<JObject> manipulations;
            if (PenumbraMetaCodec.TryParse(resolvedManipulations, out var changes) && changes != null)
            {
                var used = UnusedChanges.RemoveFrom(changes, gamePaths, wornGear,
                    await changedItemService.GetCustomizationFilterAsync(glamourerEntry?.GlamourerString), GearSettings.ReadFromGame());
                if (completer != null)
                    await completer.AddBodyAsync(snapshotPath, glamourerEntry, resolvedFileMap, used, isShared: true);
                GearSettings.RemoveMissingModels(used, path => resolvedFileMap.ContainsKey(path) || resolvedFileSwaps.ContainsKey(path) || Svc.Data.FileExists(path));
                manipulations = PenumbraMetaCodec.ConvertToJObjects(used);
            }
            else
            {
                manipulations = ModPackageBuilder.BuildManipulations(resolvedManipulations);
            }

            temporaryOutput = AtomicFileUtil.CreateTemporaryOutputPath(outputPath);
            using (var archive = new ZipWriter(temporaryOutput))
            {
                var actorName = !string.IsNullOrWhiteSpace(playerNameOverride)
                    ? playerNameOverride!
                    : snapshotInfo.SourceActor;
                if (string.IsNullOrWhiteSpace(actorName))
                    actorName = Path.GetFileName(snapshotPath);
                var actorHomeWorld = ResolveActorHomeWorld(homeWorldIdOverride ?? snapshotInfo.SourceWorldId);

                var snapshotName = UnsavedLookFiles.GetExportName(snapshotPath, outputPath);
                // Penumbra finds the mods that it can clean up by this tag.
                var meta = ModMetadataBuilder.BuildSnapshotMetadata(snapshotName) with { ModTags = ["PCP"] };
                ArchiveUtil.WriteJsonEntry(archive, "meta.json", meta);

                var characterData = new PcpCharacterData
                {
                    Version = 1,
                    Actor = new PcpActor
                    {
                        Type = "Player",
                        PlayerName = actorName,
                        HomeWorld = actorHomeWorld
                    },
                    Mod = actorName,
                    Collection = actorName,
                    Time = DateTime.TryParse(snapshotInfo.LastUpdate, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var lastUpdateUtc)
                        ? lastUpdateUtc
                        : DateTime.UtcNow,
                    Note = "Exported from Dellow"
                };

                if (glamourerEntry != null)
                    try
                    {
                        if (GlamourerDesignUtil.TryDecodeDesignJson(glamourerEntry.GlamourerString, out var designObj)
                            && designObj != null)
                        {
                            characterData.Glamourer = new JObject
                            {
                                ["Version"] = 1,
                                ["Design"] = designObj
                            };
                        }
                        else
                        {
                            throw new InvalidDataException("Glamourer data was empty after decoding/decompression.");
                        }
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Warning(
                            $"Failed to export Glamourer data to PCP for snapshot '{snapshotName}': {ex.Message}");
                    }

                var customizeEntry = selectedCustomize
                                     ?? HistoryEntryUtil.FindCustomizeEntry(customizeHistory.Entries, glamourerEntry);
                if (TryCreateCustomizePlusPcpData(customizeEntry, actorName, out var customizePlus))
                    characterData.CustomizePlus = customizePlus;

                ArchiveUtil.WriteJsonEntry(archive, "character.json", characterData);

                var modData = new PcpModData
                {
                    Manipulations = manipulations,
                    FileSwaps = new Dictionary<string, string>(resolvedFileSwaps, StringComparer.OrdinalIgnoreCase)
                };
                ModPackageBuilder.AddSnapshotFiles(archive, snapshotInfo, paths.FilesDirectory, modData.Files,
                    resolvedFileMap, progress: progress);
                ArchiveUtil.WriteJsonEntry(archive, "default_mod.json", modData);
                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryOutput, outputPath);
            temporaryOutput = null;
            return missingFiles;
        }
        finally
        {
            if (temporaryOutput != null)
                AtomicFileUtil.TryDelete(temporaryOutput);
        }
    }

    private static int ResolveActorHomeWorld(int? worldId)
        => worldId is > 0 and <= ushort.MaxValue ? worldId.Value : PcpActor.AnyWorld;

    private static bool TryCreateCustomizePlusPcpData(CustomizeHistoryEntry? entry, string actorName,
        out JObject? customizePlus)
    {
        customizePlus = null;
        if (entry == null)
            return false;

        var profileJson = DecodeCustomizeData(entry.CustomizeData);
        if (string.IsNullOrWhiteSpace(profileJson))
            profileJson = CustomizePlusUtil.DecompressTemplateBase64(entry.CustomizeTemplate);

        if (!CustomizePlusUtil.TryCreateTemplateJson(profileJson, out var templateJson, $"PCP Template - {actorName}"))
        {
            PluginLog.Warning("Failed to convert Customize+ data to a PCP template.");
            return false;
        }

        customizePlus = new JObject
        {
            ["Template"] = JObject.Parse(templateJson)
        };
        return true;
    }

    private static string DecodeCustomizeData(string customizeData)
    {
        if (string.IsNullOrWhiteSpace(customizeData))
            return string.Empty;

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(customizeData));
        }
        catch (FormatException)
        {
            return customizeData;
        }
    }

}
