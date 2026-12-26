using System.Buffers.Binary;
using BCnEncoder.Shared;

namespace Dellow.Services.LookTools;

/// <summary>
/// Compresses blocks that have colors on a line between two others, which nearly all blocks of skin do. Only uses the mode of
/// the format with a single line, which takes a small part of the time of trying them all.
/// </summary>
internal static class Bc7BlockEncoder
{
    public const int PixelCount = 16;
    private const int ModeBits = 1 << 6;
    private static readonly int[] Weights = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    /// <param name="error"> The average square of how far a color is from the right one, for all four numbers of it. </param>
    public static UInt128 Encode(ReadOnlySpan<ColorRgba32> pixels, out float error)
    {
        Span<Vector4> colors = stackalloc Vector4[PixelCount];
        var center = Vector4.Zero;
        for (var i = 0; i < PixelCount; ++i)
            center += colors[i] = new Vector4(pixels[i].r, pixels[i].g, pixels[i].b, pixels[i].a);
        center /= PixelCount;

        var (start, end) = FindLine(colors, center);
        Span<int> best = stackalloc int[PixelCount];
        Span<int> indices = stackalloc int[PixelCount];
        Span<Vector4> steps = stackalloc Vector4[Weights.Length];
        var bestError = float.MaxValue;
        (Vector4 Start, Vector4 End) bestLine = default;
        // The steps between the colors are not even, so the line fits better once it is known which one each pixel has.
        for (var pass = 0; pass < 2; ++pass)
        {
            for (var bits = 0; bits < 4; ++bits)
            {
                var line = (Round(start, bits & 1), Round(end, bits >> 1));
                GetSteps(line.Item1, line.Item2, Weights, steps);
                var lineError = Match(colors, steps, indices);
                if (lineError >= bestError)
                    continue;

                (bestError, bestLine) = (lineError, line);
                indices.CopyTo(best);
            }

            (start, end) = Refine(colors, best, Weights, start, end);
        }

        error = bestError / (PixelCount * 4);
        return Write(bestLine, best);
    }

    public static (Vector4, Vector4) FindLine(ReadOnlySpan<Vector4> colors, Vector4 center)
    {
        var direction = Vector4.Zero;
        foreach (var color in colors)
            if ((color - center).LengthSquared() > direction.LengthSquared())
                direction = color - center;
        if (direction.LengthSquared() < 1e-6f)
            return (center, center);

        for (var i = 0; i < 4; ++i)
        {
            var next = Vector4.Zero;
            foreach (var color in colors)
                next += (color - center) * Vector4.Dot(color - center, direction);
            if (next.LengthSquared() < 1e-6f)
                break;
            direction = Vector4.Normalize(next);
        }

        direction = Vector4.Normalize(direction);
        var (minimum, maximum) = (0f, 0f);
        foreach (var color in colors)
        {
            var place = Vector4.Dot(color - center, direction);
            (minimum, maximum) = (Math.Min(minimum, place), Math.Max(maximum, place));
        }

        return (center + direction * minimum, center + direction * maximum);
    }

    /// <summary> Finds the ends of the line with the smallest error for the steps that the pixels have. </summary>
    public static (Vector4, Vector4) Refine(ReadOnlySpan<Vector4> colors, ReadOnlySpan<int> indices, int[] weights, Vector4 start, Vector4 end)
    {
        var (startStart, startEnd, endEnd) = (0f, 0f, 0f);
        var (startSum, endSum) = (Vector4.Zero, Vector4.Zero);
        for (var i = 0; i < colors.Length; ++i)
        {
            var part = weights[indices[i]] / 64f;
            startStart += (1f - part) * (1f - part);
            startEnd += (1f - part) * part;
            endEnd += part * part;
            startSum += colors[i] * (1f - part);
            endSum += colors[i] * part;
        }

        var determinant = startStart * endEnd - startEnd * startEnd;
        return MathF.Abs(determinant) < 1e-4f
            ? (start, end)
            : ((startSum * endEnd - endSum * startEnd) / determinant, (endSum * startStart - startSum * startEnd) / determinant);
    }

    /// <summary> Each color has seven bits for each number, and one more that all of its numbers share. </summary>
    private static Vector4 Round(Vector4 color, int sharedBit)
        => new(Round(color.X, sharedBit), Round(color.Y, sharedBit), Round(color.Z, sharedBit), Round(color.W, sharedBit));

    private static float Round(float value, int sharedBit)
        => Math.Clamp(MathF.Round((value - sharedBit) / 2f), 0f, 127f) * 2f + sharedBit;

    /// <summary> The colors on a line, rounded like the graphics card does it. </summary>
    public static void GetSteps(Vector4 start, Vector4 end, int[] weights, Span<Vector4> steps)
    {
        for (var i = 0; i < steps.Length; ++i)
        {
            var sum = start * (64 - weights[i]) + end * weights[i] + new Vector4(32f);
            steps[i] = new Vector4((int)sum.X >> 6, (int)sum.Y >> 6, (int)sum.Z >> 6, (int)sum.W >> 6);
        }
    }

    /// <summary> Finds the closest step for each color. </summary>
    /// <returns> The sum of the squares of how far they are away. </returns>
    public static float Match(ReadOnlySpan<Vector4> colors, ReadOnlySpan<Vector4> steps, Span<int> indices)
    {
        var error = 0f;
        for (var i = 0; i < colors.Length; ++i)
        {
            var smallest = float.MaxValue;
            for (var j = 0; j < steps.Length; ++j)
            {
                var distance = Vector4.DistanceSquared(colors[i], steps[j]);
                if (distance >= smallest)
                    continue;

                smallest = distance;
                indices[i] = j;
            }

            error += smallest;
        }

        return error;
    }

    private static UInt128 Write((Vector4 Start, Vector4 End) line, Span<int> indices)
    {
        // The highest bit of the first pixel is not saved, and always zero.
        if (indices[0] >= Weights.Length / 2)
        {
            line = (line.End, line.Start);
            foreach (ref var index in indices)
                index = Weights.Length - 1 - index;
        }

        UInt128 result = ModeBits;
        var offset = 7;
        for (var i = 0; i < 4; ++i)
        {
            Add((int)line.Start[i] >> 1, 7);
            Add((int)line.End[i] >> 1, 7);
        }

        Add((int)line.Start.X & 1, 1);
        Add((int)line.End.X & 1, 1);
        for (var i = 0; i < PixelCount; ++i)
            Add(indices[i], i == 0 ? 3 : 4);
        return result;

        void Add(int value, int count)
        {
            result |= (UInt128)(uint)value << offset;
            offset += count;
        }
    }

    public static void Write(UInt128 block, Span<byte> target)
        => BinaryPrimitives.WriteUInt128LittleEndian(target, block);
}
