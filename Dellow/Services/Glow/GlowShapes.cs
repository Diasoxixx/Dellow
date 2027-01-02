namespace Dellow.Services.Glow;

/// <param name="outline"> Can be seen completely from its center. </param>
internal sealed class GlowShape(Vector2[] outline)
{
    public Vector2[] Outline { get; } = outline;
    public Vector2 Center { get; } = outline.Aggregate(Vector2.Zero, (sum, point) => sum + point) / outline.Length;
}

/// <summary> A flat place in the world that shapes are drawn on. </summary>
internal readonly record struct GlowPlane(Vector3 Center, Vector3 Side, Vector3 Up)
{
    public Vector3 At(Vector2 point)
        => Center + Side * point.X + Up * point.Y;
}

/// <summary> Outlines around zero that are about one unit large. Up is positive. </summary>
internal static class GlowShapes
{
    public static readonly GlowShape Heart = Create(28, t => new Vector2(16f * MathF.Pow(MathF.Sin(t), 3f),
        13f * MathF.Cos(t) - 5f * MathF.Cos(2f * t) - 2f * MathF.Cos(3f * t) - MathF.Cos(4f * t) + 2f) / 17f);

    public static readonly GlowShape Sparkle = Create(8, (i, t) => Turn(i % 2 == 0 ? 1f : 0.2f, t));

    /// <summary> The pad in the middle, wider at the bottom. </summary>
    public static readonly GlowShape Pad = Create(20, t => new Vector2(0.56f * MathF.Sin(t) * (1f - 0.22f * MathF.Cos(t)), 0.44f * MathF.Cos(t) - 0.34f));

    public static readonly GlowShape[] Toes = Array.ConvertAll(
        new[] { (-0.72f, 0.1f, 0.35f), (-0.28f, 0.6f, 0.12f), (0.28f, 0.6f, -0.12f), (0.72f, 0.1f, -0.35f) },
        toe =>
        {
            var center = new Vector2(toe.Item1, toe.Item2);
            return Create(12, t => center + Vector2.Transform(new Vector2(0.2f * MathF.Sin(t), 0.28f * MathF.Cos(t)),
                Matrix3x2.CreateRotation(toe.Item3)));
        });

    /// <summary> The right half of a butterfly, with the body at the left. </summary>
    public static readonly GlowShape UpperWing = CreateWing(0.72f, 1f, 0.36f);
    public static readonly GlowShape LowerWing = CreateWing(-0.75f, 0.68f, 0.28f);

    private static GlowShape CreateWing(float angle, float length, float width)
        => Create(18, t =>
        {
            var along = (1f - MathF.Cos(t)) / 2f;
            return Vector2.Transform(new Vector2(along * length, MathF.Sin(t) * width * MathF.Pow(along, 0.6f)), Matrix3x2.CreateRotation(angle));
        });

    private static Vector2 Turn(float length, float angle)
        => new(MathF.Sin(angle) * length, MathF.Cos(angle) * length);

    private static GlowShape Create(int count, Func<float, Vector2> get)
        => Create(count, (_, angle) => get(angle));

    private static GlowShape Create(int count, Func<int, float, Vector2> get)
        => new(Enumerable.Range(0, count).Select(i => get(i, i * MathF.Tau / count)).ToArray());
}
