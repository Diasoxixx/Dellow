using System.IO.Compression;
using System.Threading;
using Dellow.Common;
using Dellow.Features.Pmp.Models;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.Features.Pmp;

public class PmpExportManager : IPmpExportManager
{
    private readonly Configuration _configuration;
    private readonly ISnapshotChangedItemService _changedItemService;
    private int _isExporting;

    public PmpExportManager(Configuration configuration, ISnapshotChangedItemService changedItemService)
    {
        _configuration = configuration;
        _changedItemService = changedItemService;
    }

    public bool IsExporting => Volatile.Read(ref _isExporting) != 0;

    public Task SnapshotToPMPAsync(string snapshotPath, string? outputPath = null, string? fileMapId = null,
        string? glamourer = null, Action<float>? progress = null)
        => SnapshotToPMPAsync(snapshotPath, outputPath, fileMapId, null, null, null, false, glamourer, progress);

    public async Task SnapshotToPMPAsync(string snapshotPath, string? outputPath, string? fileMapId,
        IReadOnlyDictionary<string, string>? fileMapOverride,
        IReadOnlyDictionary<string, string>? fileSwapOverride, string? manipulationOverride,
        bool useReadableArchivePaths = false, string? glamourer = null, Action<float>? progress = null)
    {
        if (Interlocked.CompareExchange(ref _isExporting, 1, 0) != 0)
        {
            Notify.Warning("An export is already in progress.");
            return;
        }

        string? temporaryOutput = null;
        try
        {
            PluginLog.Debug($"Operating on {snapshotPath}");

            var paths = SnapshotPaths.From(snapshotPath);
            var snapshotInfo = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile);
            if (snapshotInfo == null)
            {
                Notify.Error("Export failed: Could not read snapshot.json.");
                return;
            }

            var snapshotName = new DirectoryInfo(snapshotPath).Name;
            var pmpOutputPath = outputPath;
            if (string.IsNullOrWhiteSpace(pmpOutputPath))
                pmpOutputPath = Path.Combine(_configuration.WorkingDirectory, $"{snapshotName}.pmp");
            else
                pmpOutputPath = Path.ChangeExtension(pmpOutputPath, ".pmp");

            temporaryOutput = AtomicFileUtil.CreateTemporaryOutputPath(pmpOutputPath);

            var resolvedFileMap = fileMapOverride
                                  ?? FileMapUtil.ResolveFileMap(snapshotInfo,
                                      fileMapId ?? snapshotInfo.CurrentFileMapId);

            var resolvedManipulations = manipulationOverride ??
                                        FileMapUtil.ResolveManipulation(snapshotInfo,
                                            fileMapId ?? snapshotInfo.CurrentFileMapId);
            var resolvedFileSwaps = fileSwapOverride
                                    ?? FileMapUtil.ResolveFileSwaps(snapshotInfo,
                                        fileMapId ?? snapshotInfo.CurrentFileMapId);
            var effectiveFileMap = resolvedFileMap
                .Where(kvp => !resolvedFileSwaps.ContainsKey(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);

            var (manipulations, groups) = await BuildTogglesAsync(resolvedManipulations,
                FileMapUtil.ResolveManipulation(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId),
                effectiveFileMap, paths.FilesDirectory, glamourer);

            using (var fileStream = new FileStream(temporaryOutput, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create))
            {
                var metadata = ModMetadataBuilder.BuildSnapshotMetadata(snapshotName);
                ArchiveUtil.WriteJsonEntry(archive, "meta.json", metadata);

                var modData = new PmpDefaultMod
                {
                    Manipulations = manipulations,
                    FileSwaps = new Dictionary<string, string>(resolvedFileSwaps, StringComparer.OrdinalIgnoreCase)
                };
                ModPackageBuilder.AddSnapshotFiles(archive, snapshotInfo, paths.FilesDirectory, modData.Files,
                    effectiveFileMap, useReadableArchivePaths, progress);

                ArchiveUtil.WriteJsonEntry(archive, "default_mod.json", modData);
                foreach (var (index, group) in groups.Index())
                {
                    var groupName = PathSanitizer.SanitizeFileSystemName(group["Name"]!.ToString(), "group").ToLowerInvariant();
                    ArchiveUtil.WriteJsonEntry(archive, $"group_{index + 1:D3}_{groupName}.json", group);
                }
            }

            AtomicFileUtil.Complete(temporaryOutput, pmpOutputPath);
            temporaryOutput = null;
            Notify.Success($"Successfully exported {snapshotName} to {pmpOutputPath}");
        }
        catch (Exception e)
        {
            Notify.Error($"PMP export failed: {e.Message}");
            PluginLog.Error($"PMP export failed: {e}");
        }
        finally
        {
            if (temporaryOutput != null)
                AtomicFileUtil.TryDelete(temporaryOutput);
            Volatile.Write(ref _isExporting, 0);
        }
    }

    /// <summary> Splits what the mods had changed into what the mod always changes, and options to show and hide parts. </summary>
    /// <param name="exported"> The changes to export. </param>
    /// <param name="original"> All changes of the snapshot, which may be more if only some items are exported. </param>
    private async Task<(List<JObject> Manipulations, List<JObject> Groups)> BuildTogglesAsync(string exported,
        string original, IReadOnlyDictionary<string, string> fileMap, string filesDirectory, string? glamourer)
    {
        try
        {
            if (!PenumbraMetaCodec.TryParse(exported, out var defaults) || defaults == null
                || !PenumbraMetaCodec.TryParse(original, out var state) || state == null)
                throw new InvalidDataException("The changes of the mods could not be read.");

            var race = SnapshotRaceConverter.TryGetRace(glamourer ?? string.Empty, out var clan, out var female)
                ? SnapshotRaceConverter.GetGenderRace(clan, female)
                : GenderRace.Unknown;
            var builder = new PmpToggleBuilder(state, race, await _changedItemService.GetWornItemsAsync(glamourer),
                path => Svc.Data.FileExists(path) ? Svc.Data.GetFile(path)?.Data : null);
            builder.AddUsedShapesAndAttributes(fileMap, filesDirectory, defaults);
            var groups = _configuration.RebuildTogglesInPmp
                ? builder.Build(fileMap, filesDirectory, defaults, _configuration.ShowHiddenPartsInPmp)
                : [];
            return (PenumbraMetaCodec.ConvertToJObjects(defaults), groups);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[PMP] Failed to recreate the options: {ex}");
            Notify.Warning("The options to show and hide parts could not be recreated. The export does not have them.");
            return (ModPackageBuilder.BuildManipulations(exported), []);
        }
    }

}
