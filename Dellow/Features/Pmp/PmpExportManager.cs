using System.Threading;
using Dellow.Common;
using Dellow.Features.Pmp.Models;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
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
    private readonly LookCompleter? _completer;
    private int _isExporting;

    public PmpExportManager(Configuration configuration, ISnapshotChangedItemService changedItemService,
        Func<string> getModDirectory, LookCompleter? completer = null)
    {
        _completer = completer;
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
        await WaitForOthersAsync().ConfigureAwait(false);
        try
        {
            var pmpOutputPath = string.IsNullOrWhiteSpace(outputPath)
                ? Path.Combine(_configuration.WorkingDirectory, $"{new DirectoryInfo(snapshotPath).Name}.pmp")
                : Path.ChangeExtension(outputPath, ".pmp");
            var plan = await WriteAsync(snapshotPath, pmpOutputPath, fileMapId, fileMapOverride, fileSwapOverride, manipulationOverride,
                useReadableArchivePaths, glamourer, progress);
            if (note != null)
                plan.Notes.Add(note);

            var saved = complete == null ? $"Saved '{Path.GetFileName(pmpOutputPath)}'." : await complete().ConfigureAwait(false);
            var options = plan.Groups.Sum(group => (group["Options"] as JArray)?.Count ?? 0);
            var message = string.Join('\n', plan.Notes.Concat(plan.Problems)
                .Prepend(options == 0 ? saved : $"{saved} It has {options} option(s) in {plan.Groups.Count} group(s)."));
            if (plan.Problems.Count > 0)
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
            Volatile.Write(ref _isExporting, 0);
        }
    }

    public async Task<string?> WritePmpAsync(string snapshotPath, string outputPath, Action<float>? progress = null)
    {
        await WaitForOthersAsync().ConfigureAwait(false);
        try
        {
            var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(SnapshotPaths.From(snapshotPath).GlamourerHistoryFile);
            var version = history?.Entries.LastOrDefault();
            var plan = await WriteAsync(snapshotPath, outputPath, version?.FileMapId, null, null, null, true, version?.GlamourerString, progress);
            return plan.Problems.Count > 0 ? string.Join(' ', plan.Problems) : null;
        }
        finally
        {
            Volatile.Write(ref _isExporting, 0);
        }
    }

    public async Task<PmpExportPlan> WritePartsAsync(string snapshotPath, string outputPath, IReadOnlyDictionary<string, string> files,
        IReadOnlyDictionary<string, string> swaps, string manipulations, string? glamourer, Action<float>? progress = null,
        IReadOnlyList<JObject>? groups = null)
    {
        await WaitForOthersAsync().ConfigureAwait(false);
        try
        {
            return await WriteAsync(snapshotPath, outputPath, null, files, swaps, manipulations, true, glamourer, progress, true, groups);
        }
        finally
        {
            Volatile.Write(ref _isExporting, 0);
        }
    }

    /// <summary> Exports are made one after the other. What the user chose should not be lost because another one is not done yet. </summary>
    private async Task WaitForOthersAsync()
    {
        while (Interlocked.CompareExchange(ref _isExporting, 1, 0) != 0)
            await Task.Delay(250).ConfigureAwait(false);
    }

    /// <summary> Writes the mod without telling the user anything. </summary>
    /// <param name="isOnlyThis"> Whether the mod gets nothing from installed mods, other looks or the rest of this one. </param>
    /// <param name="groups"> Options that the mod gets in any case. </param>
    /// <exception cref="InvalidDataException"> The look cannot be read. </exception>
    private async Task<PmpExportPlan> WriteAsync(string snapshotPath, string pmpOutputPath, string? fileMapId,
        IReadOnlyDictionary<string, string>? fileMapOverride, IReadOnlyDictionary<string, string>? fileSwapOverride, string? manipulationOverride,
        bool useReadableArchivePaths, string? glamourer, Action<float>? progress, bool isOnlyThis = false,
        IReadOnlyList<JObject>? groups = null)
    {
        string? temporaryOutput = null;
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        try
        {
            PluginLog.Debug($"Operating on {snapshotPath}");

            var paths = SnapshotPaths.From(snapshotPath);
            var snapshotInfo = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile);
            if (snapshotInfo == null)
                throw new InvalidDataException("The look cannot be read.");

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
            MetaDictionary? used = null;
            // Files that were picked already have the ones that belong to them.
            if (fileMapOverride == null)
            {
                MaterialFixStore.Apply(paths, effectiveFileMap, resolvedFileSwaps);
                var worn = await _changedItemService.GetWornItemsAsync(glamourer);
                var wornGear = await _changedItemService.GetWornGearAsync(glamourer);
                foreach (var leftover in LeftoverEffects.FromGame(worn, resolvedManipulations, wornGear.Unknown).Find(effectiveFileMap, paths.FilesDirectory))
                    effectiveFileMap.Remove(leftover);
                if (manipulationOverride == null && PenumbraMetaCodec.TryParse(resolvedManipulations, out var changes) && changes != null)
                    used = UnusedChanges.RemoveFrom(changes, effectiveFileMap.Keys.Concat(resolvedFileSwaps.Keys),
                        wornGear, await _changedItemService.GetCustomizationFilterAsync(glamourer),
                        GearSettings.ReadFromGame());
            }

            var exportedPaths = effectiveFileMap.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _completer?.AddMissingFiles(snapshotPath, effectiveFileMap, [.. resolvedFileSwaps.Keys], fileMapOverride == null);
            var missingFiles = SnapshotBlobUtil.RemoveMissingFiles(paths.FilesDirectory, effectiveFileMap);

            var excludedPaths = FileMapUtil.ResolveFileMap(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId).Keys
                .Concat(FileMapUtil.ResolveFileSwaps(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId).Keys)
                .Where(path => !exportedPaths.Contains(path) && !resolvedFileSwaps.ContainsKey(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var plan = await CreatePlanAsync(snapshotPath, effectiveFileMap, resolvedFileSwaps, resolvedManipulations, used,
                isOnlyThis ? resolvedManipulations : FileMapUtil.ResolveManipulation(snapshotInfo, fileMapId ?? snapshotInfo.CurrentFileMapId),
                glamourer, excludedPaths, exportedPaths.Except(effectiveFileMap.Keys, StringComparer.OrdinalIgnoreCase), temporaryDirectory, isOnlyThis, groups ?? []);
            if (missingFiles != null)
                plan.Problems.Add(missingFiles);
            if (!isOnlyThis)
                await AddBodyAsync(snapshotPath, plan, effectiveFileMap, fileMapId ?? snapshotInfo.CurrentFileMapId, glamourer, excludedPaths);
            if (plan.RemoveDamagedFiles() is { } damagedFiles)
                plan.Problems.Add(damagedFiles);
            // The settings must not ask for a model that was just left out.
            RemoveMissingModels(plan);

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

            return plan;
        }
        finally
        {
            if (temporaryOutput != null)
                AtomicFileUtil.TryDelete(temporaryOutput);
            DeleteTemporaryDirectory(temporaryDirectory);
        }
    }

    /// <summary>
    /// Whoever has the mod can take off the gear, and mods for shoes often leave out the feet. The options are not affected, since
    /// the body is no part of what was saved.
    /// </summary>
    private async Task AddBodyAsync(string snapshotPath, PmpExportPlan plan, IReadOnlyDictionary<string, string> files, string? fileMapId, string? glamourer,
        IReadOnlySet<string> excluded)
    {
        if (_completer == null)
            return;

        var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(SnapshotPaths.From(snapshotPath).GlamourerHistoryFile);
        var versions = history?.Entries.Where(entry => entry.FileMapId == fileMapId).ToArray() ?? [];
        var version = Array.FindLast(versions, entry => entry.GlamourerString == glamourer) ?? versions.LastOrDefault()
            ?? history?.Entries.LastOrDefault(entry => entry.GlamourerString == glamourer);
        var complete = files.ToDictionary(StringComparer.OrdinalIgnoreCase);
        var settings = plan.Manipulations.Clone();
        var parts = await _completer.AddBodyAsync(snapshotPath, version, complete, settings, excluded, true).ConfigureAwait(false);
        var options = plan.Groups.SelectMany(PmpExportPlan.GetContainers)
            .SelectMany(container => PmpExportPlan.GetPaths(container, "Files").Concat(PmpExportPlan.GetPaths(container, "FileSwaps")))
            .Select(file => file.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = complete.Where(file => !files.ContainsKey(file.Key)).ToArray();
        // An option or another mod that has the body already is the better one.
        if (added.Any(file => plan.Files.ContainsKey(file.Key) || plan.OtherFiles.ContainsKey(file.Key) || plan.Swaps.ContainsKey(file.Key)
                              || options.Contains(file.Key)))
            return;

        foreach (var (gamePath, hash) in added)
            plan.Files[gamePath] = hash;
        // Looks also have the settings of bare parts that nobody saw. They hide something of the ones in other mods, and the
        // body here only has what is visible.
        foreach (var identifier in settings.Imc.Keys.Where(imc => imc.PrimaryId.Id == 0 && imc.ObjectType == ObjectType.Equipment
                                                                                       && parts.Contains(imc.EquipSlot)).ToArray())
            settings.Remove(identifier);
        plan.Manipulations.Clear();
        plan.Manipulations.UnionWith(settings);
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

    private static void RemoveMissingModels(PmpExportPlan plan)
    {
        var containers = plan.Groups.SelectMany(PmpExportPlan.GetContainers).ToArray();
        var options = containers
            .SelectMany(container => PmpExportPlan.GetPaths(container, "Files").Concat(PmpExportPlan.GetPaths(container, "FileSwaps")))
            .Select(file => file.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        GearSettings.RemoveMissingModels(plan.Manipulations, Exists);
        foreach (var container in containers)
            if (container["Manipulations"]?.ToObject<MetaDictionary>() is { Eqdp.Count: > 0 } changes
                && GearSettings.RemoveMissingModels(changes, Exists) > 0)
                container["Manipulations"] = JArray.FromObject(PenumbraMetaCodec.ConvertToJObjects(changes));
        return;

        bool Exists(string path)
            => plan.Files.ContainsKey(path) || plan.OtherFiles.ContainsKey(path) || plan.Swaps.ContainsKey(path) || options.Contains(path)
               || Svc.Data.FileExists(path);
    }

    /// <summary> Decides what the mod always changes, and what becomes an option. </summary>
    /// <param name="exported"> The changes to export. </param>
    /// <param name="used"> Only those of them that have to do with the look, or null for all. </param>
    /// <param name="original"> All changes of the snapshot, which may be more if only some items are exported. </param>
    /// <param name="excludedPaths"> The files of the snapshot that are not exported. </param>
    /// <param name="missingPaths"> The files that should be exported, but that the snapshot does not have. </param>
    /// <param name="temporaryDirectory"> A folder for changed models, which is deleted after the export. </param>
    /// <param name="isOnlyThis"> Whether nothing may be added from installed mods and other looks. </param>
    /// <param name="groups"> Options that the mod gets in any case. </param>
    private async Task<PmpExportPlan> CreatePlanAsync(string snapshotPath, IReadOnlyDictionary<string, string> files,
        IReadOnlyDictionary<string, string> swaps, string exported, MetaDictionary? used, string original, string? glamourer,
        IEnumerable<string> excludedPaths, IEnumerable<string> missingPaths, string temporaryDirectory, bool isOnlyThis,
        IReadOnlyList<JObject> groups)
    {
        // The export changes them, and they are needed again if the options do not work.
        var manipulations = used?.Clone();
        if (manipulations == null && (!PenumbraMetaCodec.TryParse(exported, out manipulations) || manipulations == null))
            manipulations = new MetaDictionary();
        if (!PenumbraMetaCodec.TryParse(original, out var state) || state == null)
            state = manipulations.Clone();

        var filesDirectory = SnapshotPaths.From(snapshotPath).FilesDirectory;
        var plan = new PmpExportPlan(files, swaps, manipulations, filesDirectory);
        plan.ExcludedPaths.UnionWith(excludedPaths.Select(GamePathUtil.Normalize));
        plan.MissingPaths.UnionWith(missingPaths.Select(GamePathUtil.Normalize));
        AddGroups(plan);
        try
        {
            var race = SnapshotRaceConverter.TryGetRace(glamourer ?? string.Empty, out var clan, out var female)
                ? SnapshotRaceConverter.GetGenderRace(clan, female)
                : GenderRace.Unknown;
            var worn = await _changedItemService.GetWornItemsAsync(glamourer);
            var builder = new PmpToggleBuilder(state, race, worn, ReadGameFile);
            var modelNames = builder.AddUsedShapesAndAttributes(plan);

            if (_configuration.UseInstalledModsInPmp && !isOnlyThis)
            {
                var mods = new InstalledModOptions(plan, state, modelNames, ReadGameFile, race, GearSettings.ReadModelsFromGame()).Add(_getModDirectory());
                if (mods.Count > 0)
                    plan.Notes.Add($"It has the options of these installed mods: {string.Join(", ", mods)}.");
            }

            if (_configuration.AddOtherSavesToPmp && !isOnlyThis)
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
                new ModelPieceMarker(temporaryDirectory, state).Mark(plan);

            if (_configuration.RebuildTogglesInPmp
                && builder.AddTo(plan, _configuration.ShowHiddenPartsInPmp) is var withoutOptions and > 0
                && !_configuration.SplitPiecesInPmp)
                plan.Notes.Add($"{withoutOptions} item(s) have no toggles. \"Toggles for every piece\" may be able to add some.");
            return plan;
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[PMP] Failed to recreate the options: {ex}");
            var simple = new PmpExportPlan(files, swaps,
                used ?? (PenumbraMetaCodec.TryParse(exported, out var unchanged) && unchanged != null ? unchanged : new MetaDictionary()),
                filesDirectory)
            {
                Problems = { "Its options could not be recreated, so it only looks like the saved look." }
            };
            AddGroups(simple);
            return simple;
        }

        static byte[]? ReadGameFile(string path)
            => Svc.Data.FileExists(path) ? Svc.Data.GetFile(path)?.Data : null;

        void AddGroups(PmpExportPlan target)
        {
            foreach (var group in groups)
            {
                // The export puts other paths into them.
                target.Groups.Add((JObject)group.DeepClone());
                foreach (var container in PmpExportPlan.GetContainers(group))
                {
                    target.ClaimedPaths.UnionWith(PmpExportPlan.GetPaths(container, "Files").Concat(PmpExportPlan.GetPaths(container, "FileSwaps"))
                        .Select(path => path.GamePath));
                    target.ClaimedManipulations.UnionWith(container["Manipulations"]?.ToObject<MetaDictionary>()?.Identifiers ?? []);
                }
            }
        }
    }
}
