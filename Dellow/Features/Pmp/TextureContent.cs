using System.Buffers.Binary;
using BCnEncoder.Shared;
using Dellow.Services.LookTools;
using Lumina.Data.Files;

namespace Dellow.Features.Pmp;

/// <summary>
/// Compares textures by what they show. Sync plugins compress textures again before they send them, so a look from a friend
/// often does not have exactly the same files as the mod that they are from.
/// </summary>
internal static class TextureContent
{
    private const int HeaderSize = 80;
    // Compression changes single pixels, but hardly the middle of a whole block.
    private const float LargestBlockDifference = 10f;
    private const float LargestAverageDifference = 1.5f;
    // Enough to notice everything that is larger than a few pixels.
    private const int MaximumComparedColumns = 256;

    public static bool IsTexture(string gamePath)
        => gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);

    /// <summary> Whether two textures of the same size look the same. False if one of them has a format that is not known. </summary>
    public static bool LooksSame(string left, string right)
    {
        try
        {
            using var leftFile = File.OpenRead(left);
            using var rightFile = File.OpenRead(right);
            return ReadHeader(leftFile) is { } leftHeader && ReadHeader(rightFile) is { } rightHeader
                   && leftHeader.AsSpan(8, 6).SequenceEqual(rightHeader.AsSpan(8, 6))
                   && LooksSame(leftFile, leftHeader, rightFile, rightHeader);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Could not compare two textures: {ex.Message}");
            return false;
        }
    }

    private static bool LooksSame(Stream left, byte[] leftHeader, Stream right, byte[] rightHeader)
    {
        int width = BinaryPrimitives.ReadUInt16LittleEndian(leftHeader.AsSpan(8));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(leftHeader.AsSpan(10));
        if (width == 0 || height == 0 || BinaryPrimitives.ReadUInt16LittleEndian(leftHeader.AsSpan(12)) > 1)
            return false;

        var columns = (width + TextureEditor.BlockSize - 1) / TextureEditor.BlockSize;
        var rows = (height + TextureEditor.BlockSize - 1) / TextureEditor.BlockSize;
        var columnStep = Math.Max(1, columns / MaximumComparedColumns);
        var rowStep = Math.Max(1, rows / MaximumComparedColumns);
        var (total, count) = (0f, 0);
        var channels = GetChannels(leftHeader) * GetChannels(rightHeader);
        Span<ColorRgba32> pixels = stackalloc ColorRgba32[TextureEditor.BlockPixels];
        for (var row = 0; row < rows; row += rowStep)
        {
            if (ReadRow(left, leftHeader, height, row) is not { } leftRow || ReadRow(right, rightHeader, height, row) is not { } rightRow)
                return false;

            // Variants of a texture are often only different in one place. Nothing has to be read out of the rest.
            if (leftRow.Data.AsSpan().SequenceEqual(rightRow.Data))
            {
                count += (columns + columnStep - 1) / columnStep;
                continue;
            }

            for (var column = 0; column < columns; column += columnStep)
            {
                var difference = Vector4.Abs(GetAverage(leftRow, column, pixels) - GetAverage(rightRow, column, pixels)) * channels;
                var largest = Math.Max(Math.Max(difference.X, difference.Y), Math.Max(difference.Z, difference.W));
                if (largest > LargestBlockDifference)
                    return false;

                total += largest;
                ++count;
            }
        }

        return total <= LargestAverageDifference * count;
    }

    private static Vector4 GetAverage(TextureEditor row, int column, Span<ColorRgba32> pixels)
    {
        pixels.Clear();
        row.ReadBlock(row.Levels[0], column, 0, pixels);
        var sum = Vector4.Zero;
        foreach (var pixel in pixels)
            sum += new Vector4(pixel.r, pixel.g, pixel.b, pixel.a);
        return sum / pixels.Length;
    }

    /// <summary> Some formats only have a part of the channels. </summary>
    private static Vector4 GetChannels(byte[] header)
        => (TexFile.TextureFormat)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) switch
        {
            TexFile.TextureFormat.BC5 => new Vector4(1f, 1f, 0f, 0f),
            TexFile.TextureFormat.B8G8R8X8 => new Vector4(1f, 1f, 1f, 0f),
            _ => Vector4.One
        };

    /// <summary> One row of blocks as a texture of its own, so that large textures do not have to be read completely. </summary>
    private static TextureEditor? ReadRow(Stream file, byte[] header, int height, int row)
    {
        var rowHeight = Math.Min(TextureEditor.BlockSize, height - row * TextureEditor.BlockSize);
        if (TextureEditor.GetRowSize(header) is not { } size || TextureEditor.GetRowSize(header, rowHeight) is not { } ownSize)
            return null;

        var data = new byte[HeaderSize + ownSize];
        header.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)rowHeight);
        data[14] = 1;
        file.Position = HeaderSize + (long)row * size;
        return file.ReadAtLeast(data.AsSpan(HeaderSize), ownSize, false) == ownSize ? TextureEditor.OpenNumbers(data) : null;
    }

    private static byte[]? ReadHeader(Stream file)
    {
        var header = new byte[HeaderSize];
        return file.ReadAtLeast(header, HeaderSize, false) == HeaderSize ? header : null;
    }
}
