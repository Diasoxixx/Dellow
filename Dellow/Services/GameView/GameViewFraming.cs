namespace Dellow.Services.GameView;

/// <summary> A part of the view. Goes from -1 to 1 in both directions, with 1 at the right and at the top. </summary>
internal readonly record struct GameViewArea(Vector2 Minimum, Vector2 Maximum)
{
    public static readonly GameViewArea Whole = new(-Vector2.One, Vector2.One);

    public Vector2 Size => Maximum - Minimum;

    public bool Contains(GameViewArea other)
        => Vector2.Min(Minimum, other.Minimum) == Minimum && Vector2.Max(Maximum, other.Maximum) == Maximum;

    public GameViewArea Grow(Vector2 margin)
        => new(Vector2.Max(Minimum - margin, -Vector2.One), Vector2.Min(Maximum + margin, Vector2.One));
}

/// <summary> How the camera of the game is turned to see only a part of the view, and how to get from the view to its picture. </summary>
/// <remarks>
/// It stays where it is, so what it sees is the same, only on another part of the picture. Directions are to the right, up and
/// forward from the camera of the view.
/// </remarks>
internal readonly record struct GameViewLens(Vector3 Right, Vector3 Up, Vector3 Forward, Vector2 Slope, Vector2 ViewSlope)
{
    /// <param name="fieldOfView"> Of the whole view from top to bottom, in radians. </param>
    /// <param name="aspectRatio"> Width by height of the whole view. </param>
    public static GameViewLens Create(GameViewArea area, float fieldOfView, float aspectRatio)
    {
        var height = MathF.Tan(fieldOfView / 2f);
        var viewSlope = new Vector2(height * aspectRatio, height);
        if (area == GameViewArea.Whole)
            return new GameViewLens(Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, viewSlope, viewSlope);

        var center = (area.Minimum + area.Maximum) / 2f * viewSlope;
        var forward = Vector3.Normalize(new Vector3(center, 1f));
        var up = Vector3.Normalize(Vector3.UnitY - forward * forward.Y);
        var right = Vector3.Cross(up, forward);
        var slope = Vector2.Zero;
        foreach (var corner in new[]
                 {
                     area.Minimum, area.Maximum, new Vector2(area.Minimum.X, area.Maximum.Y),
                     new Vector2(area.Maximum.X, area.Minimum.Y)
                 })
        {
            var direction = new Vector3(corner * viewSlope, 1f);
            slope = Vector2.Max(slope,
                Vector2.Abs(new Vector2(Vector3.Dot(direction, right), Vector3.Dot(direction, up)) / Vector3.Dot(direction, forward)));
        }

        return new GameViewLens(right, up, forward, slope, viewSlope);
    }

    public float FieldOfView => 2f * MathF.Atan(Slope.Y);

    public float AspectRatio => Slope.X / Slope.Y;

    /// <summary>
    /// Rows that turn a point of the view into one of the picture, both from -1 to 1, after dividing by the last one.
    /// </summary>
    public (Vector3 X, Vector3 Y, Vector3 W) GetRows()
    {
        var scale = new Vector3(ViewSlope, 1f);
        return (Right * scale / Slope.X, Up * scale / Slope.Y, Forward * scale);
    }

    /// <summary> Where a point of the picture is in the view. </summary>
    public Vector2 ToView(Vector2 point)
    {
        var direction = Right * (point.X * Slope.X) + Up * (point.Y * Slope.Y) + Forward;
        return new Vector2(direction.X, direction.Y) / direction.Z / ViewSlope;
    }
}

/// <summary>
/// The picture of the game always has the same size, however much of it is empty. This finds the part of the view that the
/// character fills, so that all of the picture can be used for it. Only for the main thread.
/// </summary>
internal sealed class GameViewFraming
{
    // The picture can still be one of the old part for this many frames. There must be no other change until then.
    private const int FramesUntilDrawn = 6;
    private const int FramesUntilFirstSmaller = 15;
    // A character that turns or dances fills more and less of the view all the time.
    private const int FramesUntilSmaller = 90;
    private const float MinimumGain = 0.8f;
    // It has to be possible to tell the pictures of two parts from each other.
    private const float MinimumDifference = 0.03f;
    // Hair and clothes move, and it takes a few frames to see that.
    private static readonly Vector2 Margin = new(0.1f, 0.05f);
    private const float MarginLeft = 0.015f;
    private const float Growth = 0.2f;

    private (Vector3 Target, float Distance, float FieldOfView, float AspectRatio) _view;
    // Everything that was filled since the last change, or null if nothing is known.
    private GameViewArea? _filled;
    private int _framesSinceChange;
    private int _framesSmaller;
    private bool _wasSmaller;

    public GameViewLens Lens { get; private set; } = GameViewLens.Create(GameViewArea.Whole, 1f, 1f);

    /// <summary> The one before, which the picture can still be drawn with while <see cref="IsChanging"/>. </summary>
    public GameViewLens LastLens { get; private set; } = GameViewLens.Create(GameViewArea.Whole, 1f, 1f);

    public GameViewArea Area { get; private set; } = GameViewArea.Whole;

    /// <summary> Whether the picture of the game can still be one of before the last change. </summary>
    public bool IsChanging => _framesSinceChange < FramesUntilDrawn;

    /// <summary> Has to be called once in every frame, before the camera of the game is set. </summary>
    public void SetView(GameViewCamera camera, Vector2 size)
    {
        ++_framesSinceChange;
        var view = (camera.Target, camera.Distance, camera.FieldOfView,
            size.X >= 1f && size.Y >= 1f ? Math.Clamp(size.X / size.Y, 0.1f, 10f) : 1f);
        if (view == _view)
        {
            // Everything has to be seen first after such a change, but there was one just before.
            if (_filled == null && Area != GameViewArea.Whole)
                Change(GameViewArea.Whole);
            return;
        }

        var last = _view;
        _view = view;
        (_framesSmaller, _wasSmaller) = (0, false);
        if ((last.Target, last.FieldOfView, last.AspectRatio) != (view.Target, view.FieldOfView, view.Item4) || last.Distance <= 0f
            || _filled is not { } filled)
        {
            // The character is somewhere else now. Turning it is no reason, since it stays in the middle.
            _filled = null;
            if (last.AspectRatio != view.Item4 || last.FieldOfView != view.FieldOfView)
                (Lens, LastLens) = (CreateLens(Area), LastLens with { ViewSlope = CreateLens(Area).ViewSlope });
            if (Area != GameViewArea.Whole)
                Change(GameViewArea.Whole);
            return;
        }

        // Closer by means larger. The rest of the view does not have to change for that.
        var scale = last.Distance / view.Distance;
        var needed = new GameViewArea(Scale(filled.Minimum), Scale(filled.Maximum));
        _filled = needed;
        if (!Area.Contains(needed.Grow(Vector2.Zero)))
            Change(Join(Area, needed.Grow(new Vector2(Growth))));
        return;

        // More can come into view at the sides.
        Vector2 Scale(Vector2 point)
            => new(MathF.Abs(point.X) >= 1f ? MathF.Sign(point.X) : Math.Clamp(point.X * scale, -1f, 1f),
                MathF.Abs(point.Y) >= 1f ? MathF.Sign(point.Y) : Math.Clamp(point.Y * scale, -1f, 1f));
    }

    /// <summary> Shows everything again, for example for another character. </summary>
    public void Reset()
    {
        _filled = null;
        (_framesSmaller, _wasSmaller) = (0, false);
        if (Area != GameViewArea.Whole)
            Change(GameViewArea.Whole);
    }

    /// <param name="filled"> The part of the picture that has something in it, or null if it is empty. </param>
    /// <param name="lens"> What the picture was drawn with. </param>
    public void Measure(GameViewArea? filled, GameViewLens lens)
    {
        if (lens != Lens || IsChanging)
            return;
        if (filled is not { } picture)
        {
            Reset();
            return;
        }

        var corners = new[]
        {
            picture.Minimum, picture.Maximum, new Vector2(picture.Minimum.X, picture.Maximum.Y),
            new Vector2(picture.Maximum.X, picture.Minimum.Y)
        }.Select(lens.ToView).ToArray();
        var needed = new GameViewArea(corners.Aggregate(Vector2.Min), corners.Aggregate(Vector2.Max)).Grow(Vector2.Zero);
        // More than this cannot be seen from here, so there is some room for the rest.
        var grown = new GameViewArea(
            new Vector2(IsClose(Area.Minimum.X, needed.Minimum.X) ? Area.Minimum.X - Growth : Area.Minimum.X,
                IsClose(Area.Minimum.Y, needed.Minimum.Y) ? Area.Minimum.Y - Growth : Area.Minimum.Y),
            new Vector2(IsClose(Area.Maximum.X, needed.Maximum.X) ? Area.Maximum.X + Growth : Area.Maximum.X,
                IsClose(Area.Maximum.Y, needed.Maximum.Y) ? Area.Maximum.Y + Growth : Area.Maximum.Y)).Grow(Vector2.Zero);
        if (grown != Area)
        {
            _filled = _filled is { } before ? Join(before, needed) : needed;
            (_framesSmaller, _wasSmaller) = (0, true);
            Change(grown);
            return;
        }

        var all = _filled is { } known && _framesSmaller > 0 ? Join(known, needed) : needed;
        _filled = all;
        if (++_framesSmaller < (_wasSmaller ? FramesUntilSmaller : FramesUntilFirstSmaller))
            return;

        _framesSmaller = 0;
        var wanted = all.Grow(Margin);
        if (wanted.Size.X > Area.Size.X * MinimumGain && wanted.Size.Y > Area.Size.Y * MinimumGain)
            return;
        _wasSmaller = true;
        Change(wanted);
    }

    /// <summary> Whether nearly nothing is left between the character and a side, unless that is a side of the view. </summary>
    private static bool IsClose(float side, float filled)
        => MathF.Abs(side) < 1f && (side < 0f ? filled <= side + MarginLeft : filled >= side - MarginLeft);

    private static GameViewArea Join(GameViewArea first, GameViewArea second)
        => new(Vector2.Min(first.Minimum, second.Minimum), Vector2.Max(first.Maximum, second.Maximum));

    private GameViewLens CreateLens(GameViewArea area)
        => GameViewLens.Create(area, _view.FieldOfView, _view.AspectRatio);

    private void Change(GameViewArea area)
    {
        // Only two different pictures can be told from each other. What is missing now comes with the next one.
        if (IsChanging || area == Area)
            return;

        var lens = CreateLens(area);
        if (IsAlike(lens))
        {
            area = area.Grow(new Vector2(MinimumDifference * 2f));
            lens = CreateLens(area);
            if (IsAlike(lens))
                return;
        }

        (Area, LastLens, Lens) = (area, Lens, lens);
        _framesSinceChange = 0;
    }

    private bool IsAlike(GameViewLens lens)
        => Vector2.Abs(lens.Slope / Lens.Slope - Vector2.One) is var difference
           && MathF.Max(difference.X, difference.Y) < MinimumDifference;
}
