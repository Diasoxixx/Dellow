using System.Buffers.Binary;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.ModelViewer;

/// <summary> Several textures of the same size in one file, like the fabric patterns of the game. </summary>
/// <param name="Levels"> The same pictures in sizes that get smaller by half each time. </param>
public sealed record ViewerTextureArray(int Width, int Height, int LayerCount, DXGI_FORMAT Format,
    IReadOnlyList<ViewerTextureArray.Level> Levels)
{
    private const int LayerCountOffset = 15;
    private const int LevelOffsetsOffset = 28;

    /// <param name="Data"> All layers, one after another. </param>
    /// <param name="RowSize"> The bytes in a row of pixels, or of blocks for compressed formats. </param>
    /// <param name="LayerSize"> The bytes in one layer. </param>
    public readonly record struct Level(ReadOnlyMemory<byte> Data, int RowSize, int LayerSize);

    public static ViewerTextureArray Parse(byte[] data)
    {
        // A single texture has the same header, and levels of the same sizes as those of one layer.
        var shape = ViewerTexture.Parse(data);
        if (shape.Width != BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)))
            throw new InvalidDataException("The layers of the texture are too large.");

        var layerCount = Math.Max(1, (int)data[LayerCountOffset]);
        var levels = new List<Level>();
        for (var i = 0; i < shape.Levels.Count; ++i)
        {
            // Each level has all of its layers before the next level starts.
            var layerSize = shape.Levels[i].Data.Length;
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(LevelOffsetsOffset + i * sizeof(uint)));
            var size = (long)layerSize * layerCount;
            if (offset == 0 || offset + size > data.Length)
                break;

            levels.Add(new Level(data.AsMemory((int)offset, (int)size), shape.Levels[i].RowSize, layerSize));
        }

        return levels.Count > 0
            ? new ViewerTextureArray(shape.Width, shape.Height, layerCount, shape.Format, levels)
            : throw new InvalidDataException("The texture is incomplete.");
    }
}
