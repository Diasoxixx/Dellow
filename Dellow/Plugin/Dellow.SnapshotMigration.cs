using System.IO.Compression;
using System.Threading;
using Newtonsoft.Json.Linq;
using Dellow.Common;
using Dellow.Services;

namespace Dellow;

public sealed partial class Dellow
{
    // The button in the settings can be clicked while the check at the start still runs.
    private readonly SemaphoreSlim _migrationGate = new(1, 1);

    private async Task<SnapshotFormat> DetectSnapshotFormat(string snapshotJsonPath)
    {
        try
        {
            var jsonContent = await File.ReadAllTextAsync(snapshotJsonPath);
            var jObject = JObject.Parse(jsonContent);

            if (jObject.ContainsKey("FormatVersion")) return SnapshotFormat.NewAndVersioned;

            if (
                jObject.TryGetValue("FileReplacements", out var fileReplacementsToken)
                && fileReplacementsToken is JObject fileReplacements
            )
            {
                var firstEntry = fileReplacements.Properties().FirstOrDefault();
                if (firstEntry != null)
                    return firstEntry.Value.Type switch
                    {
                        JTokenType.String => SnapshotFormat.NewButUnversioned,
                        JTokenType.Array => SnapshotFormat.Old,
                        _ => SnapshotFormat.Unknown
                    };
                // Empty FileReplacements is a valid new format
                return SnapshotFormat.NewButUnversioned;
            }

            // If it doesn't have a modern FileReplacements object, it's the old format.
            return SnapshotFormat.Old;
        }
        catch (Exception ex)
        {
            PluginLog.Warning(
                $"Could not determine snapshot format for {snapshotJsonPath}, assuming Unknown. Error: {ex.Message}"
            );
            return SnapshotFormat.Unknown;
        }
    }

    private void RunInitialSnapshotMigration()
    {
        ExecuteTrackedTask("Checking for old looks", task => PerformMigrationAsync(false, task.Report));
    }

    public void ManuallyRunMigration()
    {
        ExecuteTrackedTask("Checking for old looks", task => PerformMigrationAsync(true, task.Report));
    }

    private async Task PerformMigrationAsync(bool isManual, Action<float> progress)
    {
        // Two at once would fail to back up the files that the other one is changing.
        await _migrationGate.WaitAsync();
        try
        {
            await PerformNextMigrationAsync(isManual, progress);
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    private async Task PerformNextMigrationAsync(bool isManual, Action<float> progress)
    {
        if (!Configuration.IsValid())
        {
            if (isManual) Notify.Warning("Working directory is not set or does not exist. Cannot run migration.");
            return;
        }

        var (toMigrate, toUpdate) = await FindOutdatedSnapshotsAsync();

        if (toMigrate.Count == 0 && toUpdate.Count == 0)
        {
            if (isManual) Notify.Info("No old looks found to migrate or update.");
            return;
        }

        var updatedCount = await UpdateUnversionedSnapshotsAsync(toUpdate);
        var (migrationSuccess, migratedCount) = await BackupAndMigrateOldSnapshots(toMigrate, isManual, progress);

        var summary = new List<string>();
        if (updatedCount > 0) summary.Add($"Updated {updatedCount} look(s)");
        if (migratedCount > 0) summary.Add($"Migrated {migratedCount} look(s)");

        if (summary.Any()) Notify.Success(string.Join(" and ", summary) + ".");

        if (migrationSuccess) QueueAction(InvokeSnapshotsUpdated);
    }

    private async Task<(List<string> toMigrate, List<string> toUpdate)> FindOutdatedSnapshotsAsync()
    {
        if (!Configuration.IsValid()) return (new List<string>(), new List<string>());

        var dirsToMigrate = new List<string>();
        var dirsToUpdate = new List<string>();
        var allSnapshotDirs = Directory.GetDirectories(Configuration.WorkingDirectory);

        foreach (var dir in allSnapshotDirs)
        {
            var paths = SnapshotPaths.From(dir);
            if (File.Exists(paths.MigrationMarker) || !File.Exists(paths.SnapshotFile))
                continue;

            var format = await DetectSnapshotFormat(paths.SnapshotFile);
            switch (format)
            {
                case SnapshotFormat.Old:
                    dirsToMigrate.Add(dir);
                    break;
                case SnapshotFormat.NewButUnversioned:
                    dirsToUpdate.Add(dir);
                    break;
            }
        }

        return (dirsToMigrate, dirsToUpdate);
    }

    private async Task<int> UpdateUnversionedSnapshotsAsync(IReadOnlyCollection<string> dirsToUpdate)
    {
        if (!dirsToUpdate.Any()) return 0;

        var updatedCount = 0;
        PluginLog.Information($"Found {dirsToUpdate.Count} unversioned new-format snapshots. Updating them...");
        foreach (var dir in dirsToUpdate)
            try
            {
                using var block = SnapshotFileService.BlockChanges();
                var paths = SnapshotPaths.From(dir);
                var snapshotInfo = await JsonUtil.DeserializeAsync<SnapshotInfo>(paths.SnapshotFile);
                if (snapshotInfo != null)
                {
                    snapshotInfo.FormatVersion = 1;
                    if (!JsonUtil.Serialize(snapshotInfo, paths.SnapshotFile))
                        throw new IOException("Failed to save the updated snapshot format version.");

                    updatedCount++;
                    PluginLog.Debug($"Updated {Path.GetFileName(dir)} to include format version.");
                }
            }
            catch (Exception e)
            {
                PluginLog.Error($"Failed to update snapshot {Path.GetFileName(dir)}: {e.Message}");
            }

        PluginLog.Information("Snapshot update pass complete.");
        return updatedCount;
    }

    private async Task<(bool success, int migratedCount)> BackupAndMigrateOldSnapshots(
        IReadOnlyCollection<string> dirsToMigrate, bool isManual, Action<float> progress)
    {
        if (!dirsToMigrate.Any()) return (true, 0);

        var notification = isManual
            ? $"Found {dirsToMigrate.Count} old looks to migrate. A backup will be created first."
            : $"Old looks found. Starting to migrate {dirsToMigrate.Count} of them...";
        Notify.Info(notification);

        var backupPath = await CreateMigrationBackup(dirsToMigrate, progress);
        if (backupPath == null) return (false, 0);

        var migratedCount = 0;
        foreach (var dir in dirsToMigrate.WithProgress(progress, 0.5f))
        {
            using var block = SnapshotFileService.BlockChanges();
            if (await SnapshotMigrator.MigrateAsync(dir))
                migratedCount++;
        }

        // Looks that cannot be migrated are tried again at every start, and each backup has all of their files.
        if (migratedCount == 0)
            AtomicFileUtil.TryDelete(backupPath);

        if (migratedCount > 0 && !isManual) Notify.Success("Look migration complete.");
        return (true, migratedCount);
    }

    /// <summary> Returns the path of the backup, or null if it could not be created. </summary>
    private async Task<string?> CreateMigrationBackup(IReadOnlyCollection<string> dirsToBackup, Action<float> progress)
    {
        var backupFileName = $"Dellow_Backup_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.zip";
        var finalBackupPath = Path.Combine(Configuration.WorkingDirectory, backupFileName);
        var tempZipPath = Path.Combine(Path.GetTempPath(), backupFileName);

        try
        {
            if (File.Exists(tempZipPath)) File.Delete(tempZipPath);

            await Task.Run(() =>
            {
                using var archive = new ZipWriter(tempZipPath);
                foreach (var dirPath in dirsToBackup.WithProgress(progress, 0f, 0.5f))
                {
                    var dirInfo = new DirectoryInfo(dirPath);
                    if (!dirInfo.Exists) continue;

                    foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        var entryName = Path.GetRelativePath(dirInfo.Parent!.FullName, file.FullName);
                        archive.AddFile(file.FullName, entryName, CompressionLevel.Fastest);
                    }
                }

                archive.Complete();
            });

            File.Move(tempZipPath, finalBackupPath, true);
            Notify.Success($"Successfully created backup of {dirsToBackup.Count} directories.");
            return finalBackupPath;
        }
        catch (Exception ex)
        {
            var errorMsg = "The backup of your looks could not be created, so none of them were changed.";
            Notify.Error($"{errorMsg}\n{ex.Message}");
            PluginLog.Error($"{errorMsg} {ex}");
            return null;
        }
    }

    private enum SnapshotFormat
    {
        Unknown,
        Old,
        NewButUnversioned,
        NewAndVersioned
    }
}
