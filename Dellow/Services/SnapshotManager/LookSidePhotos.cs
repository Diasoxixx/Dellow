using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// The other photos from around a look, in the order in which the camera goes. The first one is the photo of the look. As with
/// the photos of versions, each is in a folder of its own with the usual name.
/// </summary>
public static class LookSidePhotos
{
    private const string FolderName = "_sides";
    private const int MaximumSize = 1024;

    // Says which version of the look the photos show, if they were taken by themselves.
    private const string VersionFileName = "version.txt";
    // Instead of a version, if someone does not want any.
    private const string NoneWanted = "none";

    private static string GetParent(string lookPath)
        => Path.Combine(lookPath, FolderName);

    /// <param name="number"> From 1. </param>
    private static string GetFolder(string lookPath, int number)
        => Path.Combine(GetParent(lookPath), number.ToString("00", CultureInfo.InvariantCulture));

    /// <summary> Where the photos of a look can be, also if there are none. </summary>
    public static IEnumerable<string> GetPossibleFolders(string lookPath)
        => Enumerable.Range(1, PhotoView.MaximumSideCount).Select(number => GetFolder(lookPath, number));

    /// <summary> The folders of the photos that are there. </summary>
    public static string[] Find(string lookPath)
        => Directory.Exists(GetParent(lookPath))
            ? GetPossibleFolders(lookPath).Where(folder => File.Exists(SnapshotPaths.From(folder).PreviewFile)).ToArray()
            : [];

    /// <summary> Whether a look has none yet, or automatic ones of an older version. Those that someone took stay. </summary>
    public static bool AreNeeded(string lookPath, string version)
    {
        try
        {
            var file = Path.Combine(GetParent(lookPath), VersionFileName);
            var shown = File.Exists(file) ? File.ReadAllText(file) : null;
            return shown == null ? Find(lookPath).Length == 0 : shown != NoneWanted && shown != version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Verbose($"Could not check the photos from around '{lookPath}': {ex.Message}");
            return false;
        }
    }

    /// <summary> Deletes the photos, and no new ones are taken by themselves. </summary>
    public static void Decline(string lookPath)
    {
        TryDelete(lookPath);
        try
        {
            Directory.CreateDirectory(GetParent(lookPath));
            File.WriteAllText(Path.Combine(GetParent(lookPath), VersionFileName), NoneWanted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"Could not write down that '{lookPath}' should have no photos from around it: {ex.Message}");
        }
    }

    /// <summary> Deletes the photos because they show what the character had on before. </summary>
    public static void TryDeleteOld(string lookPath)
    {
        if (Find(lookPath).Length > 0)
            TryDelete(lookPath);
    }

    /// <summary> Replaces the photos that are there already. The sources are used up. </summary>
    /// <param name="photos"> Without the first one. </param>
    /// <param name="version"> The version of the look, if nobody asked for them. </param>
    public static async Task SaveAsync(string lookPath, IReadOnlyList<Task<IDalamudTextureWrap>> photos, string? version = null)
    {
        var used = 0;
        try
        {
            TryDelete(lookPath);
            if (version != null && Directory.Exists(lookPath))
            {
                Directory.CreateDirectory(GetParent(lookPath));
                await File.WriteAllTextAsync(Path.Combine(GetParent(lookPath), VersionFileName), version).ConfigureAwait(false);
            }

            foreach (var photo in photos)
            {
                // The look may have been renamed or deleted meanwhile, so do not create its folder again.
                if (!Directory.Exists(lookPath))
                    throw new DirectoryNotFoundException("The look no longer exists.");

                var folder = GetFolder(lookPath, used + 1);
                Directory.CreateDirectory(folder);
                ++used;
                await SnapshotPreviewService.SaveAsync(folder, photo, MaximumSize).ConfigureAwait(false);
            }
        }
        catch
        {
            foreach (var photo in photos.Skip(used))
                SnapshotPreviewService.Discard(photo);
            // Going around with holes would look broken.
            TryDelete(lookPath);
            throw;
        }
    }

    public static void TryDelete(string lookPath)
    {
        try
        {
            var parent = GetParent(lookPath);
            if (Directory.Exists(parent))
                AtomicFileUtil.DeleteDirectory(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The photos from around '{lookPath}' could not be deleted: {ex.Message}");
        }
    }

    /// <summary> Gives the photos to another look that has none. </summary>
    public static void TryCopy(string lookPath, string targetPath)
    {
        try
        {
            if (Find(targetPath).Length > 0)
                return;

            foreach (var (index, folder) in Find(lookPath).Index())
            {
                var target = GetFolder(targetPath, index + 1);
                Directory.CreateDirectory(target);
                AtomicFileUtil.CopyWritable(SnapshotPaths.From(folder).PreviewFile, SnapshotPaths.From(target).PreviewFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The photos from around '{lookPath}' could not be copied: {ex.Message}");
        }
    }
}
