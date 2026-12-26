using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Photos of single versions of a look. Each is in a folder of its own inside of the look, with the same name as the photo of
/// a look, so that everything that shows and saves those also works here.
/// </summary>
public static class LookVersionPhotos
{
    private const string FolderName = "_versions";
    // They are only shown small, and a look can have many.
    private const int MaximumSize = 768;

    /// <summary> Whether a look has any. </summary>
    public static bool Any(string snapshotPath)
        => Directory.Exists(Path.Combine(snapshotPath, FolderName));

    /// <summary> The folders of all of them. </summary>
    public static string[] GetFolders(string snapshotPath)
        => Any(snapshotPath) ? Directory.GetDirectories(Path.Combine(snapshotPath, FolderName)) : [];

    /// <summary> Where the photo of a version belongs. No two versions are from the same time. </summary>
    public static string GetFolder(string snapshotPath, GlamourerHistoryEntry version)
    {
        var name = string.Concat(version.Timestamp.Where(char.IsAsciiLetterOrDigit));
        return Path.Combine(snapshotPath, FolderName, name.Length > 0 ? name : "unknown");
    }

    public static bool Exists(string snapshotPath, GlamourerHistoryEntry version)
        => File.Exists(SnapshotPaths.From(GetFolder(snapshotPath, version)).PreviewFile);

    /// <summary> Replaces the photo that is there already. The source is used up. </summary>
    public static async Task SaveAsync(string snapshotPath, GlamourerHistoryEntry version, Task<IDalamudTextureWrap> source)
    {
        // The look may have been renamed or deleted meanwhile, so do not create its folder again.
        if (!Directory.Exists(snapshotPath))
        {
            SnapshotPreviewService.Discard(source);
            throw new DirectoryNotFoundException("The look no longer exists.");
        }

        var folder = GetFolder(snapshotPath, version);
        Directory.CreateDirectory(folder);
        await SnapshotPreviewService.SaveAsync(folder, source, MaximumSize).ConfigureAwait(false);
    }

    /// <summary> Gives the photo of a look to the version that it shows, if that has none yet. </summary>
    /// <returns> Whether it has a new photo. </returns>
    public static bool TryAddFromLook(string snapshotPath, GlamourerHistoryEntry version)
    {
        try
        {
            if (Exists(snapshotPath, version))
                return false;

            var folder = GetFolder(snapshotPath, version);
            Directory.CreateDirectory(folder);
            AtomicFileUtil.CopyWritable(SnapshotPaths.From(snapshotPath).PreviewFile, SnapshotPaths.From(folder).PreviewFile);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The photo of '{snapshotPath}' could not be copied to its version: {ex.Message}");
            return false;
        }
    }

    /// <summary> Without its version, nobody would ever see it again. </summary>
    public static void TryDelete(string snapshotPath, GlamourerHistoryEntry version)
    {
        try
        {
            var folder = GetFolder(snapshotPath, version);
            if (Directory.Exists(folder))
                AtomicFileUtil.DeleteDirectory(folder);
            var parent = Path.GetDirectoryName(folder)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The photo of a version of '{snapshotPath}' could not be deleted: {ex.Message}");
        }
    }

    /// <summary> Gives the photo of a version to a new look that was made from it. </summary>
    public static void TryCopy(string snapshotPath, GlamourerHistoryEntry version, string targetPath)
    {
        try
        {
            if (Exists(snapshotPath, version))
                AtomicFileUtil.CopyWritable(SnapshotPaths.From(GetFolder(snapshotPath, version)).PreviewFile, SnapshotPaths.From(targetPath).PreviewFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The photo of a version of '{snapshotPath}' could not be copied: {ex.Message}");
        }
    }
}
