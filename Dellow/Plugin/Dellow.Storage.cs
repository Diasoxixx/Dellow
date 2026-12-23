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
            return Task.CompletedTask;
        });
    }
}
