namespace Dellow.Services.LookTools;

/// <summary> What the user changed about a picture itself. </summary>
/// <param name="HasNoBackground"> Whether everything in the color of its edge is see-through. </param>
/// <param name="Color"> The color of everything in the picture, from zero to one, or null for its own colors. </param>
public sealed record StampPictureEdit(bool HasNoBackground = false, Vector3? Color = null)
{
    // Pictures that were saved with loss have small differences in one color.
    private const float SameColor = 0.06f;
    private const float OtherColor = 0.3f;
    private const byte SmallestOpacity = 4;

    public static readonly StampPictureEdit None = new();

    /// <summary> Changes a picture as it was in the file. Takes a moment for large ones. </summary>
    public StampPicture Apply(StampPicture original)
    {
        if (this == None)
            return original;

        var pixels = (byte[])original.Pixels.Clone();
        if (HasNoBackground && FindBackground(original) is { } background)
            RemoveBackground(pixels, background);
        if (Color is { } color)
            for (var i = 0; i < pixels.Length; i += 4)
                Write(pixels, i, color);
        return new StampPicture(original.Name, original.Width, original.Height, pixels) { Original = original, Edit = this };
    }

    /// <summary> The most common color along the edge, or null if the edge is see-through. </summary>
    internal static Vector3? FindBackground(StampPicture picture)
    {
        var (width, height, pixels) = (picture.Width, picture.Height, picture.Pixels);
        // Similar colors are counted together, since they are rarely all the same in a photo.
        var groups = new Dictionary<int, (int Count, Vector3 Sum)>();
        var count = 0;
        for (var x = 0; x < width; ++x)
        {
            Add(x, 0);
            Add(x, height - 1);
        }

        for (var y = 0; y < height; ++y)
        {
            Add(0, y);
            Add(width - 1, y);
        }

        var best = groups.Values.OrderByDescending(group => group.Count).FirstOrDefault();
        return best.Count * 2 > count / 2 ? best.Sum / best.Count : null;

        void Add(int x, int y)
        {
            ++count;
            var i = (y * width + x) * 4;
            if (pixels[i + 3] < byte.MaxValue / 2)
                return;

            var key = (pixels[i] + 16) / 32 << 16 | (pixels[i + 1] + 16) / 32 << 8 | (pixels[i + 2] + 16) / 32;
            var group = groups.GetValueOrDefault(key);
            groups[key] = (group.Count + 1, group.Sum + Read(pixels, i));
        }
    }

    private static void RemoveBackground(byte[] pixels, Vector3 background)
    {
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var color = Read(pixels, i);
            var difference = Vector3.Abs(color - background);
            var share = Math.Clamp((MathF.Max(difference.X, MathF.Max(difference.Y, difference.Z)) - SameColor) / (OtherColor - SameColor), 0f, 1f);
            pixels[i + 3] = (byte)MathF.Round(pixels[i + 3] * share);
            if (pixels[i + 3] < SmallestOpacity)
                pixels[i + 3] = 0;
            // The edge of a line is mixed with the background, which would leave a bright border around it.
            else if (share < 1f)
                Write(pixels, i, Vector3.Clamp((color - background * (1f - share)) / share, Vector3.Zero, Vector3.One));
        }
    }

    private static Vector3 Read(byte[] pixels, int index)
        => new Vector3(pixels[index], pixels[index + 1], pixels[index + 2]) / byte.MaxValue;

    private static void Write(byte[] pixels, int index, Vector3 color)
    {
        pixels[index] = (byte)MathF.Round(color.X * byte.MaxValue);
        pixels[index + 1] = (byte)MathF.Round(color.Y * byte.MaxValue);
        pixels[index + 2] = (byte)MathF.Round(color.Z * byte.MaxValue);
    }
}
