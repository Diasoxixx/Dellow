using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Snappy.Common;

namespace Snappy.Services.SnapshotManager;

/// <summary>
/// Creates the optional preview picture that is stored next to a snapshot's state files.
/// </summary>
public static class SnapshotPreviewService
{
    private const int MaxPreviewSize = 512;

    // GUID_ContainerFormatPng from the Windows Imaging Component.
    private static readonly Guid PngContainerGuid = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");

    /// <summary>
    /// Saves the centered square of the game screen, without plugin windows. Must be started on the main thread.
    /// </summary>
    public static async Task SaveFromGameScreenAsync(string snapshotPath)
    {
        var viewport = ImGui.GetMainViewport();
        var (uv0, uv1) = GetCenteredSquareUv(viewport.Size);
        var capture = Svc.Texture.CreateFromImGuiViewportAsync(
            new ImGuiViewportTextureArgs
            {
                ViewportId = viewport.ID,
                TakeBeforeImGuiRender = true,
                Uv0 = uv0,
                Uv1 = uv1
            },
            "Snappy.PreviewCapture");
        await SaveAsync(snapshotPath, capture).ConfigureAwait(false);
    }

    public static async Task SaveFromImageFileAsync(string snapshotPath, string imagePath)
    {
        var bytes = await File.ReadAllBytesAsync(imagePath).ConfigureAwait(false);
        await SaveAsync(snapshotPath, Svc.Texture.CreateFromImageAsync(bytes, "Snappy.PreviewImport"))
            .ConfigureAwait(false);
    }

    public static void Delete(string snapshotPath)
        => File.Delete(SnapshotPaths.From(snapshotPath).PreviewFile);

    private static async Task SaveAsync(string snapshotPath, Task<IDalamudTextureWrap> source)
    {
        var texture = await source.ConfigureAwait(false);
        try
        {
            // Halving repeatedly averages all source pixels; one large step would skip most of them.
            var (width, height) = FitWithin(texture.Width, texture.Height, MaxPreviewSize);
            while (texture.Width > width * 2 || texture.Height > height * 2)
                texture = await ResizeAsync(texture, Math.Max(width, (texture.Width + 1) / 2),
                    Math.Max(height, (texture.Height + 1) / 2)).ConfigureAwait(false);
            texture = await ResizeAsync(texture, width, height).ConfigureAwait(false);

            // The snapshot may have been renamed or deleted meanwhile; do not recreate its folder.
            if (!Directory.Exists(snapshotPath))
                throw new DirectoryNotFoundException("The snapshot no longer exists.");

            var previewFile = SnapshotPaths.From(snapshotPath).PreviewFile;
            var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(previewFile);
            try
            {
                await Svc.TextureReadback.SaveToFileAsync(texture, PngContainerGuid, temporaryPath,
                    leaveWrapOpen: true).ConfigureAwait(false);
                AtomicFileUtil.Complete(temporaryPath, previewFile);
            }
            finally
            {
                AtomicFileUtil.TryDelete(temporaryPath);
            }
        }
        finally
        {
            texture.Dispose();
        }
    }

    private static async Task<IDalamudTextureWrap> ResizeAsync(IDalamudTextureWrap source, int width, int height)
    {
        var resized = await Svc.Texture.CreateFromExistingTextureAsync(
            source,
            new TextureModificationArgs
            {
                // The game's back buffer has no meaningful alpha channel.
                MakeOpaque = true,
                NewWidth = width,
                NewHeight = height
            },
            leaveWrapOpen: true,
            debugName: "Snappy.PreviewResize").ConfigureAwait(false);
        source.Dispose();
        return resized;
    }

    internal static (Vector2 Uv0, Vector2 Uv1) GetCenteredSquareUv(Vector2 size)
    {
        if (size.X <= 0 || size.Y <= 0)
            return (Vector2.Zero, Vector2.One);

        var margin = (Vector2.One - new Vector2(Math.Min(size.X, size.Y)) / size) / 2f;
        return (margin, Vector2.One - margin);
    }

    internal static (int Width, int Height) FitWithin(int width, int height, int maximum)
    {
        var scale = Math.Min(1f, maximum / (float)Math.Max(width, height));
        return (Math.Max(1, (int)MathF.Round(width * scale)), Math.Max(1, (int)MathF.Round(height * scale)));
    }
}
