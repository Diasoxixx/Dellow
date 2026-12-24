using System.Buffers.Binary;
using Dellow.Features.Pmp;

namespace Dellow.Features.Mods;

public enum FileMatch
{
    None,

    /// <summary> The same content in another form, such as a texture that was made smaller. </summary>
    Resaved,

    Same
}

/// <summary> Tells whether a saved file is the one of a mod, even if a program saved it again in between. </summary>
public static class ModFileComparer
{
    private const int ModelHeaderSize = 0x44;
    private const int TextureHeaderSize = 80;
    // Single colors and other tiny pictures are the same in many mods.
    private const int MinimumDataSize = 1024;

    public static FileMatch Compare(string modFile, string savedFile)
    {
        if (FileContent.IsSame(modFile, savedFile))
            return FileMatch.Same;

        if (IsResaved(modFile, savedFile))
            return FileMatch.Resaved;

        // Penumbra keeps the original next to files that it converted.
        return FileContent.IsSame($"{modFile}.bak", savedFile) ? FileMatch.Same : FileMatch.None;
    }

    private static bool IsResaved(string modFile, string savedFile)
    {
        if (!File.Exists(modFile) || !File.Exists(savedFile))
            return false;

        return Path.GetExtension(modFile).ToLowerInvariant() switch
        {
            ".mdl" => HasSameShape(modFile, savedFile),
            ".tex" => IsSmallerVersion(modFile, savedFile) || IsSmallerVersion(savedFile, modFile),
            _ => false
        };
    }

    /// <summary> Importing and converting a model changes how it is described, but not its vertices and triangles. </summary>
    private static bool HasSameShape(string left, string right)
    {
        using var leftStream = File.OpenRead(left);
        using var rightStream = File.OpenRead(right);
        return SkipModelDescription(leftStream) && SkipModelDescription(rightStream) && HasSameRest(leftStream, rightStream);

        static bool SkipModelDescription(FileStream stream)
        {
            Span<byte> header = stackalloc byte[ModelHeaderSize];
            if (stream.ReadAtLeast(header, header.Length, false) < header.Length)
                return false;

            var start = ModelHeaderSize + (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..])
                                        + BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            if (start >= stream.Length)
                return false;

            stream.Position = start;
            return true;
        }
    }

    /// <summary>
    /// A texture contains the same picture in several sizes, each half as large as the one before. Making it smaller
    /// removes the first ones, so the end stays the same.
    /// </summary>
    private static bool IsSmallerVersion(string large, string small)
    {
        using var largeStream = File.OpenRead(large);
        using var smallStream = File.OpenRead(small);
        Span<byte> largeHeader = stackalloc byte[TextureHeaderSize];
        Span<byte> smallHeader = stackalloc byte[TextureHeaderSize];
        if (largeStream.ReadAtLeast(largeHeader, TextureHeaderSize, false) < TextureHeaderSize
            || smallStream.ReadAtLeast(smallHeader, TextureHeaderSize, false) < TextureHeaderSize
            || !largeHeader[4..8].SequenceEqual(smallHeader[4..8]))
            return false;

        var (largeWidth, largeHeight) = GetSize(largeHeader);
        var (smallWidth, smallHeight) = GetSize(smallHeader);
        var steps = 0;
        while (largeWidth >> steps > smallWidth)
            ++steps;
        if (smallWidth == 0 || smallHeight == 0 || largeWidth >> steps != smallWidth || largeHeight >> steps != smallHeight
            || largeStream.Length < smallStream.Length)
            return false;

        largeStream.Position = TextureHeaderSize + largeStream.Length - smallStream.Length;
        var start = largeStream.Position;
        if (!HasSameRest(largeStream, smallStream))
            return false;

        largeStream.Position = start;
        return !IsSingleColor(largeStream);

        static (int Width, int Height) GetSize(ReadOnlySpan<byte> header)
            => (BinaryPrimitives.ReadUInt16LittleEndian(header[8..]), BinaryPrimitives.ReadUInt16LittleEndian(header[10..]));
    }

    /// <summary> Pictures of only one color are the same in many mods, so they say nothing. </summary>
    private static bool IsSingleColor(FileStream stream)
    {
        // The largest block of pixels that a format has.
        const int blockSize = 16;
        var buffer = new byte[blockSize * 4096];
        Span<byte> first = stackalloc byte[blockSize];
        stream.ReadExactly(first);
        while (stream.ReadAtLeast(buffer, buffer.Length, false) is > 0 and var count)
            for (var i = 0; i < count; ++i)
                if (buffer[i] != first[i % blockSize])
                    return false;
        return true;
    }

    private static bool HasSameRest(FileStream left, FileStream right)
        => left.Length - left.Position == right.Length - right.Position && left.Length - left.Position >= MinimumDataSize
                                                                      && FileContent.IsSameRest(left, right);
}
