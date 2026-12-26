using System.Runtime.ExceptionServices;
using ECommons.ExcelServices;
using Luna;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Services.LookCards;
using Dellow.Services.MaterialFixes;
using System.Threading;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotFileService : ISnapshotFileService
{
    // Reading the mod files takes up the first part of the progress of a save, and copying them the rest.
    private const float ReadProgressShare = 0.6f;
    private const int CopiesAtOnce = 4;

    private readonly Configuration _configuration;
    private readonly IIpcManager _ipcManager;
    private readonly PenumbraCollectionSnapshotDataBuilder _collectionSnapshotDataBuilder;
    private readonly LiveSnapshotDataBuilder _liveSnapshotDataBuilder;
    private readonly MareSnapshotDataBuilder _mareSnapshotDataBuilder;
    private readonly ISnapshotIndexService _snapshotIndexService;
    private readonly Func<IReadOnlyCollection<string>> _getFilesInUse;
    private readonly SemaphoreSlim _snapshotMutationGate = new(1, 1);

    public SnapshotFileService(Configuration configuration, IIpcManager ipcManager,
        ISnapshotIndexService snapshotIndexService, Func<IReadOnlyCollection<string>>? getFilesInUse = null)
    {
        _configuration = configuration;
        _ipcManager = ipcManager;
        _collectionSnapshotDataBuilder = new PenumbraCollectionSnapshotDataBuilder();
        _liveSnapshotDataBuilder = new LiveSnapshotDataBuilder();
        _mareSnapshotDataBuilder = new MareSnapshotDataBuilder(ipcManager);
        _snapshotIndexService = snapshotIndexService;
        _getFilesInUse = getFilesInUse ?? (() => []);
    }

    private static string BuildDefaultSnapshotPath(string workingDirectory, string charaName, int? worldId,
        string? worldName)
    {
        if (!string.IsNullOrWhiteSpace(worldName))
            return Path.Combine(workingDirectory, $"{charaName}@{worldName}");
        if (worldId is > 0)
            return Path.Combine(workingDirectory, $"{charaName}@{worldId}");
        return Path.Combine(workingDirectory, charaName);
    }

    public async Task<string?> UpdateSnapshotAsync(ICharacter character, bool isLocalPlayer,
        Action<float>? progress = null, LookSaveRequest? request = null)
    {
        var capture = await Svc.Framework.RunOnFrameworkThread(() =>
            CaptureSnapshotState(character, isLocalPlayer)).ConfigureAwait(false);
        if (capture == null)
            return null;

        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                // Only looked up now, because the look may have been renamed while this was waiting.
                var snapshotPath = request?.NewName is { } name
                    ? Path.CombineSafely(_configuration.WorkingDirectory, name)
                    : await FindSnapshotPathAsync(capture).ConfigureAwait(false);
                if (request?.NewName != null && Directory.Exists(snapshotPath))
                    throw new IOException("You already have a look with that name.");

                return await UpdateSnapshotFromCaptureAsync(capture with { SnapshotPath = snapshotPath, Request = request }, progress)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    /// <summary> Finds the look of the character, or a place for a new one. </summary>
    private async Task<string> FindSnapshotPathAsync(SnapshotCapture capture)
    {
        var knownPath = _snapshotIndexService.FindSnapshotPath(capture.CharacterName, capture.WorldId, capture.WorldName);
        if (knownPath != null && !File.Exists(SnapshotPaths.From(knownPath).SnapshotFile))
        {
            // The index is read in the background, so it does not know yet that the look was renamed or deleted.
            _snapshotIndexService.RefreshSnapshotIndex();
            knownPath = _snapshotIndexService.FindSnapshotPath(capture.CharacterName, capture.WorldId, capture.WorldName);
        }

        if (knownPath != null)
            return knownPath;

        var defaultPath = BuildDefaultSnapshotPath(_configuration.WorkingDirectory, capture.CharacterName, capture.WorldId,
            capture.WorldName);
        var path = defaultPath;
        for (var number = 2; await IsOfSomeoneElseAsync(path).ConfigureAwait(false); number++)
            path = $"{defaultPath} ({number})";
        return path;

        // A mix or the look of someone else can have the name of the character. Damaged ones are not replaced either.
        async Task<bool> IsOfSomeoneElseAsync(string snapshotPath)
            => await JsonUtil.DeserializeAsync<SnapshotInfo>(SnapshotPaths.From(snapshotPath).SnapshotFile).ConfigureAwait(false)
                   is { } info
               && !SnapshotIndexService.IsOfActor(info, capture.CharacterName, capture.WorldId, capture.WorldName);
    }

    public IDisposable BlockChanges()
    {
        _snapshotMutationGate.Wait();
        return new ChangeBlock(_snapshotMutationGate);
    }

    private sealed class ChangeBlock(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }

    private SnapshotCapture? CaptureSnapshotState(ICharacter character, bool isLocalPlayer)
    {
        if (!character.IsValid())
        {
            Notify.Error("Invalid character selected for look update.");
            return null;
        }

        var charaName = character.Name.TextValue;
        var objectIndex = character.ObjectIndex;
        var (resolvedWorldId, resolvedWorldName) = ResolveHomeWorld(character, charaName);
        var useLiveData = _configuration.UseLiveSnapshotData || isLocalPlayer;
        var useResourcePaths = _configuration.UseLiveSnapshotData && _configuration.UsePenumbraIpcResourcePaths;

        SnapshotLiveState? liveState = null;
        SnapshotData? mareData = null;
        if (useLiveData)
        {
            liveState = new SnapshotLiveState(charaName, _ipcManager.GetGlamourerState(character),
                _ipcManager.GetCustomizePlusScale(character), _ipcManager.GetMetaManipulations(objectIndex));
        }
        else
        {
            mareData = _mareSnapshotDataBuilder.BuildFromMare(character);
        }

        var penumbraPaths = CapturePenumbraPaths(objectIndex, useLiveData, useResourcePaths);
        // Without the collection, the look would be saved without any mods.
        useResourcePaths |= useLiveData && penumbraPaths.CollectionFileList == null;

        return new SnapshotCapture(charaName, objectIndex, resolvedWorldId, resolvedWorldName, string.Empty,
            useLiveData, useResourcePaths, !_configuration.UseLiveSnapshotData && !isLocalPlayer, liveState, mareData,
            penumbraPaths, _ipcManager.PenumbraGetModDirectory());
    }

    private PenumbraPathState CapturePenumbraPaths(int objectIndex, bool useLiveData, bool useResourcePaths)
    {
        var resourcePaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        Lazy<Dictionary<string, string>>? collectionFiles = null;

        if (useLiveData && useResourcePaths)
        {
            resourcePaths = _ipcManager.PenumbraGetGameObjectResourcePaths(objectIndex);
        }
        else
        {
            collectionFiles = _ipcManager.PenumbraStartCollectionResolvedFiles(objectIndex);
            if (collectionFiles == null)
                resourcePaths = _ipcManager.PenumbraGetGameObjectResourcePaths(objectIndex);
        }

        return new PenumbraPathState(resourcePaths, collectionFiles);
    }

    private async Task<string?> UpdateSnapshotFromCaptureAsync(SnapshotCapture capture, Action<float>? progress)
    {
        var isNew = !Directory.Exists(capture.SnapshotPath);
        try
        {
            return await WriteSnapshotAsync(capture, progress).ConfigureAwait(false);
        }
        catch when (isNew && Directory.Exists(capture.SnapshotPath) && !File.Exists(SnapshotPaths.From(capture.SnapshotPath).SnapshotFile))
        {
            // Nobody would find what was copied so far, and it can be gigabytes.
            try
            {
                AtomicFileUtil.DeleteDirectory(capture.SnapshotPath);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Save] The rest of '{capture.SnapshotPath}' could not be deleted: {ex.Message}");
            }

            throw;
        }
    }

    private async Task<string?> WriteSnapshotAsync(SnapshotCapture capture, Action<float>? progress)
    {
        var now = DateTime.UtcNow;

        Action<float> readProgress = value => progress?.Invoke(value * ReadProgressShare);
        var snapshotData = BuildSnapshotData(capture, readProgress);

        if (snapshotData == null) return null;

        if (!capture.UseLiveData)
        {
            BackfillSnapshotDataFromPenumbra(snapshotData, capture.PenumbraPaths, readProgress);
        }

        snapshotData = NormalizeSnapshotData(snapshotData);

        var paths = SnapshotPaths.From(capture.SnapshotPath);
        Directory.CreateDirectory(paths.RootPath);
        Directory.CreateDirectory(paths.FilesDirectory);

        var isNewSnapshot = !File.Exists(paths.SnapshotFile);

        var snapshotInfo = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile)
                           ?? new SnapshotInfo { SourceActor = capture.CharacterName };

        var glamourerHistory = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile) ??
                               new GlamourerHistory();
        var customizeHistory = await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile) ??
                               new CustomizeHistory();
        NormalizeState(snapshotInfo, glamourerHistory, customizeHistory);
        if (isNewSnapshot)
            snapshotInfo.IsRememberedLook = capture.IsRemembered || capture.Request?.NewName != null;

        // Backfill missing per-map manipulation data for older snapshots.
        BackfillManipulationStrings(snapshotInfo);
        UpdateSourceWorld(snapshotInfo, capture.WorldId, capture.WorldName);

        var resolvedCurrentMap =
            EnsureBaseFileMap(snapshotInfo, glamourerHistory, customizeHistory, now);
        var resolvedCurrentFileSwaps =
            FileMapUtil.ResolveFileSwaps(snapshotInfo, snapshotInfo.CurrentFileMapId);

        var includeRemovals = !capture.UseLiveData
                              || !capture.UseResourcePaths
                              || capture.PenumbraPaths.ResourcePaths.Count > 0;

        // Mare users often pause sounds/animations/emotes; those hashes stay in character data
        // but are absent from the local cache. Skip them instead of aborting the whole capture.
        var skippedMissingFiles = new List<string>();
        var stillMissing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Looking for each file on its own takes long when there are thousands. Empty files were not copied completely.
        var existingHashes = new DirectoryInfo(paths.FilesDirectory).EnumerateFiles().Where(file => file.Length > 0)
            .Select(file => Path.GetFileNameWithoutExtension(file.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = snapshotData.FileReplacements.Where(file => !existingHashes.Contains(file.Value))
            .DistinctBy(file => file.Value, StringComparer.OrdinalIgnoreCase).ToDictionary(file => file.Value, file => file.Key, StringComparer.OrdinalIgnoreCase);
        var sharedFiles = SharedLookFiles.AddTo(paths, wanted, snapshotData.ResolvedPaths, _configuration.WorkingDirectory);
        existingHashes.UnionWith(sharedFiles);
        PluginLog.Debug($"[Save] {wanted.Count} new files, {sharedFiles.Count} of them are shared with other looks.");
        CheckFreeSpace(paths, wanted.Keys.Where(hash => !existingHashes.Contains(hash)).Select(hash => snapshotData.ResolvedPaths.GetValueOrDefault(hash)));

        // The cache of a sync plugin is asked for each file instead.
        var copiesAtOnce = !capture.UseMareFileCache;
        if (copiesAtOnce)
            CopyFiles(snapshotData, paths, existingHashes, progress);
        foreach (var (gamePath, hash) in snapshotData.FileReplacements.ToList()
                     .WithProgress(copiesAtOnce ? null : progress, ReadProgressShare))
        {
            if (existingHashes.Contains(hash))
                continue;

            var hashedFilePath = paths.GetPreferredHashedFilePath(hash, gamePath);

            string? sourceFile = null;
            if (capture.UseMareFileCache)
                sourceFile = _ipcManager.GetMareFileCachePath(hash);
            if (string.IsNullOrEmpty(sourceFile))
                snapshotData.ResolvedPaths.TryGetValue(hash, out sourceFile);

            if (!string.IsNullOrEmpty(sourceFile) && File.Exists(sourceFile))
            {
                CopyFile(sourceFile, hashedFilePath);
                existingHashes.Add(hash);
                continue;
            }

            skippedMissingFiles.Add(gamePath);
            stillMissing[gamePath] = hash;
            // Not being downloaded now is no reason to take away what was saved before.
            if (!capture.IsRemembered && resolvedCurrentMap.TryGetValue(gamePath, out var saved) && existingHashes.Contains(saved))
                snapshotData.FileReplacements[gamePath] = saved;
            else
                snapshotData.FileReplacements.Remove(gamePath);
            PluginLog.Warning(
                $"Skipping missing source file for '{gamePath}' (hash: {hash}); not present in Mare cache or Penumbra backfill.");
        }

        if (skippedMissingFiles.Count > 0)
        {
            PluginLog.Warning(
                $"[Dellow] Skipped {skippedMissingFiles.Count} missing file(s) while capturing '{capture.CharacterName}'.");
        }

        // They can have sounds, too.
        if (AnimationEffects.AddFrom(capture.PenumbraPaths.CollectionFiles, snapshotData.FileReplacements, snapshotData.FileSwaps, paths) is > 0 and var count)
            PluginLog.Debug($"[Dellow] Added {count} files of effects that the game had not loaded.");
        var sounds = new AnimationSounds(snapshotData.FileReplacements, snapshotData.FileSwaps, paths, Svc.Data.FileExists);
        sounds.AddFrom(capture.PenumbraPaths.CollectionFiles);
        // What is not in the own collection was turned off. Synced players have sounds that did not get here.
        var foundSounds = 0;
        string[] missingSounds = [];
        if (!capture.UseLiveData)
        {
            foundSounds = await sounds.AddFromOwnFilesAsync(capture.ModDirectory, _configuration.WorkingDirectory);
            missingSounds = sounds.GetMissing().Concat(skippedMissingFiles.Where(AnimationSounds.IsSound))
                .Where(path => !snapshotData.FileReplacements.ContainsKey(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        sounds.MoveMusic();

        UpdateFileMaps(snapshotInfo, snapshotData, resolvedCurrentMap, resolvedCurrentFileSwaps,
            includeRemovals, now);

        snapshotInfo.ManipulationString = snapshotData.Manipulation;

        // The files of synced players are not from the installed mods.
        if (capture.UseLiveData)
            SourceModUtil.Remember(snapshotInfo, snapshotData.FileReplacements, capture.UseResourcePaths
                ? capture.PenumbraPaths.ResourcePaths.SelectMany(file => file.Value.Select(path => KeyValuePair.Create(path, file.Key)))
                : capture.PenumbraPaths.CollectionFiles, capture.ModDirectory);

        var b64Customize = string.IsNullOrEmpty(snapshotData.Customize)
            ? ""
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(snapshotData.Customize));
        var lastCustomizeEntry = customizeHistory.Entries.LastOrDefault();
        var lastGlamourerEntry = glamourerHistory.Entries.LastOrDefault();
        // Only the Glamourer history knows when the profile was turned off.
        var lastCustomizeData = lastGlamourerEntry?.CustomizeData ?? lastCustomizeEntry?.CustomizeData ?? string.Empty;
        var customizeChanged = !string.Equals(lastCustomizeData, b64Customize, StringComparison.Ordinal);

        var hasNewMods = !IsSameMap(resolvedCurrentMap, snapshotInfo.FileReplacements) || !IsSameMap(resolvedCurrentFileSwaps, snapshotInfo.FileSwaps);
        var versionName = LookVersionNames.Create(lastGlamourerEntry?.GlamourerString, snapshotData.Glamourer, hasNewMods, customizeChanged);
        var hasGlamourerData = !string.IsNullOrEmpty(snapshotData.Glamourer);
        var addedGlamourerEntry = false;
        if (hasGlamourerData &&
            (lastGlamourerEntry == null || lastGlamourerEntry.GlamourerString != snapshotData.Glamourer))
        {
            var newEntry = GlamourerHistoryEntry.Create(snapshotData.Glamourer, versionName, snapshotInfo.CurrentFileMapId,
                b64Customize);
            glamourerHistory.Entries.Add(newEntry);
            PluginLog.Debug("New Glamourer version detected. Appending to history.");
            addedGlamourerEntry = true;
        }
        if (!addedGlamourerEntry && (lastGlamourerEntry != null || HasMods(snapshotInfo)) &&
            !string.Equals(lastGlamourerEntry?.FileMapId, snapshotInfo.CurrentFileMapId, StringComparison.OrdinalIgnoreCase))
        {
            var glamourerString = hasGlamourerData
                ? snapshotData.Glamourer
                : lastGlamourerEntry?.GlamourerString ?? string.Empty;
            // Glamourer string unchanged but the active file map differs; record a new entry so users get the current file map.
            var newEntry = GlamourerHistoryEntry.Create(glamourerString, versionName, snapshotInfo.CurrentFileMapId,
                b64Customize);
            glamourerHistory.Entries.Add(newEntry);
            PluginLog.Debug("Active file map differs without Glamourer change. Added history entry to capture file map.");
            addedGlamourerEntry = true;
        }

        if (customizeChanged && !addedGlamourerEntry &&
            (!string.IsNullOrEmpty(snapshotData.Glamourer) || !string.IsNullOrEmpty(lastGlamourerEntry?.GlamourerString)))
        {
            var glamourerString = hasGlamourerData
                ? snapshotData.Glamourer
                : lastGlamourerEntry?.GlamourerString ?? string.Empty;
            var newEntry = GlamourerHistoryEntry.Create(glamourerString, versionName, snapshotInfo.CurrentFileMapId,
                b64Customize);
            glamourerHistory.Entries.Add(newEntry);
            PluginLog.Debug("Customize+ changed without Glamourer change. Added history entry to bind C+ state.");
            addedGlamourerEntry = true;
        }

        if (!string.IsNullOrEmpty(b64Customize)
            && !string.Equals(lastCustomizeEntry?.CustomizeData, b64Customize, StringComparison.Ordinal))
        {
            var newEntry = CustomizeHistoryEntry.CreateFromBase64(b64Customize, snapshotData.Customize,
                lastCustomizeEntry == null ? "First profile" : "New profile");
            customizeHistory.Entries.Add(newEntry);
            PluginLog.Debug("New Customize+ version detected. Appending to history.");
        }

        snapshotInfo.LastUpdate = now.ToString("o", CultureInfo.InvariantCulture);

        if (!SaveSnapshotToDiskCore(capture.SnapshotPath, snapshotInfo, glamourerHistory, customizeHistory))
            throw new IOException($"Failed to save all snapshot state files in '{capture.SnapshotPath}'.");

        var isWaiting = capture is { Request: not null, UseMareFileCache: true } && stillMissing.Count > 0;
        if (isWaiting)
            capture.Request!.Missing = new MissingLookFiles(capture.SnapshotPath, snapshotInfo.CurrentFileMapId!, stillMissing);

        // Wearing it says that it worked.
        if (isNewSnapshot && !capture.IsUnlisted)
            Notify.Success($"New look for '{capture.CharacterName}' created successfully.");
        else if (addedGlamourerEntry && !capture.IsUnlisted)
            Notify.Success($"Look for '{capture.CharacterName}' updated: {versionName}.");
        else if (!capture.IsUnlisted)
            Notify.Info($"The look of '{capture.CharacterName}' is saved already. Nothing is new since then.");

        if (foundSounds > 0)
            Notify.Info($"{foundSounds} sound(s) of the dances of '{capture.CharacterName}' did not come from the sync plugin and were taken from your installed mods or other looks.");

        if (missingSounds.Length > 0)
            Notify.Warning(
                $"The look of '{capture.CharacterName}' is missing {missingSounds.Length} sound(s), e.g. '{missingSounds[0]}'. "
                + (missingSounds.Any(AnimationSounds.IsMusic)
                    ? "Sync plugins cannot send music of this kind. Install the same dance mod, it can stay off, then save the look again."
                    : "Allow sounds for this person in the sync plugin and ask them to do the dance once, or install the same mod. Then save the look again."));

        if (skippedMissingFiles.Count > 0)
        {
            var parts = string.Join(", ", LookVersionComparer.GetKinds(skippedMissingFiles).Select(kind => $"{kind.Name} ({kind.Paths.Count})"));
            Notify.Warning(capture.IsRemembered
                ? $"{skippedMissingFiles.Count} file(s) of this look are not in the folders of your sync plugins anymore: {parts}. The rest is there."
                : $"The look of '{capture.CharacterName}' was saved, but {skippedMissingFiles.Count} file(s) are not downloaded yet: {parts}. "
                  + (isWaiting ? "Dellow adds them by itself as soon as the sync plugin has them." : "Wait until the sync plugin has loaded everything, then save again.")
                  + " Sounds and animations can also be paused there.");
        }

        return capture.SnapshotPath;
    }

    /// <summary> Says that a disk is too full before anything is copied, and not after minutes. </summary>
    private static void CheckFreeSpace(SnapshotPaths paths, IEnumerable<string?> sources)
    {
        const long reserve = 100L << 20;
        long free;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(paths.RootPath))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Not every place has a letter, for example in a network.
            return;
        }

        var needed = sources.Sum(source => !string.IsNullOrEmpty(source) && new FileInfo(source) is { Exists: true } file ? file.Length : 0L);
        if (needed > 0 && needed + reserve > free)
            throw new IOException($"The disk is too full. The look needs {LookSizes.Describe(needed)}, and only {LookSizes.Describe(free)} are free on "
                                  + $"{Path.GetPathRoot(Path.GetFullPath(paths.RootPath))}");
    }

    /// <summary> Copies several files at once, because most of the time goes to opening hundreds of small ones. </summary>
    /// <param name="existingHashes"> The files that are there already. The copied ones are added. </param>
    private static void CopyFiles(SnapshotData data, SnapshotPaths paths, HashSet<string> existingHashes, Action<float>? progress)
    {
        var files = data.FileReplacements.Where(file => !existingHashes.Contains(file.Value))
            .DistinctBy(file => file.Value, StringComparer.OrdinalIgnoreCase)
            .Select(file => (Hash: file.Value, Source: data.ResolvedPaths.GetValueOrDefault(file.Value), Target: paths.GetPreferredHashedFilePath(file.Value, file.Key)))
            .Where(file => !string.IsNullOrEmpty(file.Source) && File.Exists(file.Source)).ToArray();
        var done = 0;
        try
        {
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = CopiesAtOnce }, file =>
            {
                CopyFile(file.Source!, file.Target);
                progress?.Invoke(ReadProgressShare + (1f - ReadProgressShare) * Interlocked.Increment(ref done) / files.Length);
            });
        }
        catch (AggregateException ex)
        {
            // The others only say the same, for example that the disk is full.
            ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }

        existingHashes.UnionWith(files.Select(file => file.Hash));
    }

    /// <summary> An interrupted copy must not look like a complete file to the next save. </summary>
    private static void CopyFile(string sourcePath, string targetPath)
    {
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(targetPath);
        try
        {
            AtomicFileUtil.CopyWritable(sourcePath, temporaryPath);
            File.Move(temporaryPath, targetPath, true);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    private static bool IsSameMap(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
        => left.Count == right.Count && left.All(file => right.TryGetValue(file.Key, out var other)
                                                         && string.Equals(other, file.Value, StringComparison.OrdinalIgnoreCase));

    private static bool HasMods(SnapshotInfo snapshotInfo)
        => snapshotInfo.FileReplacements.Count > 0 || snapshotInfo.FileSwaps.Count > 0
           || !string.IsNullOrEmpty(snapshotInfo.ManipulationString);

    private SnapshotData? BuildSnapshotData(SnapshotCapture capture, Action<float> progress)
    {
        if (capture.UseLiveData)
        {
            if (capture.LiveState == null)
                return null;

            // Penumbra maps and actor state are frozen together; file enumeration and hashing remain on the worker.
            return capture.UseResourcePaths
                ? _liveSnapshotDataBuilder.Build(capture.LiveState, capture.PenumbraPaths.ResourcePaths, progress)
                : _collectionSnapshotDataBuilder.Build(capture.LiveState, capture.PenumbraPaths.CollectionFiles,
                    progress);
        }

        return capture.MareData;
    }

    private static SnapshotData NormalizeSnapshotData(SnapshotData snapshotData)
    {
        if (snapshotData.FileReplacements.Values.Any(hash => !SnapshotBlobUtil.TryNormalizeBlobId(hash, out _)))
            throw new InvalidDataException("Snapshot data contains an invalid file hash.");

        var fileReplacements = GamePathUtil.NormalizeFileMap(snapshotData.FileReplacements);
        var fileSwaps = GamePathUtil.NormalizeFileSwaps(snapshotData.FileSwaps);
        foreach (var gamePath in fileSwaps.Keys)
            fileReplacements.Remove(gamePath);

        return snapshotData with
        {
            FileReplacements = fileReplacements,
            FileSwaps = fileSwaps
        };
    }

    private static (int? WorldId, string? WorldName) ResolveHomeWorld(ICharacter character, string charaName)
    {
        int? resolvedWorldId = null;
        string? resolvedWorldName = null;

        try
        {
            if (character is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter pc)
            {
                var worldId = (int)pc.HomeWorld.RowId;
                if (worldId > 0)
                {
                    resolvedWorldId = worldId;
                    var worldName = ExcelWorldHelper.GetName((uint)worldId);
                    if (!string.IsNullOrWhiteSpace(worldName))
                        resolvedWorldName = worldName;
                }
            }
        }
        catch (Exception ex)
        {
            PluginLog.Verbose(
                $"Failed to resolve HomeWorld for {charaName}: {ex.Message}");
        }

        return (resolvedWorldId, resolvedWorldName);
    }

    private static void BackfillManipulationStrings(SnapshotInfo snapshotInfo)
    {
        if (snapshotInfo.FileMaps == null || snapshotInfo.FileMaps.Count == 0)
            return;

        foreach (var entry in snapshotInfo.FileMaps)
            if (entry.ManipulationString == null)
                entry.ManipulationString = snapshotInfo.ManipulationString;
    }

    private static void UpdateSourceWorld(SnapshotInfo snapshotInfo, int? resolvedWorldId, string? resolvedWorldName)
    {
        if (resolvedWorldId is not > 0)
            return;

        if (snapshotInfo.SourceWorldId == null || snapshotInfo.SourceWorldId <= 0
                                                || snapshotInfo.SourceWorldId != resolvedWorldId)
            snapshotInfo.SourceWorldId = resolvedWorldId;
        if (!string.IsNullOrWhiteSpace(resolvedWorldName)
            && !string.Equals(snapshotInfo.SourceWorldName, resolvedWorldName, StringComparison.Ordinal))
            snapshotInfo.SourceWorldName = resolvedWorldName;
    }

    private static Dictionary<string, string> EnsureBaseFileMap(SnapshotInfo snapshotInfo,
        GlamourerHistory glamourerHistory, CustomizeHistory customizeHistory, DateTime now)
    {
        var resolvedCurrentMap = FileMapUtil.ResolveFileMap(snapshotInfo, snapshotInfo.CurrentFileMapId);
        var resolvedCurrentFileSwaps =
            FileMapUtil.ResolveFileSwaps(snapshotInfo, snapshotInfo.CurrentFileMapId);

        // A new look gets its first file map with its first files.
        if (glamourerHistory.Entries.Count > 0 || HasMods(snapshotInfo))
            FileMapUtil.CreateBaseMapIfMissing(snapshotInfo, resolvedCurrentMap, resolvedCurrentFileSwaps, now);
        LinkToFileMaps(snapshotInfo, glamourerHistory.Entries);

        return FileMapUtil.ResolveFileMap(snapshotInfo, snapshotInfo.CurrentFileMapId);
    }

    /// <summary>
    /// Versions without a file map get the current one. That includes a map that was never written, because of a crash in
    /// an earlier version of Dellow. Loading such a version uses the current files as well.
    /// </summary>
    private static void LinkToFileMaps(SnapshotInfo snapshotInfo, IEnumerable<GlamourerHistoryEntry> entries)
    {
        if (snapshotInfo.CurrentFileMapId == null)
            return;

        var mapIds = snapshotInfo.FileMaps.Select(map => map.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasCurrentMap = mapIds.Contains(snapshotInfo.CurrentFileMapId);
        foreach (var entry in entries)
            if (string.IsNullOrEmpty(entry.FileMapId) || (hasCurrentMap && !mapIds.Contains(entry.FileMapId)))
                entry.FileMapId = snapshotInfo.CurrentFileMapId;
    }

    private static bool UpdateFileMaps(SnapshotInfo snapshotInfo, SnapshotData snapshotData,
        Dictionary<string, string> resolvedCurrentMap, Dictionary<string, string> resolvedCurrentFileSwaps,
        bool includeRemovals, DateTime now)
    {
        var incomingFileMap = new Dictionary<string, string>(snapshotData.FileReplacements,
            StringComparer.OrdinalIgnoreCase);
        var incomingFileSwaps = new Dictionary<string, string>(snapshotData.FileSwaps,
            StringComparer.OrdinalIgnoreCase);
        foreach (var gamePath in incomingFileSwaps.Keys)
            incomingFileMap.Remove(gamePath);
        var mapChanges = FileMapUtil.CalculateChanges(resolvedCurrentMap, incomingFileMap, includeRemovals);
        var fileSwapChanges = FileMapUtil.CalculateChanges(resolvedCurrentFileSwaps, incomingFileSwaps,
            includeRemovals);
        var fileMapChanged = mapChanges.Any() || fileSwapChanges.Any();

        var fileMaps = snapshotInfo.FileMaps ?? new List<FileMapEntry>();
        snapshotInfo.FileMaps = fileMaps;
        var currentMapEntry = fileMaps.FirstOrDefault(m =>
            string.Equals(m.Id, snapshotInfo.CurrentFileMapId, StringComparison.OrdinalIgnoreCase));
        var currentManipulation = currentMapEntry?.ManipulationString ?? snapshotInfo.ManipulationString;
        var manipChanged = !string.Equals(currentManipulation, snapshotData.Manipulation, StringComparison.Ordinal);
        // The first version needs a file map even without mods, so that it stays without them when some are added later.
        var mapChanged = fileMapChanged || manipChanged || currentMapEntry == null;
        if (mapChanged)
        {
            if (currentMapEntry != null && currentMapEntry.ManipulationString == null)
                currentMapEntry.ManipulationString = currentManipulation;

            var newMapId = Guid.NewGuid().ToString("N");
            fileMaps.Add(new FileMapEntry
            {
                Id = newMapId,
                BaseId = currentMapEntry?.Id,
                Changes = mapChanges,
                FileSwapChanges = fileSwapChanges,
                Timestamp = now.ToString("o", CultureInfo.InvariantCulture),
                ManipulationString = snapshotData.Manipulation
            });
            snapshotInfo.CurrentFileMapId = newMapId;
        }
        else if (currentMapEntry != null && currentMapEntry.ManipulationString == null)
        {
            currentMapEntry.ManipulationString = snapshotData.Manipulation;
        }

        resolvedCurrentMap = FileMapUtil.ResolveFileMap(snapshotInfo, snapshotInfo.CurrentFileMapId);
        snapshotInfo.FileReplacements = new Dictionary<string, string>(resolvedCurrentMap,
            StringComparer.OrdinalIgnoreCase);
        snapshotInfo.FileSwaps =
            FileMapUtil.ResolveFileSwaps(snapshotInfo, snapshotInfo.CurrentFileMapId);

        return mapChanged;
    }

    private static void BackfillSnapshotDataFromPenumbra(SnapshotData snapshotData, PenumbraPathState penumbraPaths,
        Action<float> progress)
    {
        if (snapshotData.FileReplacements.Count == 0)
            return;

        var resolvedByGamePath = penumbraPaths.CollectionFiles;
        if (resolvedByGamePath.Count == 0)
        {
            if (penumbraPaths.ResourcePaths.Count > 0)
            {
                resolvedByGamePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (resolvedPath, gamePaths) in penumbraPaths.ResourcePaths)
                {
                    foreach (var gamePath in gamePaths)
                    {
                        if (!resolvedByGamePath.ContainsKey(gamePath))
                            resolvedByGamePath[gamePath] = resolvedPath;
                    }
                }
            }
        }

        if (resolvedByGamePath.Count == 0)
            return;

        int backfilled = 0;
        int mismatched = 0;
        int skippedVerify = 0;

        foreach (var (gamePath, expectedHash) in snapshotData.FileReplacements.ToList().WithProgress(progress))
        {
            if (snapshotData.ResolvedPaths.ContainsKey(expectedHash))
                continue;

            if (!resolvedByGamePath.TryGetValue(gamePath, out var filePath))
                continue;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                continue;

            var isSha1 = expectedHash.Length == 40;
            var resolvedHash = expectedHash;
            if (isSha1)
            {
                var actualHash = FileHashes.Get(filePath);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    mismatched++;

                resolvedHash = actualHash;
                snapshotData.FileReplacements[gamePath] = actualHash;
            }
            else
            {
                skippedVerify++;
                snapshotData.FileReplacements[gamePath] = expectedHash;
            }

            if (!snapshotData.ResolvedPaths.ContainsKey(resolvedHash))
                snapshotData.ResolvedPaths[resolvedHash] = filePath;

            backfilled++;
        }

        if (backfilled > 0)
        {
            var skippedMessage = skippedVerify > 0 ? $", hash verification skipped: {skippedVerify}" : "";
            PluginLog.Debug(
                $"[Dellow] Backfilled {backfilled} file(s) from Penumbra for snapshot; hash mismatches: {mismatched}{skippedMessage}.");
        }
    }

    public bool RenameSnapshot(string oldPath, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            Notify.Error("New look name cannot be empty.");
            return false;
        }

        // A save that is still running writes into the old folder.
        using var block = BlockChanges();
        try
        {
            var parent = Path.GetDirectoryName(oldPath)!;
            var sanitizedName = PathSanitizer.SanitizeFileSystemName(newName, string.Empty);
            if (!string.Equals(sanitizedName, newName, StringComparison.Ordinal))
            {
                Notify.Error("Look names cannot end with a space or a dot, or contain any of these: \\ / : * ? \" < > |");
                return false;
            }

            var newPath = Path.CombineSafely(parent, sanitizedName);
            var oldName = Path.GetFileName(oldPath);
            // Changing only the case finds the look itself.
            if (Directory.Exists(newPath) && !string.Equals(oldName, sanitizedName, StringComparison.OrdinalIgnoreCase))
            {
                Notify.Error("You already have a look with that name.");
                return false;
            }

            Directory.Move(oldPath, newPath);
            Notify.Success($"Look '{oldName}' renamed to '{newName}'.");
            return true;
        }
        catch (Exception e)
        {
            Notify.Error($"Could not rename look.\n{e.Message}");
            PluginLog.Error($"Could not rename snapshot: {e}");
            return false;
        }
    }

    public async Task<string> CopySnapshotAsync(string snapshotPath, string newName, Action<float>? progress = null)
    {
        var newPath = Path.CombineSafely(_configuration.WorkingDirectory, newName);
        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(newPath))
                throw new IOException("You already have a look with that name.");

            var stagingPath = SnapshotStagingUtil.Create(_configuration.WorkingDirectory);
            try
            {
                var files = new DirectoryInfo(snapshotPath).GetFiles("*", SearchOption.AllDirectories);
                var modFiles = Path.GetFullPath(SnapshotPaths.From(snapshotPath).FilesDirectory) + Path.DirectorySeparatorChar;
                var totalBytes = Math.Max(1L, files.Sum(file => file.Length));
                var copiedBytes = 0L;
                foreach (var file in files)
                {
                    var target = Path.Combine(stagingPath, Path.GetRelativePath(snapshotPath, file.FullName));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    // Pictures and lists can change later, and the mod files cannot.
                    if (!file.FullName.StartsWith(modFiles, StringComparison.OrdinalIgnoreCase) || !SharedLookFiles.TryShare(file.FullName, target))
                        AtomicFileUtil.CopyWritable(file.FullName, target);
                    copiedBytes += file.Length;
                    progress?.Invoke(copiedBytes / (float)totalBytes);
                }

                // Nobody wore the copy yet.
                File.Delete(SnapshotPaths.From(stagingPath).WornFile);
                var (info, glamourerHistory, customizeHistory) = await ReadStateAsync(stagingPath).ConfigureAwait(false);
                // Otherwise it could be the copy that gets the next save of this character.
                info.IsRememberedLook = true;
                if (!SaveSnapshotToDiskCore(stagingPath, info, glamourerHistory, customizeHistory))
                    throw new IOException("Could not save the copy.");
                Directory.Move(stagingPath, newPath);
            }
            finally
            {
                if (Directory.Exists(stagingPath))
                    SnapshotStagingUtil.Delete(stagingPath);
            }

            return newPath;
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    public async Task<HistoryEntryDeletionResult> DeleteHistoryEntryAsync(string snapshotPath,
        HistoryEntryBase entry, bool deleteUniqueGlamourerFiles)
    {
        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await DeleteHistoryEntryCoreAsync(snapshotPath, entry, deleteUniqueGlamourerFiles)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Failed to delete history entry from '{snapshotPath}': {ex}");
            return new HistoryEntryDeletionResult(false, ErrorMessage: ex.Message);
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    public async Task ChangeSnapshotAsync(string snapshotPath,
        Action<SnapshotInfo, GlamourerHistory, CustomizeHistory> change)
    {
        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (info, glamourerHistory, customizeHistory) = await ReadStateAsync(snapshotPath).ConfigureAwait(false);
            change(info, glamourerHistory, customizeHistory);
            if (!SaveSnapshotToDiskCore(snapshotPath, info, glamourerHistory, customizeHistory))
                throw new IOException("Could not save the changed look.");
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    private static async Task<(SnapshotInfo, GlamourerHistory, CustomizeHistory)> ReadStateAsync(string snapshotPath)
    {
        var paths = SnapshotPaths.From(snapshotPath);
        var snapshotInfo = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false)
                           ?? throw new InvalidDataException("Snapshot state is missing.");
        var glamourerHistory = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile)
            .ConfigureAwait(false) ?? new GlamourerHistory();
        var customizeHistory = await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile)
            .ConfigureAwait(false) ?? new CustomizeHistory();
        NormalizeState(snapshotInfo, glamourerHistory, customizeHistory);
        return (snapshotInfo, glamourerHistory, customizeHistory);
    }

    private async Task<HistoryEntryDeletionResult> DeleteHistoryEntryCoreAsync(string snapshotPath,
        HistoryEntryBase entry, bool deleteUniqueGlamourerFiles)
    {
        var paths = SnapshotPaths.From(snapshotPath);
        var (snapshotInfo, glamourerHistory, customizeHistory) = await ReadStateAsync(snapshotPath).ConfigureAwait(false);

        GlamourerHistoryEntry? deletedGlamourerEntry = null;
        if (entry is GlamourerHistoryEntry glamourerEntry)
        {
            var index = FindHistoryEntryIndex(glamourerHistory.Entries, glamourerEntry);
            if (index < 0)
                return new HistoryEntryDeletionResult(false, ErrorMessage: "The Glamourer history entry no longer exists.");

            deletedGlamourerEntry = glamourerHistory.Entries[index];
            glamourerHistory.Entries.RemoveAt(index);
        }
        else if (entry is CustomizeHistoryEntry customizeEntry)
        {
            var index = FindHistoryEntryIndex(customizeHistory.Entries, customizeEntry);
            if (index < 0)
                return new HistoryEntryDeletionResult(false, ErrorMessage: "The Customize+ history entry no longer exists.");

            customizeHistory.Entries.RemoveAt(index);
        }
        else
        {
            return new HistoryEntryDeletionResult(false, ErrorMessage: "Unsupported history entry type.");
        }

        var updatedSnapshotInfo = snapshotInfo;
        var cleanupPlanned = false;
        string? cleanupSkippedReason = null;
        if (deletedGlamourerEntry != null)
        {
            // A version that points to nothing would keep all files forever.
            LinkToFileMaps(snapshotInfo, glamourerHistory.Entries.Append(deletedGlamourerEntry));
            cleanupPlanned = TryBuildHistoryDeletionPlan(snapshotInfo, deletedGlamourerEntry, glamourerHistory,
                out updatedSnapshotInfo, out var planError);
            if (!cleanupPlanned)
            {
                updatedSnapshotInfo = snapshotInfo;
                if (deleteUniqueGlamourerFiles)
                    cleanupSkippedReason = planError;
            }
        }

        if (!SaveSnapshotToDiskCore(snapshotPath, updatedSnapshotInfo, glamourerHistory, customizeHistory))
            return new HistoryEntryDeletionResult(false, ErrorMessage: "Could not save the changed look.");

        if (deletedGlamourerEntry != null)
            LookVersionPhotos.TryDelete(snapshotPath, deletedGlamourerEntry);
        if (!deleteUniqueGlamourerFiles || !cleanupPlanned)
            return new HistoryEntryDeletionResult(true, CleanupSkippedReason: cleanupSkippedReason);

        // Read again, to be sure that no other version of the saved look needs them.
        var result = await DeleteUnusedFilesCoreAsync(snapshotPath).ConfigureAwait(false);
        return result with { CleanupSkippedReason = result.CleanupSkippedReason ?? cleanupSkippedReason };
    }

    public async Task<HistoryEntryDeletionResult> DeleteUnusedFilesAsync(string snapshotPath)
    {
        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await DeleteUnusedFilesCoreAsync(snapshotPath).ConfigureAwait(false);
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    private async Task<HistoryEntryDeletionResult> DeleteUnusedFilesCoreAsync(string snapshotPath)
    {
        IReadOnlyList<string> unusedFiles;
        try
        {
            var (info, glamourerHistory, _) = await ReadStateAsync(snapshotPath).ConfigureAwait(false);
            unusedFiles = FindUnusedFiles(SnapshotPaths.From(snapshotPath), info, glamourerHistory);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Unused file cleanup skipped for '{snapshotPath}': {ex.Message}");
            return new HistoryEntryDeletionResult(true, CleanupSkippedReason: ex.Message);
        }

        // Characters that wear a deleted version would lose its files the next time they are drawn.
        var filesInUse = _getFilesInUse().Where(Path.IsPathRooted).Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletedFileCount = 0;
        var failedFileCount = 0;
        var keptFileCount = 0;
        foreach (var path in unusedFiles)
        {
            if (filesInUse.Contains(path))
            {
                keptFileCount++;
                continue;
            }

            try
            {
                AtomicFileUtil.MakeWritable(path);
                File.Delete(path);
                deletedFileCount++;
            }
            catch (Exception ex)
            {
                failedFileCount++;
                PluginLog.Error($"Could not delete unused snapshot file '{path}': {ex}");
            }
        }

        return new HistoryEntryDeletionResult(true, deletedFileCount, failedFileCount, KeptFileCount: keptFileCount);
    }

    /// <summary> The files of a look that no version and no replaced material needs. </summary>
    /// <exception cref="Exception"> If that cannot be said for sure. </exception>
    private static IReadOnlyList<string> FindUnusedFiles(SnapshotPaths paths, SnapshotInfo info, GlamourerHistory glamourerHistory)
    {
        if (!TryCollectReferencedBlobIds(info, glamourerHistory, out var used, out var error))
            throw new InvalidDataException(error);

        foreach (var fix in MaterialFixStore.ReadOrThrow(paths))
            AddBlobIds(fix.Files, used);
        return SnapshotBlobUtil.FindAllManagedBlobPaths(paths.FilesDirectory).Where(file => !used.Contains(file.BlobId))
            .Select(file => Path.GetFullPath(file.Path)).ToArray();
    }

    private static void NormalizeState(SnapshotInfo snapshotInfo, GlamourerHistory glamourerHistory,
        CustomizeHistory customizeHistory)
    {
        snapshotInfo.FileMaps ??= new List<FileMapEntry>();
        snapshotInfo.FileReplacements ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        snapshotInfo.FileSwaps ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        snapshotInfo.SourceMods ??= new List<SourceMod>();
        glamourerHistory.Entries ??= new List<GlamourerHistoryEntry>();
        customizeHistory.Entries ??= new List<CustomizeHistoryEntry>();
    }

    private static int FindHistoryEntryIndex<T>(IReadOnlyList<T> entries, T requestedEntry)
        where T : HistoryEntryBase
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var candidate = entries[i];
            if (EqualityComparer<T>.Default.Equals(candidate, requestedEntry))
                return i;
        }

        return -1;
    }

    private static bool TryBuildHistoryDeletionPlan(SnapshotInfo snapshotInfo,
        GlamourerHistoryEntry deletedEntry, GlamourerHistory remainingGlamourer,
        out SnapshotInfo updatedSnapshotInfo, out string? error)
    {
        updatedSnapshotInfo = snapshotInfo;
        error = null;

        if (!TryResolveHistoryFileMap(snapshotInfo, deletedEntry, out _, out error))
            return false;

        var targetMapId = deletedEntry.FileMapId ?? snapshotInfo.CurrentFileMapId;
        var currentMapBelongsOnlyToDeletedEntry = !string.IsNullOrEmpty(targetMapId)
                                                  && string.Equals(snapshotInfo.CurrentFileMapId, targetMapId,
                                                      StringComparison.OrdinalIgnoreCase)
                                                  && !remainingGlamourer.Entries.Any(remaining =>
                                                      HistoryEntryUsesMap(remaining, targetMapId,
                                                          snapshotInfo.CurrentFileMapId));

        if (currentMapBelongsOnlyToDeletedEntry)
        {
            var replacement = remainingGlamourer.Entries.LastOrDefault(e => !string.IsNullOrEmpty(e.FileMapId));
            if (replacement == null)
            {
                updatedSnapshotInfo = snapshotInfo with
                {
                    CurrentFileMapId = null,
                    FileReplacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    FileSwaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ManipulationString = string.Empty
                };
            }
            else
            {
                if (!TryResolveHistoryFileMap(snapshotInfo, replacement, out var replacementMap, out error))
                    return false;

                var replacementMapId = replacement.FileMapId;
                try
                {
                    updatedSnapshotInfo = snapshotInfo with
                    {
                        CurrentFileMapId = replacementMapId,
                        FileReplacements = new Dictionary<string, string>(replacementMap,
                            StringComparer.OrdinalIgnoreCase),
                        FileSwaps = FileMapUtil.ResolveFileSwaps(snapshotInfo, replacementMapId),
                        ManipulationString = FileMapUtil.ResolveManipulation(snapshotInfo, replacementMapId)
                    };
                }
                catch (Exception ex)
                {
                    error = $"replacement file-map validation failed ({ex.Message}); no files were deleted";
                    updatedSnapshotInfo = snapshotInfo;
                    return false;
                }
            }
        }

        if (!TryCollectReferencedBlobIds(updatedSnapshotInfo, remainingGlamourer, out _, out error))
            return false;

        return true;
    }

    private static bool TryCollectReferencedBlobIds(SnapshotInfo snapshotInfo, GlamourerHistory glamourerHistory,
        out HashSet<string> referencedBlobIds, out string? error)
    {
        referencedBlobIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        error = null;

        foreach (var entry in glamourerHistory.Entries)
        {
            if (!TryResolveHistoryFileMap(snapshotInfo, entry, out var fileMap, out error))
                return false;
            AddBlobIds(fileMap, referencedBlobIds);
        }

        if (!string.IsNullOrEmpty(snapshotInfo.CurrentFileMapId) || snapshotInfo.FileReplacements.Count > 0)
        {
            if (!TryResolveFileMapStrict(snapshotInfo, snapshotInfo.CurrentFileMapId, out var currentMap, out error))
                return false;
            AddBlobIds(currentMap, referencedBlobIds);
        }

        return true;
    }

    /// <summary> Everything that any version of a look needs. </summary>
    /// <exception cref="InvalidDataException"> If the look is damaged. </exception>
    public static UsedLookFiles ReadUsedFiles(string snapshotPath)
    {
        var (info, glamourerHistory, _) = ReadStateAsync(snapshotPath).GetAwaiter().GetResult();
        var gamePaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var newest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapIds = glamourerHistory.Entries.Select(entry => entry.FileMapId ?? info.CurrentFileMapId)
            .DefaultIfEmpty(info.CurrentFileMapId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var newestMapId = glamourerHistory.Entries.LastOrDefault()?.FileMapId ?? info.CurrentFileMapId;
        foreach (var mapId in mapIds)
        {
            if (!TryResolveFileMapStrict(info, mapId, out var files, out var error))
                throw new InvalidDataException(error);

            Add(files);
            if (string.Equals(mapId, newestMapId, StringComparison.OrdinalIgnoreCase))
                AddBlobIds(files, newest);
        }

        var paths = SnapshotPaths.From(snapshotPath);
        foreach (var fix in MaterialFixStore.Read(paths))
            Add(fix.Files);
        IReadOnlyList<string> unusedFiles = [];
        try
        {
            unusedFiles = FindUnusedFiles(paths, info, glamourerHistory);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"The unused files of '{snapshotPath}' could not be found: {ex.Message}");
        }

        return new UsedLookFiles(gamePaths.ToDictionary(item => item.Key, IReadOnlyList<string> (item) => item.Value.ToArray(),
            StringComparer.OrdinalIgnoreCase), newest, unusedFiles);

        void Add(IReadOnlyDictionary<string, string> files)
        {
            foreach (var (gamePath, hash) in files)
                if (SnapshotBlobUtil.TryNormalizeBlobId(hash, out var blobId))
                {
                    if (!gamePaths.TryGetValue(blobId, out var known))
                        gamePaths[blobId] = known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    known.Add(gamePath);
                }
        }
    }

    private static bool TryResolveHistoryFileMap(SnapshotInfo snapshotInfo, HistoryEntryBase entry,
        out Dictionary<string, string> fileMap, out string? error)
        => TryResolveFileMapStrict(snapshotInfo, entry.FileMapId ?? snapshotInfo.CurrentFileMapId, out fileMap,
            out error);

    private static bool TryResolveFileMapStrict(SnapshotInfo snapshotInfo, string? fileMapId,
        out Dictionary<string, string> fileMap, out string? error)
    {
        fileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        try
        {
            if (!string.IsNullOrEmpty(fileMapId))
            {
                if (!FileMapUtil.TryResolveFileMap(snapshotInfo, fileMapId, out fileMap))
                {
                    error = $"file map '{fileMapId}' could not be resolved; no files were deleted";
                    return false;
                }

                return true;
            }

            fileMap = FileMapUtil.ResolveFileMap(snapshotInfo, null);
            return true;
        }
        catch (Exception ex)
        {
            error = $"file-map validation failed ({ex.Message}); no files were deleted";
            return false;
        }
    }

    private static bool HistoryEntryUsesMap(HistoryEntryBase entry, string mapId, string? currentMapId)
        => string.Equals(entry.FileMapId ?? currentMapId, mapId, StringComparison.OrdinalIgnoreCase);

    private static void AddBlobIds(IReadOnlyDictionary<string, string> fileMap, ISet<string> blobIds)
    {
        foreach (var hash in fileMap.Values)
            if (SnapshotBlobUtil.TryNormalizeBlobId(hash, out var blobId))
                blobIds.Add(blobId);
    }

    public void SaveSnapshotToDisk(string snapshotPath, SnapshotInfo info, GlamourerHistory glamourerHistory,
        CustomizeHistory customizeHistory)
    {
        _snapshotMutationGate.Wait();
        try
        {
            if (!SaveSnapshotToDiskCore(snapshotPath, info, glamourerHistory, customizeHistory))
                throw new IOException($"Failed to save all snapshot state files in '{snapshotPath}'.");
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    private static bool SaveSnapshotToDiskCore(string snapshotPath, SnapshotInfo info,
        GlamourerHistory glamourerHistory, CustomizeHistory customizeHistory)
    {
        var paths = SnapshotPaths.From(snapshotPath);
        // The histories point to file maps in the look. After a crash, a map without a version does no harm, unlike the other
        // way around.
        return JsonUtil.SerializeAll(
            (info, paths.SnapshotFile),
            (glamourerHistory, paths.GlamourerHistoryFile),
            (customizeHistory, paths.CustomizeHistoryFile));
    }

    private sealed record SnapshotCapture(
        string CharacterName,
        int ObjectIndex,
        int? WorldId,
        string? WorldName,
        string SnapshotPath,
        bool UseLiveData,
        bool UseResourcePaths,
        bool UseMareFileCache,
        SnapshotLiveState? LiveState,
        SnapshotData? MareData,
        PenumbraPathState PenumbraPaths,
        string ModDirectory,
        // Worn some time ago, so what was saved last can be something else.
        bool IsRemembered = false)
    {
        /// <summary> Whether it is only made to be worn, and does not get into the album. </summary>
        public bool IsUnlisted { get; init; }

        public LookSaveRequest? Request { get; init; }
    }

}
