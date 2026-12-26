using System.Threading;
using Dalamud.Interface.Textures;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.LookTools;

/// <summary> Reads pictures of the user from files. </summary>
internal static class StampPictureReader
{
    // Finer than the skin of any mod where a tattoo has a usual size.
    private const int MaximumSize = 1024;
    private const byte SmallestOpacity = 4;

    public static Task<StampPicture> ReadAsync(string path, CancellationToken token = default)
        => ReadAsync(path, Path.GetFileNameWithoutExtension(path), token);

    public static async Task<StampPicture> ReadAsync(string path, string name, CancellationToken token = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        using var texture = await Svc.Texture.CreateFromImageAsync(bytes, "Dellow.Stamp", token).ConfigureAwait(false);
        var scale = Math.Min(1f, (float)MaximumSize / Math.Max(texture.Width, texture.Height));
        var (specification, data) = await Svc.TextureReadback.GetRawImageAsync(texture, new TextureModificationArgs
        {
            DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            NewWidth = Math.Max(1, (int)(texture.Width * scale)),
            NewHeight = Math.Max(1, (int)(texture.Height * scale))
        }, true, token).ConfigureAwait(false);
        return Cut(name, data, specification.Width, specification.Height, specification.Pitch);
    }

    /// <summary> Takes away what is empty around the picture, so that its size on the skin is the one that was asked for. </summary>
    /// <param name="rowSize"> In bytes. </param>
    public static StampPicture Cut(string name, ReadOnlySpan<byte> data, int width, int height, int rowSize)
    {
        var (left, top, right, bottom) = (width, height, -1, -1);
        for (var y = 0; y < height; ++y)
        for (var x = 0; x < width; ++x)
            if (data[y * rowSize + x * 4 + 3] >= SmallestOpacity)
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
        if (right < 0)
            throw new InvalidDataException("There is nothing in this picture.");

        var (newWidth, newHeight) = (right - left + 1, bottom - top + 1);
        var pixels = new byte[newWidth * newHeight * 4];
        for (var y = 0; y < newHeight; ++y)
            data.Slice((top + y) * rowSize + left * 4, newWidth * 4).CopyTo(pixels.AsSpan(y * newWidth * 4));
        return new StampPicture(name, newWidth, newHeight, pixels);
    }
}
