using System.Buffers.Binary;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.Effects;

/// <summary> An effect that an animation starts. </summary>
/// <param name="Time"> When it starts, in pictures. </param>
internal sealed record ScheduledEffect(int Time, string Path, Vector3 Scale, Vector3 Turn, Vector3 Place, Vector4 Color);

/// <summary> Reads which effects an animation starts. That is in timelines (.tmb), of which each animation file has some inside. </summary>
internal static class EffectSchedule
{
    private const uint Magic = 0x424C4D54;
    private const int HeaderSize = 12;
    private const int PapFooterOffset = 22;
    // What comes before the offsets in an entry. They are counted from there.
    private const int EntryHeaderSize = 8;
    private const int MaximumEntryCount = 10000;
    // The character that does it, not who it does it to.
    private const int Self = 1;

    /// <summary> The timeline inside of an animation file. </summary>
    /// <param name="movement"> The name of the movement that is played. </param>
    public static IReadOnlyList<ScheduledEffect> ReadAnimation(byte[] pap, string movement)
    {
        var number = HavokReader.ReadAnimationNames(pap).ToList().IndexOf(movement);
        if (number < 0 || pap.Length < PapFooterOffset + 4)
            return [];

        // There is one for each movement, in the same order.
        var offset = BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(PapFooterOffset));
        for (var i = 0;; ++i)
        {
            if (offset < 0 || offset > pap.Length - HeaderSize)
                return [];

            var next = pap.AsSpan(offset).IndexOf("TMLB"u8);
            if (next < 0)
                return [];

            offset += next;
            if (i == number)
                return Read(pap.AsSpan(offset));

            offset += Math.Max(BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(offset + 4)), 4);
        }
    }

    public static IReadOnlyList<ScheduledEffect> Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
            return [];

        var result = new List<ScheduledEffect>();
        var size = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (size >= HeaderSize && size < data.Length)
            data = data[..size];
        var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(data[8..]), MaximumEntryCount);
        for (var (i, offset) = (0, HeaderSize); i < count && offset <= data.Length - EntryHeaderSize; ++i)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[(offset + 4)..]);
            if (length < EntryHeaderSize || length > data.Length - offset)
                break;

            var entry = data.Slice(offset, length);
            if (length >= 28 && (entry.StartsWith("C012"u8) || entry.StartsWith("C173"u8))
                             && ReadText(data, offset + EntryHeaderSize + (long)BinaryPrimitives.ReadInt32LittleEndian(entry[20..])) is { Length: > 0 } path
                             // The upper half says something else.
                             && entry[24] == Self)
            {
                var hasPlace = entry.StartsWith("C012"u8) && length >= 64;
                var color = hasPlace ? ReadNumbers(data, entry, offset, 56, 4, 1f) : [1f, 1f, 1f, 1f];
                result.Add(new ScheduledEffect(BinaryPrimitives.ReadInt16LittleEndian(entry[10..]), path,
                    hasPlace ? new Vector3(ReadNumbers(data, entry, offset, 32, 3, 1f)) : Vector3.One,
                    hasPlace ? new Vector3(ReadNumbers(data, entry, offset, 40, 3, 0f)) : Vector3.Zero,
                    hasPlace ? new Vector3(ReadNumbers(data, entry, offset, 48, 3, 0f)) : Vector3.Zero, new Vector4(color)));
            }

            offset += length;
        }

        return result;
    }

    private static float[] ReadNumbers(ReadOnlySpan<byte> data, ReadOnlySpan<byte> entry, int start, int field, int count, float missing)
    {
        var result = new float[count];
        Array.Fill(result, missing);
        var offset = start + EntryHeaderSize + (long)BinaryPrimitives.ReadInt32LittleEndian(entry[field..]);
        if (BinaryPrimitives.ReadInt32LittleEndian(entry[(field + 4)..]) < count || offset < 0 || offset > data.Length - count * sizeof(float))
            return result;

        for (var i = 0; i < count; ++i)
            if (BinaryPrimitives.ReadSingleLittleEndian(data[((int)offset + i * sizeof(float))..]) is var number && float.IsFinite(number))
                result[i] = number;
        return result;
    }

    private static string? ReadText(ReadOnlySpan<byte> data, long offset)
    {
        if (offset < 0 || offset >= data.Length)
            return null;

        var text = data[(int)offset..];
        return text.IndexOf((byte)0) is > 0 and var end ? Encoding.UTF8.GetString(text[..end]) : null;
    }
}
