using Snappy.Services.SnapshotManager;

namespace Snappy;

public sealed partial class Snappy
{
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
