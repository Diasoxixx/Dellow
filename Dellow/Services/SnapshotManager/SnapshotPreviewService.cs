using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Creates the optional preview picture that is stored next to a snapshot's state files.
/// </summary>
public static class SnapshotPreviewService
{
    // Sharp in the largest place that shows it, also on a big screen. Smaller places load it smaller.
    internal const int MaxPreviewSize = 2048;

    // Tall enough for every playable race; smaller characters get more space around them.
    private const float CharacterHeight = 2.2f;
    private const float CharacterMargin = 1.15f;

    // GUID_ContainerFormatPng from the Windows Imaging Component.
    private static readonly Guid PngContainerGuid = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");

    // GUID_ContainerFormatJpeg. About a tenth of the size, and the difference cannot be seen in the album.
    private static readonly Guid JpegContainerGuid = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    private static readonly Dictionary<string, object> JpegProperties = new() { ["ImageQuality"] = 0.9f };
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47];

    /// <summary>
    /// Saves the centered square of the game screen, without plugin windows. Must be started on the main thread.
    /// </summary>
    public static async Task SaveFromGameScreenAsync(string snapshotPath)
    {
        var (uv0, uv1) = GetCenteredSquareUv(ImGui.GetMainViewport().Size);
        await SaveAsync(snapshotPath, CaptureGameScreenAsync(uv0, uv1)).ConfigureAwait(false);
    }

    /// <summary>
    /// Captures the square around a character, without plugin windows. Returns null if the character is not on
    /// screen. Must be called on the main thread, and the result must be passed to <see cref="SaveAsync"/> or
    /// <see cref="Discard"/>.
    /// </summary>
    public static Task<IDalamudTextureWrap>? TryCaptureCharacter(ICharacter character)
    {
        var viewport = ImGui.GetMainViewport();
        var feet = character.Position;
        var middle = feet + new Vector3(0, CharacterHeight / 2f, 0);
        var top = feet + new Vector3(0, CharacterHeight, 0);
        if (!Svc.GameGui.WorldToScreen(middle, out var middleOnScreen, out var inView) || !inView
            || !Svc.GameGui.WorldToScreen(feet, out var feetOnScreen, out _)
            || !Svc.GameGui.WorldToScreen(top, out var topOnScreen, out _))
            return null;

        var (uv0, uv1) = GetSquareUvAround(middleOnScreen - viewport.Pos,
            Vector2.Distance(feetOnScreen, topOnScreen) * CharacterMargin, viewport.Size);
        return CaptureGameScreenAsync(uv0, uv1);
    }

    public static void Discard(Task<IDalamudTextureWrap> capture)
        => capture.ContinueWith(static task =>
        {
            if (task.IsCompletedSuccessfully)
                task.Result.Dispose();
            else
                _ = task.Exception; // Observed, because nobody needs the picture anymore.
        }, TaskScheduler.Default);

    private static Task<IDalamudTextureWrap> CaptureGameScreenAsync(Vector2 uv0, Vector2 uv1)
    {
        var viewport = ImGui.GetMainViewport();
        return Svc.Texture.CreateFromImGuiViewportAsync(
            new ImGuiViewportTextureArgs
            {
                ViewportId = viewport.ID,
                TakeBeforeImGuiRender = true,
                Uv0 = uv0,
                Uv1 = uv1
            },
            "Dellow.PreviewCapture");
    }

    public static async Task SaveFromImageFileAsync(string snapshotPath, string imagePath)
    {
        var bytes = await File.ReadAllBytesAsync(imagePath).ConfigureAwait(false);
        await SaveAsync(snapshotPath, Svc.Texture.CreateFromImageAsync(bytes, "Dellow.PreviewImport"))
            .ConfigureAwait(false);
    }

    public static void Delete(string snapshotPath)
        => File.Delete(SnapshotPaths.From(snapshotPath).PreviewFile);

    /// <summary> Saves a picture in its full size as a file outside of the snapshots. </summary>
    /// <param name="isSmall"> Whether it is compressed, which changes single pixels a bit. </param>
    public static async Task SaveToFileAsync(string filePath, Task<IDalamudTextureWrap> source, bool isSmall = false)
    {
        using var texture = await source.ConfigureAwait(false);
        await WriteAsync(texture, filePath, isSmall).ConfigureAwait(false);
    }

    private static Task WriteAsync(IDalamudTextureWrap texture, string filePath, bool isSmall)
        => Svc.TextureReadback.SaveToFileAsync(texture, isSmall ? JpegContainerGuid : PngContainerGuid, filePath,
            isSmall ? JpegProperties : null, true);

    /// <summary> Compresses the photo of a look from before photos were compressed. </summary>
    /// <returns> How many bytes smaller it is now. </returns>
    public static async Task<long> CompressAsync(string previewFile)
    {
        var bytes = await File.ReadAllBytesAsync(previewFile).ConfigureAwait(false);
        if (!bytes.AsSpan().StartsWith(PngSignature))
            return 0;

        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(previewFile);
        try
        {
            using (var texture = await FitAsync(await Svc.Texture.CreateFromImageAsync(bytes, "Dellow.PreviewCompress").ConfigureAwait(false),
                       MaxPreviewSize).ConfigureAwait(false))
                await WriteAsync(texture, temporaryPath, true).ConfigureAwait(false);
            var saved = bytes.Length - new FileInfo(temporaryPath).Length;
            if (saved <= 0)
                return 0;

            AtomicFileUtil.Complete(temporaryPath, previewFile);
            return saved;
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    public static async Task SaveAsync(string snapshotPath, Task<IDalamudTextureWrap> source, int maximumSize = MaxPreviewSize)
    {
        var texture = await FitAsync(await source.ConfigureAwait(false), maximumSize).ConfigureAwait(false);
        try
        {
            // The snapshot may have been renamed or deleted meanwhile; do not recreate its folder.
            if (!Directory.Exists(snapshotPath))
                throw new DirectoryNotFoundException("The look no longer exists.");

            var previewFile = SnapshotPaths.From(snapshotPath).PreviewFile;
            var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(previewFile);
            try
            {
                // It keeps its name, because older versions of Dellow and backups have it too. Everything that reads
                // pictures looks at what is in the file.
                await WriteAsync(texture, temporaryPath, true).ConfigureAwait(false);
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

    /// <summary> Makes a picture opaque, and smaller if it is larger than the maximum. The source is used up. </summary>
    internal static async Task<IDalamudTextureWrap> FitAsync(IDalamudTextureWrap texture, int maximum)
    {
        try
        {
            // Halving repeatedly averages all source pixels; one large step would skip most of them.
            var (width, height) = FitWithin(texture.Width, texture.Height, maximum);
            while (texture.Width > width * 2 || texture.Height > height * 2)
                texture = await ResizeAsync(texture, Math.Max(width, (texture.Width + 1) / 2),
                    Math.Max(height, (texture.Height + 1) / 2)).ConfigureAwait(false);
            return await ResizeAsync(texture, width, height).ConfigureAwait(false);
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary> Doubles the size of a small picture as often as it fits into a length. The source is used up. </summary>
    internal static async Task<IDalamudTextureWrap> EnlargeAsync(IDalamudTextureWrap texture, int length)
    {
        using var source = texture;
        var (specification, data) = await Svc.TextureReadback.GetRawImageAsync(source, new TextureModificationArgs
        {
            MakeOpaque = true,
            DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM
        }, true).ConfigureAwait(false);
        var (width, height) = (specification.Width, specification.Height);
        // The rows can have something at their ends.
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; ++y)
            data.AsSpan(y * specification.Pitch, width * 4).CopyTo(pixels.AsSpan(y * width * 4));

        while (Math.Max(width, height) * 2 <= length)
        {
            pixels = PictureEnlarger.Double(pixels, width, height);
            (width, height) = (width * 2, height * 2);
        }

        return await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Rgba32(width, height), pixels, "Dellow.PreviewEnlarged")
            .ConfigureAwait(false);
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
            debugName: "Dellow.PreviewResize").ConfigureAwait(false);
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

    internal static (Vector2 Uv0, Vector2 Uv1) GetSquareUvAround(Vector2 center, float length, Vector2 size)
    {
        if (size.X <= 0 || size.Y <= 0)
            return (Vector2.Zero, Vector2.One);

        // Moved inwards instead of cut off when the character is close to an edge.
        var maximum = Math.Min(size.X, size.Y);
        var square = new Vector2(Math.Clamp(length, Math.Min(64f, maximum), maximum));
        var topLeft = Vector2.Clamp(center - square / 2f, Vector2.Zero, size - square);
        return (topLeft / size, (topLeft + square) / size);
    }

    internal static (int Width, int Height) FitWithin(int width, int height, int maximum)
    {
        var scale = Math.Min(1f, maximum / (float)Math.Max(width, height));
        return (Math.Max(1, (int)MathF.Round(width * scale)), Math.Max(1, (int)MathF.Round(height * scale)));
    }
}
