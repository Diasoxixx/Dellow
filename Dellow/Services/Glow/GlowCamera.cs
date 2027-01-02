namespace Dellow.Services.Glow;

/// <summary> Turns places of the world into places on the screen. It is read once per picture, as there are thousands of them. </summary>
public sealed class GlowCamera
{
    private readonly Matrix4x4 _matrix;
    private readonly Vector2 _middle;
    private readonly Vector2 _half;
    // How many pixels one yalm has at a distance of one yalm.
    private readonly float _pixels;

    /// <param name="matrix"> From the world to the picture, for vectors on the left side of it. </param>
    /// <param name="origin"> The top left corner of the picture. </param>
    public GlowCamera(Matrix4x4 matrix, Vector3 position, Vector2 origin, Vector2 size)
    {
        (_matrix, Position, Origin, Size) = (matrix, position, origin, size);
        _half = new Vector2(size.X, -size.Y) * 0.5f;
        _middle = origin + size * 0.5f;
        _pixels = size.Y * 0.5f * new Vector3(matrix.M12, matrix.M22, matrix.M32).Length();
    }

    public Vector3 Position { get; }
    public Vector2 Origin { get; }
    public Vector2 Size { get; }

    private float GetDepth(Vector3 point)
        => point.X * _matrix.M14 + point.Y * _matrix.M24 + point.Z * _matrix.M34 + _matrix.M44;

    /// <summary> Null behind the camera. </summary>
    public Vector2? Project(Vector3 point)
    {
        var place = Vector4.Transform(new Vector4(point, 1f), _matrix);
        return place.W <= 0.0001f ? null : _middle + new Vector2(place.X, place.Y) / place.W * _half;
    }

    /// <summary> How many pixels one yalm has at a point. </summary>
    public float GetScale(Vector3 point)
        => GetDepth(point) is var depth and > 0.0001f ? _pixels / depth : 0f;

    /// <summary> Whether some of a ball can be in the picture. </summary>
    /// <param name="margin"> In pixels, for what does not get smaller with the distance. </param>
    public bool CanSee(Vector3 center, float radius, float margin)
    {
        var depth = GetDepth(center);
        if (depth <= -radius)
            return false;

        // It can reach around the camera.
        if (depth <= radius * 1.5f || Project(center) is not { } point)
            return true;

        // Things at the front of it are larger, and things at the edge of the picture are stretched.
        var reach = new Vector2(_pixels / (depth - radius) * radius * 1.5f + margin);
        var (low, high) = (point + reach - Origin, point - reach - Origin);
        return low.X >= 0f && low.Y >= 0f && high.X <= Size.X && high.Y <= Size.Y;
    }
}
