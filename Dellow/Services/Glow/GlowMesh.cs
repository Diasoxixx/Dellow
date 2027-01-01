namespace Dellow.Services.Glow;

public readonly record struct GlowVertex(Vector2 Position, Vector4 Color);

/// <summary>
/// Triangles on the screen with a color for each corner. Everything ends in see-through corners, which looks soft and like light.
/// Knows nothing about the game.
/// </summary>
public sealed class GlowMesh
{
    private const float SmallDiscRadius = 9f;
    private static readonly Vector2[] Disc = CreateDisc(14);
    private static readonly Vector2[] SmallDisc = CreateDisc(8);
    private const float EdgePixels = 1.4f;

    public List<GlowVertex> Vertices { get; } = [];
    public List<int> Indices { get; } = [];

    public void Clear()
    {
        Vertices.Clear();
        Indices.Clear();
    }

    private int Add(Vector2 position, Vector4 color)
    {
        Vertices.Add(new GlowVertex(position, color));
        return Vertices.Count - 1;
    }

    private void AddTriangle(int a, int b, int c)
    {
        Indices.Add(a);
        Indices.Add(b);
        Indices.Add(c);
    }

    private static Vector4 Fade(Vector4 color, float strength)
        => color with { W = color.W * strength };

    /// <summary> A spot of light that gets weaker to the outside. </summary>
    public void AddLight(Vector2 center, float radius, Vector4 color)
    {
        if (color.W <= 0.004f || radius <= 0.3f)
            return;

        var disc = radius < SmallDiscRadius ? SmallDisc : Disc;
        // A little brighter in the middle than a straight line to the edge, which would look like a cone.
        var middle = Add(center, color);
        var inner = Vertices.Count;
        var (half, none) = (Fade(color, 0.42f), Fade(color, 0f));
        foreach (var direction in disc)
            Add(center + direction * radius * 0.45f, half);
        foreach (var direction in disc)
            Add(center + direction * radius, none);
        for (var i = 0; i < disc.Length; ++i)
        {
            var next = (i + 1) % disc.Length;
            AddTriangle(middle, inner + i, inner + next);
            AddQuad(inner + i, inner + next, inner + disc.Length + next, inner + disc.Length + i);
        }
    }

    private static Vector2[] CreateDisc(int corners)
        => Enumerable.Range(0, corners).Select(i => MathF.SinCos(i * MathF.Tau / corners)).Select(turn => new Vector2(turn.Cos, turn.Sin)).ToArray();

    private void AddQuad(int a, int b, int c, int d)
    {
        AddTriangle(a, b, c);
        AddTriangle(a, c, d);
    }

    /// <summary> A surface with its own color in each corner. Points that are behind the camera are null. </summary>
    public void AddSurface((Vector2? Point, Vector4 Color) a, (Vector2? Point, Vector4 Color) b, (Vector2? Point, Vector4 Color) c,
        (Vector2? Point, Vector4 Color) d)
    {
        if (a.Point is not { } first || b.Point is not { } second || c.Point is not { } third || d.Point is not { } fourth)
            return;

        AddQuad(Add(first, a.Color), Add(second, b.Color), Add(third, c.Color), Add(fourth, d.Color));
    }

    /// <summary> Fills an outline that can be seen completely from its center, and makes its edge smooth. </summary>
    public void AddShape(Vector2? middle, ReadOnlySpan<Vector2?> outline, Vector4 inside, Vector4 edge)
    {
        if (middle is not { } center || inside.W <= 0.004f && edge.W <= 0.004f)
            return;

        foreach (var point in outline)
            if (point == null)
                return;

        var start = Add(center, inside);
        for (var i = 0; i < outline.Length; ++i)
        {
            var point = outline[i]!.Value;
            var way = point - center;
            var length = way.Length();
            Add(point, edge);
            Add(length < 0.01f ? point : point + way / length * EdgePixels, Fade(edge, 0f));
        }

        for (var i = 0; i < outline.Length; ++i)
        {
            var (here, next) = (start + 1 + i * 2, start + 1 + (i + 1) % outline.Length * 2);
            AddTriangle(start, here, next);
            AddQuad(here, next, next + 1, here + 1);
        }
    }

    /// <summary> A line that is bright in the middle. Each point has its own width to one side, and its own color. </summary>
    public void AddLine(ReadOnlySpan<(Vector2? Point, float Width, Vector4 Color)> points, bool isClosed = false)
    {
        var count = points.Length;
        var last = -1;
        for (var i = 0; i < (isClosed ? count + 1 : count); ++i)
        {
            var index = i % count;
            if (points[index].Point is not { } here)
            {
                last = -1;
                continue;
            }

            var before = points[isClosed ? (index + count - 1) % count : Math.Max(index - 1, 0)].Point ?? here;
            var after = points[isClosed ? (index + 1) % count : Math.Min(index + 1, count - 1)].Point ?? here;
            var way = after - before;
            var length = way.Length();
            var side = length < 0.001f ? Vector2.Zero : new Vector2(-way.Y, way.X) / length * Math.Max(points[index].Width, 0.8f);
            var color = points[index].Color;
            var first = Add(here + side, Fade(color, 0f));
            Add(here, color);
            Add(here - side, Fade(color, 0f));
            if (last >= 0)
            {
                AddQuad(last, last + 1, first + 1, first);
                AddQuad(last + 1, last + 2, first + 2, first + 1);
            }

            last = first;
        }
    }
}
