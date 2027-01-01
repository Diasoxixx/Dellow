namespace Dellow.Services.Glow;

/// <summary>
/// The place of one person on the screen. What goes around them has to disappear behind them, although it is drawn over the picture
/// of the game, so the body counts as a simple upright shape here.
/// </summary>
/// <param name="Project"> From the world to the screen, or null behind the camera. </param>
/// <param name="Feet"> Where the person stands. </param>
/// <param name="Height"> From the feet to the top of the head, in yalms. </param>
public sealed class GlowView(Func<Vector3, Vector2?> project, Vector3 camera, Vector3 feet, float height)
{
    private const float BodyRadius = 0.2f;

    private readonly Vector2? _feetPoint = project(feet);
    private readonly Vector2? _headPoint = project(feet + Vector3.UnitY * height);

    public Vector3 Feet { get; } = feet;
    public float Height { get; } = height;

    public Vector3 Camera { get; } = camera;

    public Vector2? Project(Vector3 point)
        => project(point);

    /// <summary> A point around the person: how far away, in which direction and how high. </summary>
    public Vector3 Around(float angle, float distance, float up)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return Feet + new Vector3(cos * distance, up, sin * distance);
    }

    /// <summary> How many pixels one yalm has at a point. </summary>
    public float GetScale(Vector3 point)
    {
        var way = point - Camera;
        var side = Vector3.Cross(way, Vector3.UnitY);
        if (side.LengthSquared() < 0.0001f)
            side = Vector3.UnitX;
        return project(point) is { } first && project(point + Vector3.Normalize(side) * 0.1f) is { } second
            ? (second - first).Length() * 10f : 0f;
    }

    /// <summary> From 0 behind the body to 1 where it is not in the way. </summary>
    public float GetVisibility(Vector3 point)
    {
        if (_feetPoint is not { } low || _headPoint is not { } high || project(point) is not { } here)
            return 1f;

        var away = Feet - Camera;
        away.Y = 0f;
        var depth = Vector3.Dot(point - Feet, away.LengthSquared() < 0.0001f ? Vector3.UnitZ : Vector3.Normalize(away));
        if (depth <= 0.02f)
            return 1f;

        var body = high - low;
        // Pulled in, so that the round ends stop at the feet and the head.
        var share = Math.Clamp(Vector2.Dot(here - low, body) / Math.Max(body.LengthSquared(), 1f), 0.08f, 0.92f);
        var radius = BodyRadius * body.Length() / Height;
        return Math.Clamp(((here - (low + body * share)).Length() - radius) / Math.Max(radius * 0.3f, 1f), 0f, 1f);
    }
}
