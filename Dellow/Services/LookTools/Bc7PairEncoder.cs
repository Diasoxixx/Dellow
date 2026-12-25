using BCnEncoder.Shared;

namespace Dellow.Services.LookTools;

/// <summary>
/// Compresses blocks with an edge, such as the outline of a picture. The format can split a block into two regions with a line
/// of colors each, in one of 64 ways. The likely ways are found by how close the colors of both regions are to a line, and
/// only the best ones are tried. Trying everything takes several hundred times as long.
/// </summary>
internal static class Bc7PairEncoder
{
    private const int PixelCount = Bc7BlockEncoder.PixelCount;
    private const int Tries = 4;
    private static readonly int[] FourSteps = [0, 21, 43, 64];
    private static readonly int[] EightSteps = [0, 9, 18, 27, 37, 46, 55, 64];

    // From the format. Each bit is a pixel of the second region.
    private static readonly ushort[] Partitions =
    [
        0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
        0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
        0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
        0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22
    ];

    // The pixel of the second region whose highest bit is not saved. In the first region, it is always the first pixel.
    private static readonly byte[] Anchors =
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
        15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15
    ];

    /// <param name="Number"> The number of zeros before the first set bit of a block. </param>
    /// <param name="ColorBits"> For each number of a color, without the shared bit. </param>
    /// <param name="IsBitShared"> Whether both ends of a line have the same last bit. </param>
    private sealed record Mode(int Number, int ColorBits, bool IsBitShared, bool HasOpacity, int[] Weights);

    private static readonly Mode[] OpaqueModes = [new(1, 6, true, false, EightSteps), new(3, 7, false, false, FourSteps)];
    private static readonly Mode[] TransparentModes = [new(7, 5, false, true, FourSteps)];

    /// <param name="Start"> As it is saved, with the shared bit as the last one. </param>
    private record struct Line(Vector4 Start, Vector4 End);

    /// <param name="error"> The average square of how far a color is from the right one, for all four numbers of it. </param>
    public static UInt128 Encode(ReadOnlySpan<ColorRgba32> pixels, out float error)
    {
        Span<Vector4> colors = stackalloc Vector4[PixelCount];
        var isOpaque = true;
        for (var i = 0; i < PixelCount; ++i)
        {
            colors[i] = new Vector4(pixels[i].r, pixels[i].g, pixels[i].b, pixels[i].a);
            isOpaque &= pixels[i].a == byte.MaxValue;
        }

        Span<int> partitions = stackalloc int[Tries];
        FindPartitions(colors, partitions);

        UInt128 result = 0;
        var smallest = float.MaxValue;
        Span<Vector4> region = stackalloc Vector4[PixelCount];
        Span<int> places = stackalloc int[PixelCount];
        Span<int> regionIndices = stackalloc int[PixelCount];
        Span<int> indices = stackalloc int[PixelCount];
        Span<Line> lines = stackalloc Line[2];
        foreach (var partition in partitions)
        foreach (var mode in isOpaque ? OpaqueModes : TransparentModes)
        {
            var sum = 0f;
            for (var second = 0; second < 2; ++second)
            {
                var count = 0;
                for (var i = 0; i < PixelCount; ++i)
                    if ((Partitions[partition] >> i & 1) == second)
                        (region[count], places[count++]) = (colors[i], i);
                sum += FitLine(mode, region[..count], regionIndices[..count], out lines[second]);
                for (var i = 0; i < count; ++i)
                    indices[places[i]] = regionIndices[i];
            }

            if (sum >= smallest)
                continue;

            smallest = sum;
            result = Write(mode, partition, lines, indices);
        }

        error = smallest / (PixelCount * 4);
        return result;
    }

    /// <summary> Finds the ways to split the block where the colors of both regions are closest to a line. </summary>
    private static void FindPartitions(ReadOnlySpan<Vector4> colors, Span<int> best)
    {
        // Numbers close to zero, so that nothing is lost by rounding.
        var center = Vector4.Zero;
        foreach (var color in colors)
            center += color / PixelCount;
        Span<Vector4> points = stackalloc Vector4[PixelCount];
        var total = default(Spread);
        for (var i = 0; i < PixelCount; ++i)
        {
            points[i] = colors[i] - center;
            total.Add(points[i]);
        }

        Span<float> errors = stackalloc float[best.Length];
        errors.Fill(float.MaxValue);
        for (var partition = 0; partition < Partitions.Length; ++partition)
        {
            var second = default(Spread);
            for (var mask = (uint)Partitions[partition]; mask != 0; mask &= mask - 1)
                second.Add(points[BitOperations.TrailingZeroCount(mask)]);
            var error = second.GetDistance() + total.Without(second).GetDistance();
            for (var i = 0; i < best.Length; ++i)
            {
                if (error >= errors[i])
                    continue;

                errors[i..^1].CopyTo(errors[(i + 1)..]);
                best[i..^1].CopyTo(best[(i + 1)..]);
                (errors[i], best[i]) = (error, partition);
                break;
            }
        }
    }

    /// <summary> How a few colors are spread out. </summary>
    private struct Spread
    {
        private int _count;
        private Vector4 _sum;
        private Matrix4x4 _products;

        public void Add(Vector4 color)
        {
            ++_count;
            _sum += color;
            _products += GetProducts(color, color);
        }

        public readonly Spread Without(in Spread other)
            => new() { _count = _count - other._count, _sum = _sum - other._sum, _products = _products - other._products };

        /// <summary> The sum of the squares of how far the colors are from the best line through them. </summary>
        public readonly float GetDistance()
        {
            var products = _products - GetProducts(_sum / _count, _sum);
            var all = products.M11 + products.M22 + products.M33 + products.M44;
            // A good start for the direction of the line. Each step below makes it better.
            var direction = GetRow(products, 0);
            for (var i = 1; i < 4; ++i)
                if (GetRow(products, i) is var row && row.LengthSquared() > direction.LengthSquared())
                    direction = row;
            for (var i = 0; i < 3; ++i)
            {
                if (direction.LengthSquared() < 1e-6f)
                    return Math.Max(all, 0f);
                direction = Vector4.Transform(Vector4.Normalize(direction), products);
            }

            return Math.Max(all - direction.Length(), 0f);
        }

        private static Vector4 GetRow(in Matrix4x4 matrix, int row)
            => new(matrix[row, 0], matrix[row, 1], matrix[row, 2], matrix[row, 3]);

        private static Matrix4x4 GetProducts(Vector4 first, Vector4 second)
        {
            var (x, y, z, w) = (second * first.X, second * first.Y, second * first.Z, second * first.W);
            return new Matrix4x4(x.X, x.Y, x.Z, x.W, y.X, y.Y, y.Z, y.W, z.X, z.Y, z.Z, z.W, w.X, w.Y, w.Z, w.W);
        }
    }

    /// <returns> The sum of the squares of how far the colors are from the right ones. </returns>
    private static float FitLine(Mode mode, ReadOnlySpan<Vector4> colors, Span<int> best, out Line bestLine)
    {
        var center = Vector4.Zero;
        foreach (var color in colors)
            center += color;
        var (start, end) = Bc7BlockEncoder.FindLine(colors, center / colors.Length);
        Span<int> indices = stackalloc int[colors.Length];
        Span<Vector4> steps = stackalloc Vector4[mode.Weights.Length];
        var smallest = float.MaxValue;
        bestLine = default;
        for (var pass = 0; pass < 2; ++pass)
        {
            for (var bits = 0; bits < 4; ++bits)
            {
                var (startBit, endBit) = (bits & 1, bits >> 1);
                if (mode.IsBitShared && startBit != endBit)
                    continue;

                var line = new Line(Round(mode, start, startBit), Round(mode, end, endBit));
                Bc7BlockEncoder.GetSteps(Expand(mode, line.Start), Expand(mode, line.End), mode.Weights, steps);
                var error = Bc7BlockEncoder.Match(colors, steps, indices);
                if (error >= smallest)
                    continue;

                (smallest, bestLine) = (error, line);
                indices.CopyTo(best);
            }

            if (pass == 0)
                (start, end) = Bc7BlockEncoder.Refine(colors, best, mode.Weights, start, end);
        }

        return smallest;
    }

    private static Vector4 Round(Mode mode, Vector4 color, int lastBit)
    {
        var largest = (1 << mode.ColorBits) - 1;
        var scale = ((1 << mode.ColorBits + 1) - 1) / 255f;
        return new Vector4(Round(color.X), Round(color.Y), Round(color.Z), Round(color.W));

        float Round(float value)
            => Math.Clamp(MathF.Round((value * scale - lastBit) / 2f), 0f, largest) * 2f + lastBit;
    }

    /// <summary> The color that the graphics card makes of a saved one. </summary>
    private static Vector4 Expand(Mode mode, Vector4 color)
    {
        var bits = mode.ColorBits + 1;
        return new Vector4(Expand(color.X), Expand(color.Y), Expand(color.Z), mode.HasOpacity ? Expand(color.W) : byte.MaxValue);

        float Expand(float value)
            => (int)value << 8 - bits | (int)value >> 2 * bits - 8;
    }

    private static UInt128 Write(Mode mode, int partition, Span<Line> lines, Span<int> indices)
    {
        // The highest bit of one pixel in each region is not saved, and always zero.
        for (var second = 0; second < 2; ++second)
        {
            if (indices[second == 0 ? 0 : Anchors[partition]] < mode.Weights.Length / 2)
                continue;

            lines[second] = new Line(lines[second].End, lines[second].Start);
            for (var i = 0; i < PixelCount; ++i)
                if ((Partitions[partition] >> i & 1) == second)
                    indices[i] = mode.Weights.Length - 1 - indices[i];
        }

        UInt128 result = 0;
        var offset = 0;
        Add(1 << mode.Number, mode.Number + 1);
        Add(partition, 6);
        for (var i = 0; i < (mode.HasOpacity ? 4 : 3); ++i)
            foreach (var line in lines)
            {
                Add((int)line.Start[i] >> 1, mode.ColorBits);
                Add((int)line.End[i] >> 1, mode.ColorBits);
            }

        foreach (var line in lines)
        {
            Add((int)line.Start.X & 1, 1);
            if (!mode.IsBitShared)
                Add((int)line.End.X & 1, 1);
        }

        var indexBits = BitOperations.Log2((uint)mode.Weights.Length);
        for (var i = 0; i < PixelCount; ++i)
            Add(indices[i], i == 0 || i == Anchors[partition] ? indexBits - 1 : indexBits);
        return result;

        void Add(int value, int count)
        {
            result |= (UInt128)(uint)value << offset;
            offset += count;
        }
    }
}
