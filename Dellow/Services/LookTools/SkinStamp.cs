using System.Runtime.InteropServices;
using Dellow.Services.ModelViewer;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.LookTools;

/// <summary> A picture of the user, for the skin. </summary>
/// <param name="Pixels"> Red, green, blue and opacity, one byte each, from the top left. </param>
public sealed class StampPicture(string name, int width, int height, byte[] pixels)
{
    private readonly Lazy<Level[]> _levels = new(() => CreateLevels(width, height, pixels));
    private ViewerTexture? _texture;

    /// <summary> The same picture for the 3D viewer. The first time takes a moment. </summary>
    public ViewerTexture Texture
        => _texture ??= new ViewerTexture(width, height, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UNORM, _levels.Value.Select(level =>
        {
            const int channels = 4;
            var data = new ushort[level.Pixels.Length * channels];
            for (var i = 0; i < data.Length; ++i)
                data[i] = (ushort)MathF.Round(Math.Clamp(level.Pixels[i / channels][i % channels], 0f, 1f) * ushort.MaxValue);
            return new ViewerTexture.Level(MemoryMarshal.AsBytes(data.AsSpan()).ToArray(), level.Width * channels * sizeof(ushort));
        }).ToArray());

    public string Name
        => name;

    public int Width
        => width;

    public int Height
        => height;

    public byte[] Pixels
        => pixels;

    /// <summary> The picture as it was in the file, or null if this is that one. </summary>
    public StampPicture? Original { get; init; }

    public StampPictureEdit Edit { get; init; } = StampPictureEdit.None;

    /// <summary> Colors that are multiplied with the opacity already, so that they can be mixed. </summary>
    private sealed record Level(int Width, int Height, Vector4[] Pixels);

    /// <param name="place"> From zero to one, from the top left. </param>
    /// <param name="footprint"> How many pixels of the picture the point covers in each direction. </param>
    /// <returns> The color, multiplied with the opacity. </returns>
    public Vector4 Sample(Vector2 place, float footprint)
    {
        var levels = _levels.Value;
        var detail = Math.Clamp(MathF.Log2(Math.Max(footprint, 1f)), 0f, levels.Length - 1);
        var first = (int)detail;
        var color = Sample(levels[first], place);
        return first + 1 < levels.Length ? Vector4.Lerp(color, Sample(levels[first + 1], place), detail - first) : color;
    }

    private static Vector4 Sample(Level level, Vector2 place)
    {
        var x = place.X * level.Width - 0.5f;
        var y = place.Y * level.Height - 0.5f;
        var (left, top) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (partX, partY) = (x - left, y - top);
        return Vector4.Lerp(Vector4.Lerp(Get(left, top), Get(left + 1, top), partX),
            Vector4.Lerp(Get(left, top + 1), Get(left + 1, top + 1), partX), partY);

        // There is nothing around the picture, which makes its edges smooth.
        Vector4 Get(int column, int row)
            => column < 0 || row < 0 || column >= level.Width || row >= level.Height ? Vector4.Zero : level.Pixels[row * level.Width + column];
    }

    private static Level[] CreateLevels(int width, int height, byte[] pixels)
    {
        var first = new Vector4[width * height];
        for (var i = 0; i < first.Length; ++i)
        {
            var opacity = pixels[i * 4 + 3] / 255f;
            // Mixed as light, like the colors of the skin.
            var color = new Vector3(pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2]) / 255f;
            first[i] = new Vector4(color * color * opacity, opacity);
        }

        var levels = new List<Level> { new(width, height, first) };
        while (levels[^1] is { } last && (last.Width > 1 || last.Height > 1))
        {
            var (newWidth, newHeight) = (Math.Max(1, last.Width / 2), Math.Max(1, last.Height / 2));
            var smaller = new Vector4[newWidth * newHeight];
            for (var y = 0; y < newHeight; ++y)
            for (var x = 0; x < newWidth; ++x)
            {
                var (right, bottom) = (Math.Min(x * 2 + 1, last.Width - 1), Math.Min(y * 2 + 1, last.Height - 1));
                smaller[y * newWidth + x] = (last.Pixels[y * 2 * last.Width + x * 2] + last.Pixels[y * 2 * last.Width + right]
                                             + last.Pixels[bottom * last.Width + x * 2] + last.Pixels[bottom * last.Width + right]) / 4f;
            }

            levels.Add(new Level(newWidth, newHeight, smaller));
        }

        return [.. levels];
    }
}

/// <summary> Where a picture is on the skin or on gear, before any pose. </summary>
/// <param name="Normal"> Away from the skin. </param>
/// <param name="Up"> Where the top of the picture is, along the surface. </param>
/// <param name="Size"> The longer side, in meters. </param>
/// <param name="Turn"> Clockwise, in radians. </param>
/// <param name="Strength"> From zero to one. </param>
public sealed record SkinStamp(StampPicture Picture, Vector3 Position, Vector3 Normal, Vector3 Up, float Size, float Turn = 0f,
    float Strength = 1f, bool IsMirrored = false)
{
    // How far the surface can curve away from the middle of the picture, in meters.
    private const float SmallestDepth = 0.04f;
    private const float LargestDepth = 0.2f;
    private const float DepthShare = 0.6f;

    /// <summary> The path of the model of the gear that it is on, or null for the skin. </summary>
    public string? GearPath { get; init; }

    /// <summary> Whether it may be on the other side as well, where both sides have the same part of the texture. </summary>
    public bool IsOnBothSides { get; init; }

    /// <summary> The same picture on the other side of the body, as in a mirror. The middle of the body is where X is zero. </summary>
    public SkinStamp GetOtherSide()
    {
        return this with { Position = Flip(Position), Normal = Flip(Normal), Up = Flip(Up), Turn = 0f - Turn, IsMirrored = !IsMirrored };

        static Vector3 Flip(Vector3 vector)
            => vector with { X = -vector.X };
    }

    public StampProjection GetProjection()
    {
        var (right, up) = GetSides();
        var normal = Vector3.Normalize(Normal);
        return new StampProjection(new Vector4(Position, 0f), new Vector4(right / Math.Max(right.LengthSquared(), 1e-12f), Math.Clamp(Strength, 0f, 1f)),
            new Vector4(up / Math.Max(up.LengthSquared(), 1e-12f), 0f), new Vector4(normal / Math.Clamp(Size * DepthShare, SmallestDepth, LargestDepth), 0f),
            new Vector4(normal, 0f));
    }

    /// <summary> Half of the picture to the right and to the top. </summary>
    public (Vector3 Right, Vector3 Up) GetSides()
        => GetSides(Normal, Up);

    /// <summary> The same for a place where the skin has moved to. </summary>
    public (Vector3 Right, Vector3 Up) GetSides(Vector3 normal, Vector3 upward)
    {
        normal = Vector3.Normalize(normal);
        upward -= normal * Vector3.Dot(upward, normal);
        if (upward.LengthSquared() < 1e-8f)
            upward = Vector3.Cross(normal, MathF.Abs(normal.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ);
        upward = Vector3.Normalize(upward);
        var right = Vector3.Cross(upward, normal);
        var (sine, cosine) = MathF.SinCos(Turn);
        var up = upward * cosine + right * sine;
        right = right * cosine - upward * sine;
        var longest = (float)Math.Max(Picture.Width, Picture.Height);
        return (right * (Size * Picture.Width / longest / 2f) * (IsMirrored ? -1f : 1f), up * (Size * Picture.Height / longest / 2f));
    }
}
