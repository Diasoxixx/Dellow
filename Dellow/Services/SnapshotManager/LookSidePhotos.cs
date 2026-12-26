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

    private static string GetParent(string lookPath)
        => Path.Combine(lookPath, FolderName);

    /// <param name="number"> From 1. </param>
    private static string GetFolder(string lookPath, int number)
        => Path.Combine(GetParent(lookPath), number.ToString("00", CultureInfo.InvariantCulture));

    /// <summary> Where the photos of a look can be, also if there are none. </summary>
    public static IEnumerable<string> GetPossibleFolders(string lookPath)
        => Enumerable.Range(1, PhotoView.MaximumSideCount - 1).Select(number => GetFolder(lookPath, number));

    /// <summary> The folders of the photos that are there. </summary>
    public static string[] Find(string lookPath)
        => Directory.Exists(GetParent(lookPath))
            ? GetPossibleFolders(lookPath).Where(folder => File.Exists(SnapshotPaths.From(folder).PreviewFile)).ToArray()
            : [];

    /// <summary> Replaces the photos that are there already. The sources are used up. </summary>
    /// <param name="photos"> Without the first one. </param>
    public static async Task SaveAsync(string lookPath, IReadOnlyList<Task<IDalamudTextureWrap>> photos)
    {
        var used = 0;
        try
        {
            TryDelete(lookPath);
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
