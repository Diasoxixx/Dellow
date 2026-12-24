namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Makes small pictures larger without the blur of simple stretching. Edges are followed along their direction, so that
/// outlines, hair and patterns stay thin and smooth, and the result is sharpened without bright or dark borders.
/// </summary>
internal static class PictureEnlarger
{
    private const int Channels = 4;
    // How much longer the reach along a clear edge is than across it.
    private const float Stretch = 2f;
    // Also a bit wider across it. Otherwise, slanted edges get steps.
    private const float Widening = 0.15f;
    private const float Sharpness = 1.2f;

    /// <summary> Doubles both sides of a picture with four bytes for each pixel. The last one is not used. </summary>
    public static byte[] Double(ReadOnlyMemory<byte> source, int width, int height)
    {
        var pixels = ReadColors(source.Span, width, height);
        return Sharpen(Enlarge(pixels, width, height), width * 2, height * 2);
    }

    private static Vector3[] ReadColors(ReadOnlySpan<byte> source, int width, int height)
    {
        var result = new Vector3[width * height];
        for (var i = 0; i < result.Length; ++i)
            result[i] = new Vector3(source[i * Channels], source[i * Channels + 1], source[i * Channels + 2]);
        return result;
    }

    private static float GetBrightness(Vector3 color)
        => Vector3.Dot(color, new Vector3(0.299f, 0.587f, 0.114f));

    private static Vector3[] Enlarge(Vector3[] source, int width, int height)
    {
        var edges = FindEdges(source, width, height);
        var result = new Vector3[width * height * 4];
        Parallel.For(0, height * 2, y =>
        {
            for (var x = 0; x < width * 2; ++x)
            {
                // The middle of a new pixel is a quarter of an old one away from the middle of that.
                var place = new Vector2((x + 0.5f) / 2f - 0.5f, (y + 0.5f) / 2f - 0.5f);
                var (left, top) = ((int)MathF.Floor(place.X), (int)MathF.Floor(place.Y));
                var part = place - new Vector2(left, top);
                var edge = Vector3.Lerp(Vector3.Lerp(At(edges, left, top), At(edges, left + 1, top), part.X),
                    Vector3.Lerp(At(edges, left, top + 1), At(edges, left + 1, top + 1), part.X), part.Y);
                var (across, clarity) = GetDirection(edge);
                var along = new Vector2(-across.Y, across.X);
                var alongScale = 1f / (1f + (Stretch - 1f) * clarity);
                var acrossScale = 1f - Widening * clarity;

                var sum = Vector3.Zero;
                var total = 0f;
                for (var j = -1; j <= 2; ++j)
                    for (var i = -1; i <= 2; ++i)
                    {
                        var offset = new Vector2(i, j) - part;
                        var distance = new Vector2(Vector2.Dot(offset, along) * alongScale, Vector2.Dot(offset, across) * acrossScale)
                            .Length();
                        var weight = GetWeight(distance);
                        sum += At(source, left + i, top + j) * weight;
                        total += weight;
                    }

                var (a, b, c, d) = (At(source, left, top), At(source, left + 1, top), At(source, left, top + 1), At(source, left + 1, top + 1));
                var color = total > 0.01f ? sum / total : (a + b + c + d) / 4f;
                // Colors that none of the pixels around it have would be seen as a second line next to the edge.
                result[y * width * 2 + x] = Vector3.Clamp(color, Vector3.Min(Vector3.Min(a, b), Vector3.Min(c, d)),
                    Vector3.Max(Vector3.Max(a, b), Vector3.Max(c, d)));
            }
        });
        return result;

        T At<T>(T[] values, int x, int y)
            => values[Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)];
    }

    /// <summary> How the brightness changes around each pixel: to the side, up and down, and both together. </summary>
    private static Vector3[] FindEdges(Vector3[] source, int width, int height)
    {
        var brightness = Array.ConvertAll(source, GetBrightness);
        var changes = new Vector3[source.Length];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; ++x)
            {
                var side = (2f * (At(x + 1, y) - At(x - 1, y)) + At(x + 1, y - 1) - At(x - 1, y - 1) + At(x + 1, y + 1) - At(x - 1, y + 1)) / 8f;
                var down = (2f * (At(x, y + 1) - At(x, y - 1)) + At(x - 1, y + 1) - At(x - 1, y - 1) + At(x + 1, y + 1) - At(x + 1, y - 1)) / 8f;
                changes[y * width + x] = new Vector3(side * side, down * down, side * down);
            }
        });

        // A single pixel says little about the direction of a line.
        var result = new Vector3[source.Length];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; ++x)
            {
                var sum = Vector3.Zero;
                for (var j = -1; j <= 1; ++j)
                    for (var i = -1; i <= 1; ++i)
                        sum += changes[Math.Clamp(y + j, 0, height - 1) * width + Math.Clamp(x + i, 0, width - 1)]
                               * ((2 - Math.Abs(i)) * (2 - Math.Abs(j)));
                result[y * width + x] = sum / 16f;
            }
        });
        return result;

        float At(int x, int y)
            => brightness[Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)];
    }

    /// <summary> The direction across an edge, and how clear it is from zero to one. </summary>
    private static (Vector2 Across, float Clarity) GetDirection(Vector3 edge)
    {
        var difference = edge.X - edge.Y;
        var spread = MathF.Sqrt(difference * difference + 4f * edge.Z * edge.Z);
        var strength = edge.X + edge.Y;
        // Flat areas only have noise, which has no direction.
        if (strength < 0.5f || spread < 0.001f)
            return (Vector2.UnitX, 0f);

        var angle = 0.5f * MathF.Atan2(2f * edge.Z, difference);
        return (new Vector2(MathF.Cos(angle), MathF.Sin(angle)), spread / strength * MathF.Min(1f, strength / 8f));
    }

    /// <summary> A wave that ends after two pixels, which keeps more detail than an average. </summary>
    private static float GetWeight(float distance)
    {
        if (distance >= 2f)
            return 0f;
        if (distance < 0.001f)
            return 1f;

        var angle = MathF.PI * distance;
        return 2f * MathF.Sin(angle) * MathF.Sin(angle / 2f) / (angle * angle);
    }

    private static byte[] Sharpen(Vector3[] source, int width, int height)
    {
        var result = new byte[source.Length * Channels];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; ++x)
            {
                var color = source[y * width + x];
                var (minimum, maximum, sum) = (color, color, Vector3.Zero);
                // The pixels were doubled, so the detail is about two of the new ones wide.
                for (var j = -2; j <= 2; ++j)
                    for (var i = -2; i <= 2; ++i)
                    {
                        var other = source[Math.Clamp(y + j, 0, height - 1) * width + Math.Clamp(x + i, 0, width - 1)];
                        sum += other * (Kernel[j + 2] * Kernel[i + 2]);
                        minimum = Vector3.Min(minimum, other);
                        maximum = Vector3.Max(maximum, other);
                    }

                var sharp = color + (color - sum) * Sharpness;
                var final = Vector3.Clamp(sharp, minimum, maximum);
                var at = (y * width + x) * Channels;
                for (var i = 0; i < 3; ++i)
                    result[at + i] = (byte)Math.Clamp(MathF.Round(final[i]), 0f, 255f);
                result[at + 3] = byte.MaxValue;
            }
        });
        return result;
    }

    private static readonly float[] Kernel = [1f / 16f, 4f / 16f, 6f / 16f, 4f / 16f, 1f / 16f];
}
