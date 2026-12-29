using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Dellow.Services.BoardGames;

/// <summary>
/// What the men on a part of the board are worth together, in hundredths of a man, for example a chain that protects itself. Learned
/// from games that Dellow played against itself.
/// </summary>
internal sealed class CheckersPatterns
{
    /// <summary> Seven parts are two rows high, and nine are four rows high and half as wide. Each has eight dark squares. </summary>
    private const int PartCount = 16;
    private const int WideCount = 7;
    /// <summary> In how many ways own men, other men and nothing can stand on eight squares. </summary>
    private const int Ways = 6561;

    /// <summary> For eight bits, the number with the same digits that counts by threes. </summary>
    private static readonly ushort[] Threes = Enumerable.Range(0, 256).Select(ToThrees).ToArray();
    private static readonly Lazy<CheckersPatterns?> LongKings = new(() => Load("LongKings"));
    private static readonly Lazy<CheckersPatterns?> Russian = new(() => Load("Russian"));

    /// <summary> For each part and each way, one value while the board is full, and one for when only a few pieces are left. </summary>
    private readonly short[] _values;

    private CheckersPatterns(short[] values)
        => _values = values;

    /// <returns> Null if nothing is known for these rules. </returns>
    public static CheckersPatterns? For(CheckersRules rules)
        => rules.HasFlag(CheckersRules.MenTakeBackwards) ? Russian.Value : rules.HasFlag(CheckersRules.LongKings) ? LongKings.Value : null;

    /// <param name="own"> The men of the side that is on. </param>
    /// <param name="other"> The men of the other side. </param>
    public void AddValues(ulong own, ulong other, int side, ref int early, ref int late)
    {
        var (first, second) = (Pack(own), Pack(other));
        // Each side sees the board from its own end.
        var (firstTurned, secondTurned) = (Reverse(first), Reverse(second));
        if (side < 0)
            (first, second, firstTurned, secondTurned) = (firstTurned, secondTurned, first, second);

        ref var values = ref MemoryMarshal.GetArrayDataReference(_values);
        ref var threes = ref MemoryMarshal.GetArrayDataReference(Threes);
        for (var part = 0; part < PartCount; part++)
        {
            var ownWay = 2 * (part * Ways + Unsafe.Add(ref threes, (int)Cut(first, part)) + 2 * Unsafe.Add(ref threes, (int)Cut(second, part)));
            var otherWay = 2 * (part * Ways + Unsafe.Add(ref threes, (int)Cut(secondTurned, part)) + 2 * Unsafe.Add(ref threes, (int)Cut(firstTurned, part)));
            early += Unsafe.Add(ref values, ownWay) - Unsafe.Add(ref values, otherWay);
            late += Unsafe.Add(ref values, ownWay + 1) - Unsafe.Add(ref values, otherWay + 1);
        }
    }

    /// <summary> The eight squares of a part. </summary>
    private static uint Cut(uint squares, int part)
    {
        if (part < WideCount)
            return squares >> 4 * part & 0xFF;

        var (row, column) = Math.DivRem(part - WideCount, 3);
        var found = squares >> 8 * row + column & 0x3333;
        found = (found | found >> 2) & 0x0F0F;
        return (found | found >> 4) & 0xFF;
    }

    /// <summary> Leaves out the light squares. </summary>
    private static uint Pack(ulong squares)
    {
        squares = (squares | squares >> 1) & 0x5555_5555_5555_5555;
        squares = (squares | squares >> 1) & 0x3333_3333_3333_3333;
        squares = (squares | squares >> 2) & 0x0F0F_0F0F_0F0F_0F0F;
        squares = (squares | squares >> 4) & 0x00FF_00FF_00FF_00FF;
        squares = (squares | squares >> 8) & 0x0000_FFFF_0000_FFFF;
        return (uint)(squares | squares >> 16);
    }

    private static uint Reverse(uint value)
    {
        value = value >> 1 & 0x5555_5555 | (value & 0x5555_5555) << 1;
        value = value >> 2 & 0x3333_3333 | (value & 0x3333_3333) << 2;
        value = value >> 4 & 0x0F0F_0F0F | (value & 0x0F0F_0F0F) << 4;
        return BinaryPrimitives.ReverseEndianness(value);
    }

    private static ushort ToThrees(int bits)
    {
        var result = 0;
        for (var bit = 7; bit >= 0; bit--)
            result = result * 3 + (bits >> bit & 1);
        return (ushort)result;
    }

    private static CheckersPatterns? Load(string name)
    {
        using var stream = typeof(CheckersPatterns).Assembly.GetManifestResourceStream($"Dellow.Checkers.{name}.bin");
        if (stream == null)
            return null;

        using var unpacked = new BrotliStream(stream, CompressionMode.Decompress);
        var values = new short[PartCount * Ways * 2];
        unpacked.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return new CheckersPatterns(values);
    }
}
