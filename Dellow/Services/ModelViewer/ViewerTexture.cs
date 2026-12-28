using System.Buffers.Binary;
using Lumina.Data.Files;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.ModelViewer;

/// <summary> A texture of the game or a mod, in the form in which the graphics card reads it. </summary>
/// <param name="Levels"> The same picture in sizes that get smaller by half each time. </param>
public sealed record ViewerTexture(int Width, int Height, DXGI_FORMAT Format, IReadOnlyList<ViewerTexture.Level> Levels)
{
    private const int HeaderSize = 80;
    private const int BlockSize = 4;
    // A piece fills a window at most, so larger pictures would only take up memory.
    public const int MaximumSize = 2048;

    /// <param name="RowSize"> The bytes in a row of pixels, or of blocks for compressed formats. </param>
    public readonly record struct Level(ReadOnlyMemory<byte> Data, int RowSize);

    public static ViewerTexture Parse(byte[] data, int maximumSize = MaximumSize)
        => Parse(data, data.Length, (offset, size) =>
        {
            var levels = data.AsMemory(offset, size);
            // A copy of the smaller ones lets go of the large ones.
            return offset == HeaderSize ? levels : levels.ToArray();
        }, maximumSize);

    /// <summary> Only reads the part of a file that is used. The largest sizes are most of it. </summary>
    /// <param name="maximumSize"> Leaves out the sizes above this. Small pictures do not show them, and they need a lot of memory. </param>
    public static ViewerTexture Read(string filePath, int maximumSize = MaximumSize)
    {
        using var file = File.OpenHandle(filePath);
        var header = new byte[HeaderSize];
        return Parse(header.AsSpan(0, Read(header, 0)), (int)Math.Min(RandomAccess.GetLength(file), Array.MaxLength), (offset, size) =>
        {
            var levels = GC.AllocateUninitializedArray<byte>(size);
            return Read(levels, offset) == size ? levels : throw new EndOfStreamException("The texture is incomplete.");
        }, maximumSize);

        int Read(byte[] target, long offset)
        {
            var count = 0;
            while (count < target.Length && RandomAccess.Read(file, target.AsSpan(count), offset + count) is var read and > 0)
                count += read;
            return count;
        }
    }

    /// <param name="data"> The start of the file. </param>
    /// <param name="length"> The length of the whole file. </param>
    /// <param name="read"> Gives the bytes from an offset on. </param>
    private static ViewerTexture Parse(ReadOnlySpan<byte> data, int length, Func<int, int, ReadOnlyMemory<byte>> read, int maximumSize)
    {
        if (data.Length < HeaderSize)
            throw new InvalidDataException("The texture is incomplete.");

        var format = GetFormat((TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
        var (unitSize, isCompressed) = GetUnit(format);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        var levelCount = Math.Max(1, data[14] & 0x7F);
        if (width == 0 || height == 0)
            throw new InvalidDataException("The texture has no size.");

        // The sizes follow from the format. The offsets in the header are wrong in some mods.
        var levels = new List<(int Width, int Height, int Offset, int Size, int RowSize)>();
        var offset = HeaderSize;
        for (var i = 0; i < levelCount; ++i)
        {
            var (levelWidth, levelHeight) = (Math.Max(1, width >> i), Math.Max(1, height >> i));
            var rowSize = (isCompressed ? GetBlockCount(levelWidth) : levelWidth) * unitSize;
            // A damaged header can ask for more than fits into an int, which would look like a small size.
            var size = (long)rowSize * (isCompressed ? GetBlockCount(levelHeight) : levelHeight);
            if (size > length - offset)
                break;

            levels.Add((levelWidth, levelHeight, offset, (int)size, rowSize));
            offset += (int)size;
            if (levelWidth == 1 && levelHeight == 1)
                break;
        }

        if (levels.Count == 0)
            throw new InvalidDataException("The texture is incomplete.");

        var first = 0;
        while (first + 1 < levels.Count && Math.Max(levels[first].Width, levels[first].Height) > maximumSize
                                        && (!isCompressed || (levels[first + 1].Width % BlockSize == 0
                                                              && levels[first + 1].Height % BlockSize == 0)))
            ++first;
        var start = levels[first].Offset;
        var used = read(start, offset - start);
        return new ViewerTexture(levels[first].Width, levels[first].Height, format,
            levels.Skip(first).Select(item => new Level(used.Slice(item.Offset - start, item.Size), item.RowSize)).ToArray());
    }

    private static int GetBlockCount(int size)
        => (size + BlockSize - 1) / BlockSize;

    private static DXGI_FORMAT GetFormat(TexFile.TextureFormat format)
        => format switch
        {
            TexFile.TextureFormat.L8 => DXGI_FORMAT.DXGI_FORMAT_R8_UNORM,
            TexFile.TextureFormat.A8 => DXGI_FORMAT.DXGI_FORMAT_A8_UNORM,
            TexFile.TextureFormat.B4G4R4A4 => DXGI_FORMAT.DXGI_FORMAT_B4G4R4A4_UNORM,
            TexFile.TextureFormat.B5G5R5A1 => DXGI_FORMAT.DXGI_FORMAT_B5G5R5A1_UNORM,
            TexFile.TextureFormat.B8G8R8A8 => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            TexFile.TextureFormat.B8G8R8X8 => DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM,
            TexFile.TextureFormat.R32F => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
            TexFile.TextureFormat.R16G16F => DXGI_FORMAT.DXGI_FORMAT_R16G16_FLOAT,
            TexFile.TextureFormat.R32G32F => DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT,
            TexFile.TextureFormat.R16G16B16A16F => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
            TexFile.TextureFormat.R32G32B32A32F => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
            TexFile.TextureFormat.BC1 => DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM,
            TexFile.TextureFormat.BC2 => DXGI_FORMAT.DXGI_FORMAT_BC2_UNORM,
            TexFile.TextureFormat.BC3 => DXGI_FORMAT.DXGI_FORMAT_BC3_UNORM,
            TexFile.TextureFormat.BC4 => DXGI_FORMAT.DXGI_FORMAT_BC4_UNORM,
            TexFile.TextureFormat.BC5 => DXGI_FORMAT.DXGI_FORMAT_BC5_UNORM,
            TexFile.TextureFormat.BC6H => DXGI_FORMAT.DXGI_FORMAT_BC6H_SF16,
            TexFile.TextureFormat.BC7 => DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM,
            _ => throw new InvalidDataException($"The texture has an unknown format ({format}).")
        };

    /// <summary> The bytes of a pixel, or of a block of 4 by 4 pixels for compressed formats. </summary>
    private static (int Size, bool IsCompressed) GetUnit(DXGI_FORMAT format)
        => format switch
        {
            DXGI_FORMAT.DXGI_FORMAT_R8_UNORM or DXGI_FORMAT.DXGI_FORMAT_A8_UNORM => (1, false),
            DXGI_FORMAT.DXGI_FORMAT_B4G4R4A4_UNORM or DXGI_FORMAT.DXGI_FORMAT_B5G5R5A1_UNORM => (2, false),
            DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT => (8, false),
            DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => (16, false),
            DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM or DXGI_FORMAT.DXGI_FORMAT_BC4_UNORM => (8, true),
            DXGI_FORMAT.DXGI_FORMAT_BC2_UNORM or DXGI_FORMAT.DXGI_FORMAT_BC3_UNORM or DXGI_FORMAT.DXGI_FORMAT_BC5_UNORM
                or DXGI_FORMAT.DXGI_FORMAT_BC6H_SF16 or DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM => (16, true),
            _ => (4, false)
        };
}
