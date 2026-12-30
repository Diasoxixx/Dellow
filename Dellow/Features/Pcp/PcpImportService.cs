using System.IO.Compression;
using Newtonsoft.Json.Linq;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.Features.Pcp;

internal sealed class PcpImportService
{
    private readonly Configuration _configuration;
    private readonly ISnapshotFileService _snapshotFileService;
    private readonly Action _snapshotsUpdatedCallback;

    public PcpImportService(Configuration configuration, ISnapshotFileService snapshotFileService,
        Action snapshotsUpdatedCallback)
    {
        _configuration = configuration;
        _snapshotFileService = snapshotFileService;
        _snapshotsUpdatedCallback = snapshotsUpdatedCallback;
    }

    public string? ImportPcp(string filePath, Action<float>? progress)
    {
        if (!SnapshotImportUtil.TryAcquireImportLock(out var importLease))
        {
            Notify.Info("Another look import is already in progress.");
            return null;
        }

        string? snapshotPath = null;
        try
        {
            if (!File.Exists(filePath))
            {
                Notify.Error($"PCP file not found: {filePath}");
                return null;
            }

            using var archive = OpenArchive(filePath);

            var metadata = ArchiveUtil.ReadJsonEntry<PcpMetadata>(archive, "meta.json", Notify.Error,
                "Invalid PCP file: missing meta.json", "Failed to parse meta.json from PCP file.");
            if (metadata == null) return null;

            // The first version of Penumbra with these files had another name for it.
            const string characterFile = "character.json", oldCharacterFile = "collection.json";
            var characterData = ArchiveUtil.ReadJsonEntry<PcpCharacterData>(archive,
                ArchiveUtil.FindEntry(archive, characterFile) == null && ArchiveUtil.FindEntry(archive, oldCharacterFile) != null
                    ? oldCharacterFile
                    : characterFile, Notify.Error,
                "Invalid PCP file: missing character.json", "Failed to parse character.json from PCP file.");
            if (characterData == null) return null;

            var modData = ReadModData(archive, metadata);
            if (modData == null) return null;

            var entries = FindEntries(archive, modData);
            SnapshotImportUtil.CheckSize(entries.Values.Distinct().Select(entry => entry.Length), _configuration.WorkingDirectory);
            snapshotPath = CreateSnapshotDirectory(metadata.Name);
            var paths = SnapshotPaths.From(snapshotPath);
            Directory.CreateDirectory(paths.FilesDirectory);

            var gamePathToHashMap = ExtractFiles(entries, paths.FilesDirectory, progress);

            var snapshotInfo = CreateSnapshotInfo(characterData, gamePathToHashMap, modData);

            var customizeHistory = new CustomizeHistory();
            if (characterData.CustomizePlus != null)
                customizeHistory = CreateCustomizeHistory(characterData);
            var customizeData = customizeHistory.Entries.LastOrDefault()?.CustomizeData ?? string.Empty;

            var glamourerHistory = CreateGlamourerHistory(characterData, snapshotInfo.CurrentFileMapId, customizeData);

            _snapshotFileService.SaveSnapshotToDisk(paths.RootPath, snapshotInfo, glamourerHistory, customizeHistory);

            var importedPath = snapshotPath;
            var importedSnapshotName = Path.GetFileName(snapshotPath);
            snapshotPath = null;
            _snapshotsUpdatedCallback();
            Notify.Success(
                $"Successfully imported '{Path.GetFileName(filePath)}' as new look '{importedSnapshotName}'.");
            return importedPath;
        }
        catch (Exception ex)
        {
            if (snapshotPath != null)
                RemoveIncompleteSnapshot(snapshotPath);

            Notify.Error($"Could not import '{Path.GetFileName(filePath)}'.\n{SnapshotImportUtil.DescribeProblem(ex)}");
            PluginLog.Error($"Failed during PCP import for file: {Path.GetFileName(filePath)}: {ex}");
            return null;
        }
        finally
        {
            importLease!.Dispose();
        }
    }

    private static ZipArchive OpenArchive(string filePath)
    {
        try
        {
            return ZipFile.OpenRead(filePath);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("This is not a PCP file, or it is not complete. Try to get it again.", ex);
        }
    }

    private string CreateSnapshotDirectory(string description)
    {
        var snapshotDirName = SnapshotImportUtil.SanitizeDirectoryName(description, "PCP_Import");
        return SnapshotImportUtil.CreateUniqueSnapshotDirectory(_configuration.WorkingDirectory, snapshotDirName);
    }

    private static PcpModData? ReadModData(ZipArchive archive, PcpMetadata metadata)
    {
        if (metadata.FileVersion >= 4)
            return metadata.DefaultData ?? new PcpModData();

        return ArchiveUtil.ReadJsonEntry<PcpModData>(archive, "default_mod.json", Notify.Error,
            "Invalid PCP file: missing default_mod.json", "Failed to parse default_mod.json from PCP file.");
    }

    private static SnapshotInfo CreateSnapshotInfo(PcpCharacterData characterData,
        Dictionary<string, string> gamePathToHashMap, PcpModData modData)
    {
        var manipulationString = string.Empty;
        var manipulations = modData.Manipulations ?? [];
        if (manipulations.Count > 0)
            try
            {
                manipulationString = ConvertPcpManipulationsToPenumbraFormat(manipulations);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Failed to process manipulations from PCP: {ex.Message}");
            }

        var actor = characterData.Actor ?? new PcpActor();
        var sourceActor = string.IsNullOrWhiteSpace(actor.PlayerName) ? "PCP Import" : actor.PlayerName;
        var sourceWorld = actor.HomeWorld is > 0 and < PcpActor.AnyWorld ? actor.HomeWorld : (int?)null;
        return SnapshotImportUtil.BuildSnapshotInfo(sourceActor, sourceWorld, manipulationString, gamePathToHashMap,
            GamePathUtil.NormalizeFileSwaps(modData.FileSwaps ?? new Dictionary<string, string>()));
    }

    private static string ConvertPcpManipulationsToPenumbraFormat(List<JObject> pcpManipulations)
    {
        // Penumbra manipulation v0 is Base64(GZip(version byte + JSON)).
        var manipulationsJson = JsonConvert.SerializeObject(pcpManipulations);
        var jsonBytes = Encoding.UTF8.GetBytes(manipulationsJson);

        using var resultStream = new MemoryStream();
        using (var gzipStream = new GZipStream(resultStream, CompressionMode.Compress))
        {
            gzipStream.WriteByte(0);
            gzipStream.Write(jsonBytes, 0, jsonBytes.Length);
        }

        return Convert.ToBase64String(resultStream.ToArray());
    }

    private static GlamourerHistory CreateGlamourerHistory(PcpCharacterData characterData, string? fileMapId,
        string? customizeData)
    {
        var history = new GlamourerHistory();
        if (characterData.Glamourer != null)
            try
            {
                var glamourerObj = JObject.FromObject(characterData.Glamourer);

                if (glamourerObj["Version"]?.ToObject<int>() == 1 && glamourerObj["Design"] is JObject designObj)
                {
                    if (GlamourerDesignUtil.TryEncodeDesignJson(designObj, out var designBase64))
                        history.Entries.Add(GlamourerHistoryEntry.Create(designBase64, "Imported from PCP", fileMapId,
                            customizeData));
                    else
                        PluginLog.Warning("Failed to encode Glamourer Design data from PCP.");
                }
                else
                {
                    PluginLog.Debug("PCP Glamourer data is not in V1 format, attempting to import as legacy data.");
                    if (GlamourerDesignUtil.TryEncodeDesignJson(glamourerObj, out var designBase64))
                        history.Entries.Add(GlamourerHistoryEntry.Create(designBase64,
                            "Imported from PCP (Legacy Format)", fileMapId, customizeData));
                    else
                        PluginLog.Warning("Failed to encode Glamourer legacy data from PCP.");
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Failed to process Glamourer data from PCP: {ex.Message}");
            }

        // Penumbra also exports characters without Glamourer. A look without any entry could not be loaded.
        if (history.Entries.Count == 0)
            history.Entries.Add(GlamourerHistoryEntry.Create(string.Empty, "Imported from PCP (Only Mods)", fileMapId,
                customizeData));
        return history;
    }

    private static CustomizeHistory CreateCustomizeHistory(PcpCharacterData characterData)
    {
        var history = new CustomizeHistory();
        if (characterData.CustomizePlus != null)
            try
            {
                var customizePlusObj = JObject.FromObject(characterData.CustomizePlus);
                var source = customizePlusObj["Template"] ?? customizePlusObj;
                if (!CustomizePlusUtil.TryNormalizeIpcProfileJson(source.ToString(Formatting.None), out var profileJson))
                {
                    PluginLog.Warning("Failed to convert Customize+ PCP data to an IPC profile.");
                    return history;
                }

                var customizeBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(profileJson));
                history.Entries.Add(CustomizeHistoryEntry.CreateFromBase64(customizeBase64, profileJson,
                    customizePlusObj["Template"] == null ? "Imported from PCP (Legacy Format)" : "Imported from PCP"));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Failed to process Customize+ data from PCP: {ex.Message}");
            }

        return history;
    }

    /// <summary> Finds the file for each game path. </summary>
    private static Dictionary<string, ZipArchiveEntry> FindEntries(ZipArchive archive, PcpModData modData)
    {
        var entries = archive.Entries.DistinctBy(entry => ArchiveUtil.NormalizeArchivePath(entry.FullName),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(entry => ArchiveUtil.NormalizeArchivePath(entry.FullName), StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawGamePath, rawArchivePath) in modData.Files ?? [])
        {
            var gamePath = GamePathUtil.Normalize(rawGamePath);
            if (string.IsNullOrWhiteSpace(gamePath))
                throw new InvalidDataException($"PCP contains an invalid game path: '{rawGamePath}'.");

            var archivePath = ArchiveUtil.NormalizeArchivePath(rawArchivePath);
            if (string.IsNullOrWhiteSpace(archivePath))
                throw new InvalidDataException($"PCP file path is empty for '{gamePath}'.");

            result[gamePath] = entries.GetValueOrDefault(archivePath)
                               ?? throw new InvalidDataException(
                                   $"PCP archive entry '{rawArchivePath}' for '{gamePath}' is missing.");
        }

        return result;
    }

    private static Dictionary<string, string> ExtractFiles(Dictionary<string, ZipArchiveEntry> entries, string filesDir,
        Action<float>? progress)
    {
        var gamePathToHashMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<ZipArchiveEntry, string>();
        var knownHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, entry) in entries.WithProgress(progress))
        {
            if (!hashes.TryGetValue(entry, out var hash))
                hashes[entry] = hash = ExtractEntryToBlob(entry, filesDir, gamePath, knownHashes);
            gamePathToHashMap[gamePath] = hash;
        }

        return gamePathToHashMap;
    }

    private static string ExtractEntryToBlob(ZipArchiveEntry entry, string filesDir, string gamePath, HashSet<string> knownHashes)
    {
        var temporaryPath = Path.Combine(filesDir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            ArchiveUtil.ExtractEntry(entry, temporaryPath);
            var hash = PluginUtil.GetFileHash(temporaryPath);
            // The folder is new, so it only has what was extracted before.
            if (knownHashes.Add(hash))
                File.Move(temporaryPath, SnapshotBlobUtil.GetPreferredBlobPath(filesDir, hash, gamePath));

            return hash;
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    private static void RemoveIncompleteSnapshot(string snapshotPath)
    {
        try
        {
            if (Directory.Exists(snapshotPath))
                Directory.Delete(snapshotPath, true);
        }
        catch (Exception cleanupException)
        {
            PluginLog.Warning($"Failed to remove incomplete PCP import '{snapshotPath}': {cleanupException.Message}");
        }
    }
}
