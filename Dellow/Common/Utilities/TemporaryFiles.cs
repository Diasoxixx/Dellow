namespace Dellow.Common.Utilities;

/// <summary> What Dellow puts into the temporary folder of Windows while it works. </summary>
public static class TemporaryFiles
{
    // Another game that runs right now can still use what is newer.
    private static readonly TimeSpan ShortestAge = TimeSpan.FromDays(3);

    /// <summary> Removes what was left behind when the game closed in the middle of something. Never throws. </summary>
    public static void DeleteAbandoned(string temporaryDirectory, DateTime nowUtc)
    {
        Delete(Path.Combine(temporaryDirectory, "Dellow", "Unsaved"), string.Empty, string.Empty, true);
        Delete(temporaryDirectory, "Dellow-", string.Empty, true);
        Delete(temporaryDirectory, "dellow_", ".hkx", false);
        return;

        void Delete(string parent, string start, string end, bool isFolder)
        {
            try
            {
                if (!Directory.Exists(parent))
                    return;

                var paths = isFolder ? Directory.GetDirectories(parent, $"{start}*{end}") : Directory.GetFiles(parent, $"{start}*{end}");
                foreach (var path in paths)
                    if (IsOwn(Path.GetFileName(path), start, end) && nowUtc - Directory.GetCreationTimeUtc(path) > ShortestAge)
                        TryDelete(path, isFolder);
            }
            catch (Exception ex)
            {
                PluginLog.Debug($"Old temporary files could not be listed: {ex.Message}");
            }
        }
    }

    /// <summary> Other programs use the same folder, so the whole name has to fit. </summary>
    private static bool IsOwn(string name, string start, string end)
        => name.Length > start.Length + end.Length && Guid.TryParseExact(name[start.Length..^end.Length], "N", out _);

    private static void TryDelete(string path, bool isFolder)
    {
        try
        {
            if (isFolder)
                Directory.Delete(path, true);
            else
                File.Delete(path);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"An old temporary file could not be deleted: {ex.Message}");
        }
    }
}
