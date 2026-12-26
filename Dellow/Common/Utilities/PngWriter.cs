using System.Buffers.Binary;
using System.IO.Compression;

namespace Dellow.Common.Utilities;

/// <summary> Writes pictures with see-through parts, without the graphics card. </summary>
public static class PngWriter
{
    private const int Channels = 4;
    // Each row says how it was packed. This one stores the difference to the pixel on the left.
    private const byte DifferenceToLeft = 1;
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] ChecksumTable = CreateChecksumTable();

    /// <param name="pixels"> Red, green, blue and opacity, one byte each, from the top left. </param>
    public static byte[] Write(int width, int height, ReadOnlySpan<byte> pixels)
    {
        var rowSize = width * Channels;
        if (width <= 0 || height <= 0 || pixels.Length != rowSize * height)
            throw new ArgumentException("The size does not fit to the pixels.");

        using var packed = new MemoryStream();
        using (var stream = new ZLibStream(packed, CompressionLevel.Optimal, true))
        {
            var row = new byte[rowSize + 1];
            row[0] = DifferenceToLeft;
            for (var y = 0; y < height; ++y)
            {
                var source = pixels.Slice(y * rowSize, rowSize);
                for (var x = 0; x < rowSize; ++x)
                    row[x + 1] = (byte)(source[x] - (x < Channels ? 0 : source[x - Channels]));
                stream.Write(row);
            }
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        // Eight bits for each color, and colors with opacity.
        (header[8], header[9]) = (8, 6);

        using var file = new MemoryStream();
        file.Write(Signature);
        WriteChunk(file, "IHDR"u8, header);
        WriteChunk(file, "IDAT"u8, packed.ToArray());
        WriteChunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    private static void WriteChunk(Stream file, ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        file.Write(number);
        file.Write(name);
        file.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~AddToChecksum(AddToChecksum(uint.MaxValue, name), data));
        file.Write(number);
    }

    private static uint AddToChecksum(uint checksum, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
            checksum = ChecksumTable[(byte)(checksum ^ value)] ^ (checksum >> 8);
        return checksum;
    }

    private static uint[] CreateChecksumTable()
    {
        var table = new uint[256];
        for (var i = 0u; i < table.Length; ++i)
        {
            var value = i;
            for (var bit = 0; bit < 8; ++bit)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }

        return table;
    }
}
