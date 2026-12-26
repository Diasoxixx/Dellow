namespace Dellow.Common.Utilities;

/// <summary>
/// Hidden folders in the working directory where snapshots are put together before they are moved into place, so that
/// a failure never leaves half a snapshot behind.
/// </summary>
public static class SnapshotStagingUtil
{
    private const string Prefix = ".dellow_staging_";

    public static string Create(string workingDirectory)
    {
        var path = Path.Combine(workingDirectory, $"{Prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Never throws, because the snapshot can be in place already. A scanner that still reads one of the files must not make
    /// that look like a failure. What is left gets removed later.
    /// </summary>
    public static void Delete(string stagingPath)
    {
        try
        {
            AtomicFileUtil.DeleteDirectory(stagingPath);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not remove a temporary folder: {ex.Message}");
        }
    }

    /// <summary> Removes what was left behind when the game closed in the middle of an operation. </summary>
    public static void DeleteAbandoned(string workingDirectory, DateTime nowUtc)
    {
        foreach (var path in Directory.GetDirectories(workingDirectory, Prefix + "*"))
        {
            // Another game client may be using it right now.
            if (!Guid.TryParseExact(Path.GetFileName(path)[Prefix.Length..], "N", out _)
                || nowUtc - Directory.GetCreationTimeUtc(path) <= TimeSpan.FromDays(1))
                continue;

            try
            {
                AtomicFileUtil.DeleteDirectory(path);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not remove an abandoned folder: {ex.Message}");
            }
        }
    }
}
