using System.Threading;
using Dellow.Common;
using Dellow.Features.Pmp.Models;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.MaterialFixes;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

public class PmpExportManager : IPmpExportManager
{
    private readonly Configuration _configuration;
    private readonly ISnapshotChangedItemService _changedItemService;
    private readonly Func<string> _getModDirectory;
    private int _isExporting;

    public PmpExportManager(Configuration configuration, ISnapshotChangedItemService changedItemService,
        Func<string> getModDirectory)
    {
        _configuration = configuration;
        _changedItemService = changedItemService;
        _getModDirectory = getModDirectory;
    }

    public bool IsExporting => Volatile.Read(ref _isExporting) != 0;

    public Task SnapshotToPMPAsync(string snapshotPath, string? outputPath = null, string? fileMapId = null,
        string? glamourer = null, Action<float>? progress = null, Func<Task<string>>? complete = null)
        => SnapshotToPMPAsync(snapshotPath, outputPath, fileMapId, null, null, null, false, glamourer, progress, complete: complete);

    public async Task SnapshotToPMPAsync(string snapshotPath, string? outputPath, string? fileMapId,
        IReadOnlyDictionary<string, string>? fileMapOverride,
        IReadOnlyDictionary<string, string>? fileSwapOverride, string? manipulationOverride,
        bool useReadableArchivePaths = false, string? glamourer = null, Action<float>? progress = null, string? note = null,
        Func<Task<string>>? complete = null)
    {
        if (Interlocked.CompareExchange(ref _isExporting, 1, 0) != 0)
        {
            Notify.Warning("An export is already in progress.");
            return;
        }

        string? temporaryOutput = null;
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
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
            // Files that were picked already have the ones that belong to them.
            if (fileMapOverride == null)
            {
                MaterialFixStore.Apply(paths, effectiveFileMap, resolvedFileSwaps);
                var worn = await _changedItemService.GetWornItemsAsync(glamourer);
                foreach (var leftover in LeftoverEffects.Find(effectiveFileMap, paths.FilesDirectory, worn))
                    effectiveFileMap.Remove(leftover);
            }

            var exportedPaths = effectiveFileMap.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missingFiles = SnapshotBlobUtil.RemoveMissingFiles(paths.FilesDirectory, effectiveFileMap);

            var excludedPaths = FileMapUtil.ResolveFileMap(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId).Keys
                .Concat(FileMapUtil.ResolveFileSwaps(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId).Keys)
                .Where(path => !exportedPaths.Contains(path) && !resolvedFileSwaps.ContainsKey(path));

            var plan = await CreatePlanAsync(snapshotPath, effectiveFileMap, resolvedFileSwaps, resolvedManipulations,
                FileMapUtil.ResolveManipulation(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId), glamourer, excludedPaths,
                temporaryDirectory);
            if (missingFiles != null)
                plan.Notes.Add(missingFiles);
            if (note != null)
                plan.Notes.Add(note);

            using (var archive = new ZipWriter(temporaryOutput))
            {
                var modData = new PmpDefaultMod
                {
                    Manipulations = PenumbraMetaCodec.ConvertToJObjects(plan.Manipulations),
                    FileSwaps = plan.Swaps
                };
                ModPackageBuilder.AddSnapshotFiles(archive, snapshotInfo, paths.FilesDirectory, modData.Files,
                    plan.Files, useReadableArchivePaths, progress);

                plan.Write(archive, ModMetadataBuilder.BuildSnapshotMetadata(Path.GetFileNameWithoutExtension(pmpOutputPath)), modData);
                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryOutput, pmpOutputPath);
            temporaryOutput = null;

            var saved = complete == null ? $"Saved '{Path.GetFileName(pmpOutputPath)}'." : await complete().ConfigureAwait(false);
            var options = plan.Groups.Sum(group => (group["Options"] as JArray)?.Count ?? 0);
            var message = string.Join('\n',
                plan.Notes.Prepend($"{saved} It has {options} option(s) in {plan.Groups.Count} group(s)."));
            if (plan.IsIncomplete || missingFiles != null)
                Notify.Warning(message);
            else
                Notify.Success(message);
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
            DeleteTemporaryDirectory(temporaryDirectory);
            Volatile.Write(ref _isExporting, 0);
        }
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[PMP] Could not delete the temporary folder '{path}': {ex.Message}");
        }
    }

    /// <summary> Decides what the mod always changes, and what becomes an option. </summary>
    /// <param name="exported"> The changes to export. </param>
    /// <param name="original"> All changes of the snapshot, which may be more if only some items are exported. </param>
    /// <param name="excludedPaths"> The files of the snapshot that are not exported. </param>
    /// <param name="temporaryDirectory"> A folder for changed models, which is deleted after the export. </param>
    private async Task<PmpExportPlan> CreatePlanAsync(string snapshotPath, IReadOnlyDictionary<string, string> files,
        IReadOnlyDictionary<string, string> swaps, string exported, string original, string? glamourer,
        IEnumerable<string> excludedPaths, string temporaryDirectory)
    {
        if (!PenumbraMetaCodec.TryParse(exported, out var manipulations) || manipulations == null)
            manipulations = new MetaDictionary();
        if (!PenumbraMetaCodec.TryParse(original, out var state) || state == null)
            state = manipulations.Clone();

        var filesDirectory = SnapshotPaths.From(snapshotPath).FilesDirectory;
        var plan = new PmpExportPlan(files, swaps, manipulations, filesDirectory);
        plan.ExcludedPaths.UnionWith(excludedPaths.Select(GamePathUtil.Normalize));
        try
        {
            var race = SnapshotRaceConverter.TryGetRace(glamourer ?? string.Empty, out var clan, out var female)
                ? SnapshotRaceConverter.GetGenderRace(clan, female)
                : GenderRace.Unknown;
            var worn = await _changedItemService.GetWornItemsAsync(glamourer);
            var builder = new PmpToggleBuilder(state, race, worn,
                path => Svc.Data.FileExists(path) ? Svc.Data.GetFile(path)?.Data : null);
            var modelNames = builder.AddUsedShapesAndAttributes(plan);

            if (_configuration.UseInstalledModsInPmp)
            {
                var mods = new InstalledModOptions(plan, state, modelNames).Add(_getModDirectory());
                if (mods.Count > 0)
                    plan.Notes.Add($"It has the options of these installed mods: {string.Join(", ", mods)}.");
            }

            if (_configuration.AddOtherSavesToPmp)
            {
                var count = await new SavedVersionOptions(plan, worn).AddAsync(snapshotPath, _configuration.WorkingDirectory);
                if (count > 0)
                    plan.Notes.Add($"It has {count} other version(s) of the gear from your looks.");
            }

            if (_configuration.RebuildTogglesInPmp)
            {
                var emoteNames = await _changedItemService.GetEmoteNamesAsync(files.Keys.Where(EmoteSoundOptions.IsAnimation));
                new EmoteSoundOptions(files, filesDirectory).AddTo(plan, emoteNames);
            }

            if (_configuration is { RebuildTogglesInPmp: true, SplitPiecesInPmp: true })
                new ModelPieceMarker(temporaryDirectory).Mark(plan);

            if (_configuration.RebuildTogglesInPmp
                && builder.AddTo(plan, _configuration.ShowHiddenPartsInPmp) is var withoutOptions and > 0
                && !_configuration.SplitPiecesInPmp)
                plan.Notes.Add($"{withoutOptions} item(s) have no toggles. \"Toggles for every piece\" may be able to add some.");
            return plan;
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[PMP] Failed to recreate the options: {ex}");
            return new PmpExportPlan(files, swaps,
                PenumbraMetaCodec.TryParse(exported, out var unchanged) && unchanged != null ? unchanged : new MetaDictionary(),
                filesDirectory)
            {
                IsIncomplete = true,
                Notes = { "Its options could not be recreated, so it only looks like the saved look." }
            };
        }
    }
}
