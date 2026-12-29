using System.Buffers.Binary;
using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CommunityToolkit.HighPerformance;
using Lumina.Data.Files;

namespace Dellow.Services.LookTools;

/// <summary>
/// Changes parts of a texture. Compressed textures lose a bit each time, so only the blocks that really change are compressed
/// again. Everything else stays exactly the same.
/// </summary>
internal sealed class TextureEditor
{
    public const int BlockSize = 4;
    public const int BlockPixels = BlockSize * BlockSize;
    private const int HeaderSize = 80;
    // Where each level starts, which is the last part of the header.
    private const int OffsetStart = 28;
    private const int OffsetCount = 13;
    private const int Bc7Size = 16;
    private const byte VisibleOpacity = 128;
    // Each thread keeps its own, as there can be millions of blocks.
    [ThreadStatic] private static BcDecoder? _decoder;
    // Blocks that lose more than this are split in two, which takes longer, but is better for edges between several colors.
    private const float LargestError = 2f;
    // Skin of a single color often has a tiny texture. A picture would only be a few large spots on it.
    private const int SmallestSize = 64;
    private const int EnlargedSize = 2048;

    private readonly CompressionFormat? _compression;
    private readonly int _unitSize;

    private TextureEditor(byte[] data, CompressionFormat? compression, int unitSize)
    {
        (Data, _compression, _unitSize) = (data, compression, unitSize);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
        var levels = new List<Level>();
        var offset = HeaderSize;
        // The sizes follow from the format. The offsets in the header are wrong in some mods.
        for (var i = 0; i < Math.Max(1, data[14] & 0x7F); ++i)
        {
            var level = new Level(offset, Math.Max(1, width >> i), Math.Max(1, height >> i));
            var size = (compression == null ? level.Width * level.Height : level.Columns * level.Rows) * unitSize;
            if (size > data.Length - offset)
                break;

            levels.Add(level);
            offset += size;
            if (level is { Width: 1, Height: 1 })
                break;
        }

        Levels = levels;
    }

    /// <param name="Columns"> How many blocks there are next to each other. </param>
    public readonly record struct Level(int Offset, int Width, int Height)
    {
        public int Columns
            => (Width + BlockSize - 1) / BlockSize;

        public int Rows
            => (Height + BlockSize - 1) / BlockSize;
    }

    public byte[] Data { get; }

    public IReadOnlyList<Level> Levels { get; }

    /// <summary> Works on a copy. Null if the texture has a format that cannot be changed. </summary>
    /// <param name="smallestSize"> Smaller ones are enlarged. </param>
    public static TextureEditor? Open(byte[] data, int smallestSize = SmallestSize)
        => Open(data, GetFormat(data), smallestSize);

    /// <summary> Works on a copy of a texture of numbers, and never enlarges it. Null if the texture has a format that cannot be changed. </summary>
    public static TextureEditor? OpenNumbers(byte[] data)
        => Open(data, GetNumberFormat(data), 0);

    /// <summary> The size of one row of blocks of the largest level in bytes, or null if the texture has a format that is not known. </summary>
    /// <param name="header"> The start of the texture. </param>
    /// <param name="height"> How many rows of pixels these blocks have. </param>
    public static int? GetRowSize(byte[] header, int height = BlockSize)
        => GetNumberFormat(header) is not var (compression, unitSize) ? null
            : BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8)) is var width && compression == null ? width * height * unitSize
            : (width + BlockSize - 1) / BlockSize * unitSize;

    /// <summary> The pixels of the largest level. Null if the texture has a format that is not known. </summary>
    public static (int Width, int Height, ColorRgba32[] Pixels)? ReadPixels(byte[] data)
    {
        if (Open(data, GetNumberFormat(data), 0) is not { } editor)
            return null;

        var (level, pixels) = editor.ReadLevel(editor.Levels[0]);
        return (level.Width, level.Height, pixels);
    }

    /// <summary> Creates a texture without compression. Smaller levels have single pixels of the larger ones, and nothing is mixed. </summary>
    public static byte[] CreatePlain(int width, int height, ReadOnlySpan<ColorRgba32> pixels)
    {
        const int pixelSize = 4;
        const uint isPlainPicture = 0x00800000;
        var count = BitOperations.Log2((uint)Math.Max(width, height)) + 1;
        var data = new byte[HeaderSize + Enumerable.Range(0, count).Sum(i => Math.Max(1, width >> i) * Math.Max(1, height >> i) * pixelSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(data, isPlainPicture);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)TexFile.TextureFormat.B8G8R8A8);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        data[14] = (byte)count;
        // The first level for each of the three distances.
        for (var i = 1; i < 3; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16 + i * sizeof(uint)), (uint)Math.Min(i, count - 1));
        var offset = HeaderSize;
        for (var i = 0; i < count; ++i)
        {
            if (i < OffsetCount)
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(OffsetStart + i * sizeof(uint)), (uint)offset);
            for (var y = 0; y < Math.Max(1, height >> i); ++y)
            for (var x = 0; x < Math.Max(1, width >> i); ++x, offset += pixelSize)
            {
                var pixel = pixels[(y << i) * width + (x << i)];
                (data[offset], data[offset + 1], data[offset + 2], data[offset + 3]) = (pixel.b, pixel.g, pixel.r, pixel.a);
            }
        }

        return data;
    }

    /// <summary> This also has the format with two exact channels, which colors cannot be put into. </summary>
    private static (CompressionFormat?, int)? GetNumberFormat(byte[] data)
        => data.Length >= HeaderSize && (TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) == TexFile.TextureFormat.BC5
            ? (CompressionFormat.Bc5, Bc5BlockEncoder.Size)
            : GetFormat(data);

    private static (CompressionFormat?, int)? GetFormat(byte[] data)
    {
        if (data.Length < HeaderSize)
            return null;

        return (TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) switch
        {
            TexFile.TextureFormat.B8G8R8A8 or TexFile.TextureFormat.B8G8R8X8 => (null, 4),
            TexFile.TextureFormat.BC1 => (CompressionFormat.Bc1, 8),
            TexFile.TextureFormat.BC2 => (CompressionFormat.Bc2, 16),
            TexFile.TextureFormat.BC3 => (CompressionFormat.Bc3, 16),
            TexFile.TextureFormat.BC7 => (CompressionFormat.Bc7, Bc7Size),
            _ => null
        };
    }

    private static TextureEditor? Open(byte[] data, (CompressionFormat?, int)? format, int smallestSize)
    {
        if (format is not var (compression, unitSize))
            return null;

        var editor = new TextureEditor((byte[])data.Clone(), compression, unitSize);
        if (editor.Levels.Count == 0)
            return null;

        return editor.Levels[0].Width < smallestSize && editor.Levels[0].Height < smallestSize ? editor.Enlarge() : editor;
    }

    /// <summary> Creates a texture that looks the same, but has room for details. </summary>
    private TextureEditor Enlarge()
    {
        var levels = Levels.Select(ReadLevel).ToArray();
        var scale = EnlargedSize / Math.Max(Levels[0].Width, Levels[0].Height);
        var (width, height) = (Levels[0].Width * scale, Levels[0].Height * scale);
        var count = BitOperations.Log2((uint)Math.Max(width, height)) + 1;
        var sizes = Enumerable.Range(0, count).Select(i => new Level(0, Math.Max(1, width >> i), Math.Max(1, height >> i))).ToArray();
        var data = new byte[HeaderSize + sizes.Sum(level => level.Columns * level.Rows * Bc7Size)];
        Data.AsSpan(0, HeaderSize).CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)TexFile.TextureFormat.BC7);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)height);
        data[14] = (byte)count;
        var result = new TextureEditor(data, CompressionFormat.Bc7, Bc7Size);
        for (var i = 0; i < OffsetCount; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(OffsetStart + i * sizeof(uint)),
                i < result.Levels.Count ? (uint)result.Levels[i].Offset : 0u);

        foreach (var level in result.Levels)
        {
            var (source, pixels) = levels.MinBy(item => Math.Abs(item.Level.Width - level.Width));
            Parallel.For(0, level.Rows, row =>
            {
                Span<ColorRgba32> block = stackalloc ColorRgba32[BlockPixels];
                Span<ColorRgba32> last = stackalloc ColorRgba32[BlockPixels];
                for (var column = 0; column < level.Columns; ++column)
                {
                    for (var i = 0; i < BlockPixels; ++i)
                        block[i] = Sample(source, pixels, (column * BlockSize + i % BlockSize + 0.5f) / level.Width,
                            (row * BlockSize + i / BlockSize + 0.5f) / level.Height);
                    // Most blocks are the same as the one before, which takes much less time.
                    if (column > 0 && block.SequenceEqual(last))
                        data.AsSpan(result.GetBlockOffset(level, column - 1, row), Bc7Size).CopyTo(data.AsSpan(result.GetBlockOffset(level, column, row)));
                    else
                        result.WriteBlock(level, column, row, block);
                    block.CopyTo(last);
                }
            });
        }

        return result;
    }

    private (Level Level, ColorRgba32[] Pixels) ReadLevel(Level level)
    {
        var result = new ColorRgba32[level.Width * level.Height];
        Parallel.For(0, level.Rows, row =>
        {
            Span<ColorRgba32> block = stackalloc ColorRgba32[BlockPixels];
            for (var column = 0; column < level.Columns; ++column)
            {
                // Many blocks are the same as the one before, above all in textures of numbers.
                if (column == 0 || _compression == null || !Data.AsSpan(GetBlockOffset(level, column, row), _unitSize)
                        .SequenceEqual(Data.AsSpan(GetBlockOffset(level, column - 1, row), _unitSize)))
                    ReadBlock(level, column, row, block);
                var (left, top) = (column * BlockSize, row * BlockSize);
                var width = Math.Min(BlockSize, level.Width - left);
                for (var y = 0; y < Math.Min(BlockSize, level.Height - top); ++y)
                    block.Slice(y * BlockSize, width).CopyTo(result.AsSpan((top + y) * level.Width + left));
            }
        });
        return (level, result);
    }

    /// <summary> Mixes the closest pixels, as the graphics card does. </summary>
    private static ColorRgba32 Sample(Level level, ColorRgba32[] pixels, float placeX, float placeY)
    {
        var (x, y) = (placeX * level.Width - 0.5f, placeY * level.Height - 0.5f);
        var (left, top) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var color = Vector4.Lerp(Vector4.Lerp(Get(left, top), Get(left + 1, top), x - left),
            Vector4.Lerp(Get(left, top + 1), Get(left + 1, top + 1), x - left), y - top);
        return new ColorRgba32((byte)MathF.Round(color.X), (byte)MathF.Round(color.Y), (byte)MathF.Round(color.Z), (byte)MathF.Round(color.W));

        // Textures repeat.
        Vector4 Get(int column, int row)
        {
            var pixel = pixels[(row + level.Height) % level.Height * level.Width + (column + level.Width) % level.Width];
            return new Vector4(pixel.r, pixel.g, pixel.b, pixel.a);
        }
    }

    /// <summary> Several threads can do this at the same time. </summary>
    /// <param name="pixels"> Gets the pixels of the block in rows. </param>
    public void ReadBlock(Level level, int column, int row, Span<ColorRgba32> pixels)
    {
        if (_compression is { } compression)
        {
            if (compression == CompressionFormat.Bc5)
            {
                Bc5BlockEncoder.Read(Data.AsSpan(GetBlockOffset(level, column, row), _unitSize), pixels);
                return;
            }

            var format = compression == CompressionFormat.Bc1 ? CompressionFormat.Bc1WithAlpha : compression;
            (_decoder ??= new BcDecoder()).DecodeBlock(Data.AsSpan(GetBlockOffset(level, column, row), _unitSize), format,
                Span2D<ColorRgba32>.DangerousCreate(ref pixels[0], BlockSize, BlockSize, 0));
            return;
        }

        for (var i = 0; i < BlockPixels; ++i)
            if (GetPixelOffset(level, column, row, i) is { } offset)
                pixels[i] = new ColorRgba32(Data[offset + 2], Data[offset + 1], Data[offset], Data[offset + 3]);
    }

    /// <summary> Several threads can do this at the same time for different blocks. </summary>
    public void WriteBlock(Level level, int column, int row, ReadOnlySpan<ColorRgba32> pixels)
    {
        if (_compression is { } compression)
        {
            if (compression == CompressionFormat.Bc5)
            {
                Bc5BlockEncoder.Write(pixels, Data.AsSpan(GetBlockOffset(level, column, row), _unitSize));
                return;
            }

            if (compression == CompressionFormat.Bc7)
            {
                var block = Bc7BlockEncoder.Encode(pixels, out var error);
                if (error > LargestError && Bc7PairEncoder.Encode(pixels, out var pairError) is var pair && pairError < error)
                    block = pair;
                Bc7BlockEncoder.Write(block, Data.AsSpan(GetBlockOffset(level, column, row), _unitSize));
                return;
            }

            if (compression == CompressionFormat.Bc1)
                foreach (var pixel in pixels)
                    if (pixel.a < VisibleOpacity)
                        compression = CompressionFormat.Bc1WithAlpha;
            var encoder = new BcEncoder(compression) { OutputOptions = { Quality = CompressionQuality.Balanced } };
            encoder.EncodeBlock(pixels).CopyTo(Data, GetBlockOffset(level, column, row));
            return;
        }

        for (var i = 0; i < BlockPixels; ++i)
        {
            if (GetPixelOffset(level, column, row, i) is not { } offset)
                continue;

            var pixel = pixels[i];
            (Data[offset], Data[offset + 1], Data[offset + 2], Data[offset + 3]) = (pixel.b, pixel.g, pixel.r, pixel.a);
        }
    }

    private int GetBlockOffset(Level level, int column, int row)
        => level.Offset + (row * level.Columns + column) * _unitSize;

    private int? GetPixelOffset(Level level, int column, int row, int number)
    {
        var (x, y) = (column * BlockSize + number % BlockSize, row * BlockSize + number / BlockSize);
        return x < level.Width && y < level.Height ? level.Offset + (y * level.Width + x) * _unitSize : null;
    }
}
