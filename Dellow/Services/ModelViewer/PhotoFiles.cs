using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.SnapshotManager;

namespace Dellow.Services.ModelViewer;

/// <summary> Saves photos as pictures on the computer of the player. </summary>
public static class PhotoFiles
{
    private const string FolderName = "Dellow";
    private const int MaximumNameLength = 80;

    /// <summary> The chosen folder, or one in the pictures folder of the player. </summary>
    public static string GetFolder(PhotoPreferences preferences)
    {
        if (!string.IsNullOrWhiteSpace(preferences.Folder))
            return preferences.Folder;

        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (pictures.Length == 0)
            pictures = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(pictures, FolderName);
    }

    /// <summary> Saves a photo in its full size and lets go of it. Files that are there already stay as they are. </summary>
    /// <param name="name"> What is on the photo. The time is added to it. </param>
    /// <param name="isSmall"> Whether it is compressed. </param>
    /// <returns> The path of the new file. </returns>
    public static async Task<string> SaveAsync(string folder, string name, Task<IDalamudTextureWrap> photo, bool isSmall = false)
    {
        var baseName = GetBaseName(name, DateTime.Now);
        string temporaryPath;
        try
        {
            // Also creates the folder.
            temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(Path.Combine(folder, "photo.png"));
        }
        catch
        {
            SnapshotPreviewService.Discard(photo);
            throw;
        }

        try
        {
            await SnapshotPreviewService.SaveToFileAsync(temporaryPath, photo, isSmall).ConfigureAwait(false);
            return MoveToFreeName(temporaryPath, folder, baseName, GetExtension(isSmall));
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    internal static string GetExtension(bool isSmall)
        => isSmall ? ".jpg" : ".png";

    internal static string GetBaseName(string name, DateTime time)
    {
        var safeName = PathSanitizer.SanitizeFileSystemName(name.Trim(), "Photo");
        if (safeName.Length > MaximumNameLength)
            safeName = safeName[..MaximumNameLength].TrimEnd(' ', '.');
        return $"{safeName} {time.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture)}";
    }

    internal static string MoveToFreeName(string source, string folder, string baseName, string extension = ".png")
    {
        for (var number = 1;; ++number)
        {
            var path = Path.Combine(folder, number == 1 ? $"{baseName}{extension}" : $"{baseName} ({number}){extension}");
            try
            {
                File.Move(source, path, false);
                return path;
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                // Taken by another photo from the same second.
            }
        }
    }
}
