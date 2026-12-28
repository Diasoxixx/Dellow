using Dellow.Services;
using Dellow.Services.SnapshotManager;
using Dellow.UI.Windows;
using ECommons.Configuration;

namespace Dellow;

public sealed partial class Dellow
{
    private static void ImportLegacySettings()
    {
        try
        {
            if (LegacyData.ImportSettings(EzConfig.DefaultConfigurationFileName, Svc.PluginInterface.ConfigFile.FullName))
                PluginLog.Information("Took over the settings from before the plugin was renamed.");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not take over the old settings: {ex}");
        }
    }

    /// <summary>
    /// The plugin would not load at all with a damaged settings file, for example after the computer crashed. It starts over
    /// then, and keeps the damaged file, which still says where the looks are and which of them have a heart.
    /// </summary>
    private static Configuration LoadSettings()
    {
        try
        {
            EzConfig.Migrate<Configuration>();
            return EzConfig.Init<Configuration>();
        }
        catch (JsonException ex)
        {
            var file = File.Exists(EzConfig.DefaultConfigurationFileName)
                ? EzConfig.DefaultConfigurationFileName
                : Svc.PluginInterface.ConfigFile.FullName;
            var copy = $"{file}.damaged-{DateTime.Now:yyyyMMddHHmmss}";
            File.Move(file, copy);
            PluginLog.Error($"The settings could not be read and were moved to {copy}: {ex}");
            Notify.Error(
                $"Your Dellow settings were damaged, so they start over. If your looks are in another folder, choose it again in the settings.\nThe old file is kept at {copy}");
            return EzConfig.Init<Configuration>();
        }
    }

    private void RenameLegacyFiles()
    {
        if (!Configuration.IsValid())
            return;

        try
        {
            var workingDirectory = Configuration.WorkingDirectory;
            LegacyData.RenameFolders(workingDirectory, SnapshotRecycleBin.DirectoryName,
                ConfigWindow.DefaultBackupDirectoryName);
            LegacyData.RenameAutomaticBackups(
                string.IsNullOrEmpty(Configuration.AutomaticBackupDirectory)
                    ? Path.Combine(workingDirectory, ConfigWindow.DefaultBackupDirectoryName)
                    : Configuration.AutomaticBackupDirectory,
                SnapshotBackupService.AutomaticPrefix);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Could not rename the old recycle bin or backups: {ex}");
        }
    }

    private void RunStorageCleanup()
    {
        if (!Configuration.IsValid())
            return;

        var workingDirectory = Configuration.WorkingDirectory;
        ExecuteBackgroundTask(() =>
        {
            var deleted = SnapshotRecycleBin.DeleteExpired(workingDirectory, DateTime.UtcNow);
            if (deleted > 0)
                PluginLog.Information($"Removed {deleted} expired snapshot(s) from the recycle bin.");

            SnapshotStagingUtil.DeleteAbandoned(workingDirectory, DateTime.UtcNow);
            TemporaryFiles.DeleteAbandoned(Path.GetTempPath(), DateTime.UtcNow);
            return Task.CompletedTask;
        });
    }
}
