using System.Buffers.Binary;
using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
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
    private const byte VisibleOpacity = 128;
    // Blocks that lose more than this get the slow way, which is better for edges between several colors.
    private const float LargestError = 30f;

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
    public static TextureEditor? Open(byte[] data)
    {
        if (data.Length < HeaderSize)
            return null;

        (CompressionFormat?, int)? format = (TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) switch
        {
            TexFile.TextureFormat.B8G8R8A8 or TexFile.TextureFormat.B8G8R8X8 => (null, 4),
            TexFile.TextureFormat.BC1 => (CompressionFormat.Bc1, 8),
            TexFile.TextureFormat.BC2 => (CompressionFormat.Bc2, 16),
            TexFile.TextureFormat.BC3 => (CompressionFormat.Bc3, 16),
            TexFile.TextureFormat.BC7 => (CompressionFormat.Bc7, 16),
            _ => null
        };
        if (format is not var (compression, unitSize))
            return null;

        var editor = new TextureEditor((byte[])data.Clone(), compression, unitSize);
        return editor.Levels.Count > 0 ? editor : null;
    }

    /// <summary> Several threads can do this at the same time. </summary>
    /// <param name="pixels"> Gets the pixels of the block in rows. </param>
    public void ReadBlock(Level level, int column, int row, Span<ColorRgba32> pixels)
    {
        if (_compression is { } compression)
        {
            var format = compression == CompressionFormat.Bc1 ? CompressionFormat.Bc1WithAlpha : compression;
            var block = new BcDecoder().DecodeBlock(Data.AsSpan(GetBlockOffset(level, column, row), _unitSize), format).Span;
            for (var i = 0; i < BlockPixels; ++i)
                pixels[i] = block[i / BlockSize, i % BlockSize];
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
            if (compression == CompressionFormat.Bc7)
            {
                var block = Bc7BlockEncoder.Encode(pixels, out var error);
                if (error <= LargestError)
                {
                    Bc7BlockEncoder.Write(block, Data.AsSpan(GetBlockOffset(level, column, row), _unitSize));
                    return;
                }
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
