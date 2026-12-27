using BCnEncoder.Shared;

namespace Dellow.Services.LookTools;

/// <summary>
/// Compresses blocks with two channels of numbers, such as the rows of a color table. Each channel has two numbers and steps
/// between them. Usual encoders keep the average error small, but here a single number that is too far off shows another fabric.
/// </summary>
internal static class Bc5BlockEncoder
{
    public const int Size = 16;
    private const int PixelCount = 16;
    private const int ChannelSize = Size / 2;
    private const int StepCount = 8;
    private const int StepBits = 3;
    // How far the two numbers are moved to come closer to all others.
    private const int Reach = 6;
    private const int LargestWeight = 256 * PixelCount;
    // Closer than this is not worth more tries.
    private const int GoodError = 2 * LargestWeight;

    /// <param name="pixels"> Only red and green are used. </param>
    public static void Write(ReadOnlySpan<ColorRgba32> pixels, Span<byte> block)
    {
        Span<byte> numbers = stackalloc byte[PixelCount];
        for (var i = 0; i < PixelCount; ++i)
            numbers[i] = pixels[i].r;
        WriteChannel(numbers, block[..ChannelSize], Reach);
        for (var i = 0; i < PixelCount; ++i)
            numbers[i] = pixels[i].g;
        WriteChannel(numbers, block[ChannelSize..], 0);
    }

    public static void Read(ReadOnlySpan<byte> block, Span<ColorRgba32> pixels)
    {
        Span<byte> red = stackalloc byte[StepCount];
        Span<byte> green = stackalloc byte[StepCount];
        GetSteps(block[0], block[1], red);
        GetSteps(block[ChannelSize], block[ChannelSize + 1], green);
        var (redBits, greenBits) = (GetBits(block), GetBits(block[ChannelSize..]));
        for (var i = 0; i < PixelCount; ++i, redBits >>= StepBits, greenBits >>= StepBits)
            pixels[i] = new ColorRgba32(red[(int)(redBits & 7)], green[(int)(greenBits & 7)], 0, byte.MaxValue);

        static ulong GetBits(ReadOnlySpan<byte> channel)
        {
            var bits = 0ul;
            for (var i = ChannelSize - 1; i >= 2; --i)
                bits = bits << 8 | channel[i];
            return bits;
        }
    }

    private static void WriteChannel(ReadOnlySpan<byte> numbers, Span<byte> result, int reach)
    {
        var (lowest, highest) = (byte.MaxValue, byte.MinValue);
        // Without the two numbers that one kind of block always has.
        var (low, high) = (byte.MaxValue, byte.MinValue);
        foreach (var number in numbers)
        {
            (lowest, highest) = (Math.Min(lowest, number), Math.Max(highest, number));
            if (number is not (byte.MinValue or byte.MaxValue))
                (low, high) = (Math.Min(low, number), Math.Max(high, number));
        }

        if (low > high)
            (low, high) = (lowest, highest);
        // If the first number is larger, there are six steps between both. Otherwise, there are four, and also 0 and 255.
        var (first, second) = (highest, lowest);
        Span<byte> steps = stackalloc byte[StepCount];
        var error = GetError(numbers, first, second, steps, int.MaxValue);
        Try(low, high, numbers, steps);
        for (var i = -reach; i <= reach && error >= GoodError; ++i)
        for (var j = -reach; j <= reach && error >= GoodError; ++j)
        {
            if (lowest + i is >= 0 and <= byte.MaxValue and var start && highest + j is >= 0 and <= byte.MaxValue and var end && start < end)
                Try((byte)end, (byte)start, numbers, steps);
            if (low + i is >= 0 and <= byte.MaxValue and var from && high + j is >= 0 and <= byte.MaxValue and var to && from <= to)
                Try((byte)from, (byte)to, numbers, steps);
        }

        GetSteps(first, second, steps);
        var bits = 0ul;
        for (var i = PixelCount - 1; i >= 0; --i)
        {
            var best = 0;
            for (var step = 1; step < StepCount; ++step)
                if (Math.Abs(steps[step] - numbers[i]) < Math.Abs(steps[best] - numbers[i]))
                    best = step;
            bits = bits << StepBits | (uint)best;
        }

        (result[0], result[1]) = (first, second);
        for (var i = 2; i < ChannelSize; ++i, bits >>= 8)
            result[i] = (byte)bits;
        return;

        void Try(byte one, byte other, ReadOnlySpan<byte> wanted, Span<byte> buffer)
        {
            if (error > 0 && GetError(wanted, one, other, buffer, error) is var next && next < error)
                (error, first, second) = (next, one, other);
        }
    }

    /// <summary> The largest one matters most, and then the sum. </summary>
    /// <param name="limit"> It does not have to be exact above this. </param>
    private static int GetError(ReadOnlySpan<byte> numbers, byte first, byte second, Span<byte> steps, int limit)
    {
        GetSteps(first, second, steps);
        var (largest, sum) = (0, 0);
        foreach (var number in numbers)
        {
            var closest = int.MaxValue;
            foreach (var step in steps)
                closest = Math.Min(closest, Math.Abs(step - number));
            largest = Math.Max(largest, closest);
            sum += closest;
            if (largest * LargestWeight + sum >= limit)
                break;
        }

        return largest * LargestWeight + sum;
    }

    private static void GetSteps(byte first, byte second, Span<byte> steps)
    {
        (steps[0], steps[1]) = (first, second);
        var count = first > second ? StepCount - 1 : StepCount - 3;
        for (var i = 1; i < count; ++i)
            steps[i + 1] = (byte)(((count - i) * first + i * second + count / 2) / count);
        if (first <= second)
            (steps[6], steps[7]) = (byte.MinValue, byte.MaxValue);
    }
}
