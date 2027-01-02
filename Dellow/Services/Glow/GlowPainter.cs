namespace Dellow.Services.Glow;

/// <summary> Draws the styles around one person. The same time always gives the same picture. </summary>
public sealed class GlowPainter
{
    private const int CircleCorners = 64;
    // Turns things that come one after another as far apart as possible.
    private const float GoldenAngle = 2.39996f;

    private const float ArrowLength = 0.56f;
    private const float SmallestArrow = 34f;

    private readonly GlowMesh _mesh;
    private readonly GlowView _view;
    private readonly float _time;
    private readonly float _strength;
    private readonly float _arrow;
    private readonly float _density;
    private readonly Vector3 _main;
    private readonly Vector3 _second;

    private GlowPainter(GlowMesh mesh, GlowView view, GlowStyle style, Vector3? color, float time, float strength, float arrow, float density)
    {
        (_mesh, _view, _time, _strength, _arrow, _density) = (mesh, view, time, strength, arrow, density);
        (_main, _second) = color is { } own ? (own, Vector3.Lerp(own, Vector3.One, 0.55f)) : GetColors(style);
    }

    public static (Vector3 Main, Vector3 Second) GetColors(GlowStyle style)
        => style switch
        {
            GlowStyle.Paws => (new Vector3(1f, 0.62f, 0.4f), new Vector3(1f, 0.88f, 0.74f)),
            GlowStyle.Butterflies => (new Vector3(0.36f, 0.72f, 1f), new Vector3(0.8f, 0.7f, 1f)),
            GlowStyle.MagicCircle => (new Vector3(1f, 0.72f, 0.24f), new Vector3(1f, 0.93f, 0.68f)),
            GlowStyle.Spirals => (new Vector3(0.62f, 0.34f, 1f), new Vector3(0.3f, 0.92f, 1f)),
            _ => (new Vector3(1f, 0.36f, 0.62f), new Vector3(1f, 0.76f, 0.87f))
        };

    /// <param name="time"> In seconds. </param>
    /// <param name="strength"> From 0 to 1, for appearing and disappearing. </param>
    /// <param name="arrow"> From 0 to 1, how much of the arrow above the head is there. </param>
    /// <param name="density"> How many small things fly around, compared with the usual number. </param>
    /// <param name="isArrowOnly"> Whether to leave out everything but the arrow. </param>
    public static void Paint(GlowMesh mesh, GlowView view, GlowStyle style, Vector3? color, float time, float strength, float arrow = 0f,
        float density = 1f, bool isArrowOnly = false)
    {
        if (strength <= 0f)
            return;

        var painter = new GlowPainter(mesh, view, style, color, time, strength, arrow, density);
        if (isArrowOnly)
        {
            if (arrow > 0f)
                painter.PaintArrow(null);
            return;
        }

        switch (style)
        {
            case GlowStyle.Paws:
                painter.PaintPaws();
                break;
            case GlowStyle.Butterflies:
                painter.PaintButterflies();
                break;
            case GlowStyle.MagicCircle:
                painter.PaintMagicCircle();
                break;
            case GlowStyle.Spirals:
                painter.PaintSpirals();
                break;
            default:
                painter.PaintHearts();
                break;
        }

        if (arrow > 0f)
            painter.PaintArrow(style);
    }

    private void PaintHearts()
    {
        PaintCircle(0.78f, 0.02f, 0.035f, Color(_main, 0.75f));
        PaintGroundLight(0.95f, 0.16f);
        for (var i = 0; i < 10; ++i)
        {
            var angle = i * MathF.Tau / 10f + _time * 0.5f;
            var size = 0.085f * (1f + 0.18f * MathF.Sin(_time * 4f + i * MathF.PI));
            PaintGroundShape(GlowShapes.Heart, angle, 0.78f, size, i % 2 == 0 ? _main : _second, 0.95f);
        }

        for (var i = 0; i < Count(16); ++i)
        {
            var progress = Fraction(_time * 0.24f + i * 0.7549f);
            var angle = i * GoldenAngle + _time * 0.45f;
            var place = _view.Around(angle, 0.55f + 0.1f * MathF.Sin(_time * 1.6f + i), progress * (_view.Height + 0.35f));
            PaintStanding(GlowShapes.Heart, place, 0.045f + 0.035f * (i % 3) / 2f, MathF.Sin(_time * 2f + i) * 0.3f, i % 3 == 0 ? _second : _main,
                FadeInOut(progress));
        }

        // Two quick beats and a pause.
        var beat = Fraction(_time * 0.9f);
        var pulse = MathF.Exp(-60f * MathF.Pow(beat - 0.12f, 2f)) + 0.7f * MathF.Exp(-60f * MathF.Pow(beat - 0.38f, 2f));
        PaintStanding(GlowShapes.Heart, AboveHead(), 0.15f * (1f + 0.22f * pulse), 0f, _main, 1f);
    }

    private void PaintPaws()
    {
        PaintGroundLight(0.95f, 0.16f);
        const int count = 16;
        var walked = Fraction(_time * 0.22f) * count;
        for (var i = 0; i < count; ++i)
        {
            // How long ago this one was made, from 0 to 1.
            var age = Fraction((walked - i) / count);
            var alpha = MathF.Min(age * count * 2f, 1f) * MathF.Pow(1f - age, 0.8f);
            var distance = 0.82f + (i % 2 == 0 ? 0.085f : -0.085f);
            PaintPaw(GetGround(i * MathF.Tau / count, distance, 0.095f, isAlong: true), i % 2 == 0 ? _main : _second, alpha);
        }

        for (var i = 0; i < Count(9); ++i)
        {
            var progress = Fraction(_time * 0.2f + i * 0.7549f);
            var place = _view.Around(i * GoldenAngle - _time * 0.3f, 0.58f, progress * (_view.Height + 0.2f));
            PaintStandingPaw(place, 0.06f, MathF.Sin(_time * 2.4f + i) * 0.35f, i % 2 == 0 ? _main : _second, FadeInOut(progress));
        }

        PaintSparkles(8, 0.6f);
        // Waves like a lucky cat.
        var wave = MathF.Sin(_time * 5f) * 0.32f * MathF.Max(0f, MathF.Sin(_time * 1.3f));
        PaintStandingPaw(AboveHead(), 0.14f, wave, _main, 1f);
    }

    private void PaintButterflies()
    {
        PaintCircle(0.8f, 0.02f, 0.03f, Color(_second, 0.55f));
        PaintGroundLight(1f, 0.18f);
        for (var i = 0; i < Count(7); ++i)
        {
            var color = i % 2 == 0 ? _main : _second;
            // The trail is where it was a moment ago.
            for (var k = 1; k <= 7; ++k)
            {
                var before = GetButterflyPlace(i, _time - k * 0.09f);
                PaintSpot(before, 0.045f * (1f - k / 9f), color, 0.55f * (1f - k / 8f));
            }

            var place = GetButterflyPlace(i, _time);
            var forward = Vector3.Normalize(GetButterflyPlace(i, _time + 0.05f) - place);
            PaintButterfly(place, forward, 0.14f + 0.03f * (i % 3), MathF.Sin(_time * 13f + i * 1.7f), color);
        }

        PaintSparkles(12, 0.7f);
    }

    private Vector3 GetButterflyPlace(int index, float time)
    {
        var direction = index % 2 == 0 ? 1f : -1f;
        // More than the usual number share the same heights.
        var level = index % 7;
        var height = _view.Height * (0.2f + 0.14f * level) + 0.14f * MathF.Sin(time * 1.7f + index * 2f);
        return _view.Around(index * GoldenAngle + direction * time * (0.75f + 0.06f * level), 0.66f + 0.12f * MathF.Sin(time * 1.1f + index), height);
    }

    private void PaintButterfly(Vector3 place, Vector3 forward, float size, float flap, Vector3 color, float alpha = 1f)
    {
        alpha *= _view.GetVisibility(place);
        var side = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, forward));
        // Leans back a little, so that the wings are seen from the side of the camera as well.
        var front = Vector3.Normalize(forward + Vector3.UnitY * 0.9f);
        var up = Vector3.Cross(front, side);
        PaintSpot(place, size * 1.5f, color, 0.35f * alpha);
        var (sin, cos) = MathF.SinCos(0.35f + 0.75f * flap);
        var (inside, edge) = (Color(Vector3.Lerp(color, Vector3.One, 0.65f), 0.95f * alpha), Color(color, 0.9f * alpha));
        for (var sign = -1f; sign <= 1f; sign += 2f)
        {
            var plane = new GlowPlane(place, (side * (sign * cos) + up * sin) * size, front * size);
            PaintShape(GlowShapes.LowerWing, plane, inside, edge);
            PaintShape(GlowShapes.UpperWing, plane, inside, edge);
        }

        Span<(Vector2?, float, Vector4)> body =
        [
            (_view.Project(place - front * size * 0.45f), 1.6f, Color(Vector3.One, 0.9f * alpha)),
            (_view.Project(place + front * size * 0.45f), 1.6f, Color(Vector3.One, 0.9f * alpha))
        ];
        _mesh.AddLine(body);
    }

    private void PaintMagicCircle()
    {
        PaintGroundLight(1.25f, 0.22f);
        PaintCircle(1.12f, 0.02f, 0.035f, Color(_main, 1f));
        PaintCircle(0.9f, 0.02f, 0.022f, Color(_second, 0.9f));
        PaintCircle(0.45f, 0.02f, 0.02f, Color(_second, 0.75f));
        PaintStar(6, 2, 0.9f, _time * 0.35f, _main);
        // Signs between the two circles.
        for (var i = 0; i < 18; ++i)
        {
            PaintSign(i, GetGround(i * MathF.Tau / 18f - _time * 0.28f, 1.01f, 0.07f));
        }

        PaintWall(1.12f, 0.75f + 0.12f * MathF.Sin(_time * 2f));
        for (var i = 0; i < Count(22); ++i)
        {
            var progress = Fraction(_time * (0.3f + 0.05f * (i % 4)) + i * 0.7549f);
            var place = _view.Around(i * GoldenAngle, 0.6f + 0.45f * Fraction(i * 0.37f), progress * (_view.Height + 0.3f));
            var alpha = FadeInOut(progress) * _view.GetVisibility(place);
            Span<(Vector2?, float, Vector4)> streak =
            [
                (_view.Project(place - Vector3.UnitY * 0.14f), 1f, Color(_main, 0f)),
                (_view.Project(place), _view.GetScale(place) * 0.014f, Color(_second, alpha))
            ];
            _mesh.AddLine(streak);
            PaintSpot(place, 0.05f, _second, FadeInOut(progress));
        }

        PaintCrystal(AboveHead(), 0.17f);
    }

    /// <summary> Three strokes at most, different for each number. They look like writing, but are none. </summary>
    private void PaintSign(int number, GlowPlane plane)
    {
        ReadOnlySpan<Vector2> corners = [new(-0.5f, 0.9f), new(0.5f, 0.9f), new(0.5f, -0.9f), new(-0.5f, -0.9f), new(0f, 0f)];
        ReadOnlySpan<int> strokes = (number % 6) switch
        {
            0 => [0, 2, 2, 1, 0, 3],
            1 => [0, 4, 1, 4, 4, 3],
            2 => [0, 1, 1, 3, 3, 2],
            3 => [3, 0, 0, 4, 4, 2],
            4 => [0, 3, 3, 1, 4, 2],
            _ => [1, 0, 0, 2, 2, 3]
        };
        for (var i = 0; i < strokes.Length; i += 2)
            PaintEdge(plane.At(corners[strokes[i]]), plane.At(corners[strokes[i + 1]]), 0.016f, Color(_second, 0.95f));
    }

    /// <summary> Lines from each corner to one further on, like a hexagram. </summary>
    private void PaintStar(int corners, int step, float radius, float turn, Vector3 color)
    {
        for (var i = 0; i < corners; ++i)
        {
            var from = _view.Around(turn + i * MathF.Tau / corners, radius, 0.02f);
            var to = _view.Around(turn + (i + step) * MathF.Tau / corners, radius, 0.02f);
            PaintEdge(from, to, 0.022f, Color(color, 0.9f));
        }
    }

    /// <summary> Light that rises from a circle and gets weaker. </summary>
    private void PaintWall(float radius, float height)
    {
        const int parts = 40;
        for (var i = 0; i < parts; ++i)
        {
            var (from, to) = (i * MathF.Tau / parts, (i + 1) * MathF.Tau / parts);
            _mesh.AddSurface(Corner(from, 0.02f, 0.3f), Corner(to, 0.02f, 0.3f), Corner(to, height, 0f), Corner(from, height, 0f));
        }

        return;

        (Vector2?, Vector4) Corner(float angle, float up, float alpha)
        {
            var place = _view.Around(angle, radius, up);
            var shimmer = 0.7f + 0.3f * MathF.Sin(angle * 5f + _time * 3f);
            return (_view.Project(place), Color(_main, alpha * shimmer * _view.GetVisibility(place)));
        }
    }

    /// <summary> Eight sides, each as bright as it faces to one direction. </summary>
    private void PaintCrystal(Vector3 center, float size)
    {
        PaintSpot(center, size * 2f, _main, 0.5f);
        Span<Vector3> middle = stackalloc Vector3[4];
        for (var i = 0; i < 4; ++i)
        {
            var (sin, cos) = MathF.SinCos(_time * 1.6f + i * MathF.PI / 2f);
            middle[i] = center + new Vector3(cos, 0f, sin) * size * 0.6f;
        }

        var (top, bottom) = (center + Vector3.UnitY * size, center - Vector3.UnitY * size);
        for (var i = 0; i < 4; ++i)
        {
            var (a, b) = (middle[i], middle[(i + 1) % 4]);
            for (var end = 0; end < 2; ++end)
            {
                var tip = end == 0 ? bottom : top;
                var light = MathF.Abs(Vector3.Normalize(Vector3.Cross(a - tip, b - tip)).X);
                var color = Color(Vector3.Lerp(_main, Vector3.One, 0.2f + 0.6f * light), 0.55f);
                _mesh.AddSurface((_view.Project(a), color), (_view.Project(b), color), (_view.Project(tip), color), (_view.Project(tip), color));
                PaintEdge(a, tip, 0.008f, Color(Vector3.One, 0.8f), true);
            }

            PaintEdge(a, b, 0.008f, Color(Vector3.One, 0.8f), true);
        }
    }

    private void PaintSpirals()
    {
        PaintGroundLight(1.1f, 0.25f);
        for (var i = 0; i < 3; ++i)
        {
            var progress = Fraction(_time * 0.45f + i / 3f);
            PaintCircle(0.3f + 0.95f * progress, 0.02f, 0.045f, Color(i % 2 == 0 ? _main : _second, MathF.Sin(progress * MathF.PI)));
        }

        const int count = 46;
        Span<(Vector2?, float, Vector4)> line = stackalloc (Vector2?, float, Vector4)[count];
        for (var ribbon = 0; ribbon < 3; ++ribbon)
        {
            var color = ribbon % 2 == 0 ? _main : _second;
            var head = Fraction(_time * 0.32f + ribbon / 3f) * 1.6f;
            // Once as light around it, and once as the bright line itself.
            for (var layer = 0; layer < 2; ++layer)
            {
                var (width, alpha, white) = layer == 0 ? (0.14f, 0.45f, 0f) : (0.04f, 1f, 0.55f);
                for (var i = 0; i < count; ++i)
                {
                    var tail = i / (count - 1f);
                    var share = head - tail * 0.6f;
                    var place = _view.Around(share * 9.5f + ribbon * MathF.Tau / 3f, 0.62f - 0.14f * share, share * (_view.Height + 0.25f));
                    var shown = share is < 0f or > 1f ? 0f : Math.Min(1f, Math.Min(share, 1f - share) * 12f);
                    line[i] = (_view.Project(place), _view.GetScale(place) * width * (1f - 0.8f * tail),
                        Color(Vector3.Lerp(color, Vector3.One, white), alpha * shown * (1f - tail) * _view.GetVisibility(place)));
                }

                _mesh.AddLine(line);
            }
        }

        PaintSparkles(14, 0.75f);
    }

    /// <summary> Small stars that light up and go out again. </summary>
    private void PaintSparkles(int count, float distance)
    {
        for (var i = 0; i < Count(count); ++i)
        {
            var life = _time * 0.7f + i * 0.7549f;
            var progress = Fraction(life);
            // Somewhere else each time.
            var seed = i * 7.3f + MathF.Floor(life) * 3.1f;
            var place = _view.Around(seed * GoldenAngle, distance * (0.75f + 0.5f * Fraction(seed * 0.37f)), _view.Height * 1.05f * Fraction(seed * 0.71f));
            PaintStanding(GlowShapes.Sparkle, place, 0.085f * MathF.Sin(progress * MathF.PI), 0f, Vector3.Lerp(_second, Vector3.One, 0.5f),
                MathF.Sin(progress * MathF.PI));
        }
    }

    /// <summary> Where the sign of a style is. The arrow comes in between and lifts it up. </summary>
    private Vector3 AboveHead()
        => _view.Feet + Vector3.UnitY * (_view.Height + 0.42f + 0.04f * MathF.Sin(_time * 2.2f)
                                         + _arrow * (ArrowLength * GetArrowSize() + 0.12f + GetArrowJump()));

    private float GetArrowJump()
        => 0.13f * MathF.Abs(MathF.Sin(_time * 3.2f));

    /// <summary> Larger for someone far away, so that the arrow is found there, too. </summary>
    private float GetArrowSize()
    {
        var pixels = _view.GetScale(_view.Feet + Vector3.UnitY * _view.Height) * ArrowLength;
        return pixels < 0.1f ? 1f : Math.Clamp(SmallestArrow / pixels, 1f, 5f);
    }

    /// <summary> Points at the person from above, like the one of the game for a target. Turns around itself and jumps. </summary>
    /// <param name="style"> Adds what belongs to the style, or null for only the arrow. </param>
    private void PaintArrow(GlowStyle? style)
    {
        var size = GetArrowSize() * (0.6f + 0.4f * _arrow);
        var tip = _view.Feet + Vector3.UnitY * (_view.Height + 0.28f + GetArrowJump());
        var middle = tip + Vector3.UnitY * ArrowLength * 0.55f * size;
        PaintSpot(middle, 0.5f * size, _main, 0.55f * _arrow);

        // From the tip to the top: how high and how wide.
        ReadOnlySpan<Vector2> rings = [new(0f, 0f), new(0.3f, 0.19f), new(0.33f, 0.075f), new(ArrowLength, 0.055f), new(ArrowLength, 0f)];
        for (var ring = 0; ring + 1 < rings.Length; ++ring)
            for (var side = 0; side < 4; ++side)
            {
                var (a, b) = (Corner(rings[ring], side), Corner(rings[ring], side + 1));
                var (c, d) = (Corner(rings[ring + 1], side + 1), Corner(rings[ring + 1], side));
                var center = (a + b + c + d) / 4f;
                var outside = Vector3.Cross(c - a, d - b);
                if (outside.LengthSquared() < 1e-12f)
                    continue;

                outside = Vector3.Normalize(outside);
                if (Vector3.Dot(outside, center - tip - Vector3.UnitY * rings[ring].X * size) + outside.Y * (ring is 1 or 3 ? 1f : 0f) < 0f)
                    outside = -outside;
                // The other sides are behind these.
                if (Vector3.Dot(outside, _view.Camera - center) <= 0f)
                    continue;

                var light = 0.5f + 0.5f * Vector3.Dot(outside, Vector3.Normalize(new Vector3(0.5f, 0.6f, -0.6f)));
                var color = Vector3.Lerp(_main * 0.85f, Vector3.Lerp(_main, _second, 0.75f), light);
                var (low, high) = (Color(color, 0.95f * _arrow), Color(Vector3.Lerp(color, _second, 0.35f), 0.95f * _arrow));
                _mesh.AddSurface((_view.Project(a), low), (_view.Project(b), low), (_view.Project(c), high), (_view.Project(d), high));
                var edge = Color(Vector3.Lerp(_second, Vector3.One, 0.6f), 0.9f * _arrow);
                PaintEdge(a, d, 0.008f * size, edge, true);
                PaintEdge(b, c, 0.008f * size, edge, true);
                PaintEdge(d, c, 0.008f * size, edge, true);
            }

        var top = tip + Vector3.UnitY * (ArrowLength * size + 0.02f);
        switch (style)
        {
            // These two have no sign above the head.
            case GlowStyle.Butterflies:
                var (sin, cos) = MathF.SinCos(_time * 0.8f);
                PaintButterfly(top + Vector3.UnitY * 0.07f, new Vector3(cos, 0f, sin), 0.2f * size, MathF.Sin(_time * 7f), _second, _arrow);
                break;
            case GlowStyle.Spirals:
                PaintArrowRing(tip + Vector3.UnitY * 0.42f * size, 0.24f * size, 0.5f, _time * 2.6f, _second);
                PaintArrowRing(tip + Vector3.UnitY * 0.42f * size, 0.3f * size, -0.5f, -_time * 2f, _main);
                break;
        }

        return;

        Vector3 Corner(Vector2 ring, int side)
        {
            var (s, c) = MathF.SinCos(_time * 1.8f + side * MathF.PI / 2f);
            return tip + new Vector3(c * ring.Y, ring.X, s * ring.Y) * size;
        }
    }

    /// <summary> A ring with a bright head and a tail, which leans to one side. </summary>
    private void PaintArrowRing(Vector3 center, float radius, float lean, float turn, Vector3 color)
    {
        const int count = 30;
        Span<(Vector2?, float, Vector4)> line = stackalloc (Vector2?, float, Vector4)[count];
        for (var i = 0; i < count; ++i)
        {
            var (sin, cos) = MathF.SinCos(turn - MathF.Sign(lean) * i * 0.18f);
            var place = center + new Vector3(cos, cos * lean, sin) * radius;
            var share = 1f - i / (count - 1f);
            line[i] = (_view.Project(place), _view.GetScale(place) * 0.022f * (0.3f + 0.7f * share), Color(Vector3.Lerp(color, Vector3.One, 0.4f), share * _arrow));
        }

        _mesh.AddLine(line);
    }

    private void PaintCircle(float radius, float up, float width, Vector4 color)
    {
        Span<(Vector2?, float, Vector4)> glow = stackalloc (Vector2?, float, Vector4)[CircleCorners];
        Span<(Vector2?, float, Vector4)> line = stackalloc (Vector2?, float, Vector4)[CircleCorners];
        var scale = _view.GetScale(_view.Feet);
        for (var i = 0; i < CircleCorners; ++i)
        {
            var place = _view.Around(i * MathF.Tau / CircleCorners, radius, up);
            var point = _view.Project(place);
            var alpha = color.W * _view.GetVisibility(place);
            glow[i] = (point, scale * width * 2.6f, color with { W = alpha * 0.35f });
            line[i] = (point, scale * width * 0.6f, Vector4.Lerp(color, Vector4.One, 0.35f) with { W = alpha });
        }

        _mesh.AddLine(glow, true);
        _mesh.AddLine(line, true);
    }

    private void PaintGroundLight(float radius, float alpha)
    {
        const int parts = 32;
        var middle = (_view.Project(_view.Feet), Color(_main, alpha));
        for (var i = 0; i < parts; i += 2)
            _mesh.AddSurface(middle, Edge(i), Edge(i + 1), Edge(i + 2));
        return;

        (Vector2?, Vector4) Edge(int part)
            => (_view.Project(_view.Around(part * MathF.Tau / parts, radius, 0.01f)), Color(_main, 0f));
    }

    private void PaintEdge(Vector3 from, Vector3 to, float width, Vector4 color, bool isInFront = false)
    {
        const int parts = 6;
        Span<(Vector2?, float, Vector4)> line = stackalloc (Vector2?, float, Vector4)[parts + 1];
        var size = _view.GetScale(from) * width;
        for (var i = 0; i <= parts; ++i)
        {
            var place = Vector3.Lerp(from, to, i / (float)parts);
            line[i] = (_view.Project(place), size, color with { W = isInFront ? color.W : color.W * _view.GetVisibility(place) });
        }

        _mesh.AddLine(line);
    }

    private void PaintSpot(Vector3 place, float size, Vector3 color, float alpha)
    {
        if (_view.Project(place) is { } point)
            _mesh.AddLight(point, _view.GetScale(place) * size, Color(color, alpha * _view.GetVisibility(place)));
    }

    /// <param name="isAlong"> Whether the top goes along the circle, and not away from the person. </param>
    private GlowPlane GetGround(float angle, float distance, float size, bool isAlong = false)
    {
        var center = _view.Around(angle, distance, 0.03f);
        var (sin, cos) = MathF.SinCos(angle);
        var (outside, along) = (new Vector3(cos, 0f, sin), new Vector3(-sin, 0f, cos));
        var (up, side) = isAlong ? (along, -outside) : (outside, along);
        return new GlowPlane(center, side * size, up * size);
    }

    private void PaintGroundShape(GlowShape shape, float angle, float distance, float size, Vector3 color, float alpha)
    {
        var plane = GetGround(angle, distance, size);
        var place = plane.Center;
        PaintSpot(place, size * 1.9f, color, alpha * 0.45f);
        alpha *= _view.GetVisibility(place);
        PaintShape(shape, plane, Color(Vector3.Lerp(color, Vector3.One, 0.45f), alpha), Color(color, alpha));
    }

    private void PaintShape(GlowShape shape, GlowPlane plane, Vector4 inside, Vector4 edge)
    {
        Span<Vector2?> points = stackalloc Vector2?[shape.Outline.Length];
        for (var i = 0; i < shape.Outline.Length; ++i)
            points[i] = _view.Project(plane.At(shape.Outline[i]));
        _mesh.AddShape(_view.Project(plane.At(shape.Center)), points, inside, edge);
    }

    /// <summary> Always faces the camera. </summary>
    private void PaintStanding(GlowShape shape, Vector3 place, float size, float turn, Vector3 color, float alpha)
    {
        if (_view.Project(place) is not { } center)
            return;

        PaintSpot(place, size * 2.1f, color, alpha * 0.5f);
        alpha *= _view.GetVisibility(place);
        PaintFlat(shape, center, _view.GetScale(place) * size, turn, color, alpha);
    }

    private void PaintStandingPaw(Vector3 place, float size, float turn, Vector3 color, float alpha)
    {
        if (_view.Project(place) is not { } center)
            return;

        PaintSpot(place, size * 2.1f, color, alpha * 0.5f);
        alpha *= _view.GetVisibility(place);
        var scale = _view.GetScale(place) * size;
        PaintFlat(GlowShapes.Pad, center, scale, turn, color, alpha);
        foreach (var toe in GlowShapes.Toes)
            PaintFlat(toe, center, scale, turn, color, alpha);
    }

    private void PaintFlat(GlowShape shape, Vector2 center, float scale, float turn, Vector3 color, float alpha)
    {
        // Too small to have a shape.
        if (scale < 1f)
            return;

        var (sin, cos) = MathF.SinCos(turn);
        Span<Vector2?> points = stackalloc Vector2?[shape.Outline.Length];
        for (var i = 0; i < shape.Outline.Length; ++i)
            points[i] = Place(shape.Outline[i]);
        _mesh.AddShape(Place(shape.Center), points, Color(Vector3.Lerp(color, Vector3.One, 0.5f), alpha), Color(color, alpha));
        return;

        // Down is positive on the screen.
        Vector2 Place(Vector2 point)
            => center + new Vector2(point.X * cos - point.Y * sin, -(point.X * sin + point.Y * cos)) * scale;
    }

    private void PaintPaw(GlowPlane plane, Vector3 color, float alpha)
    {
        var place = plane.Center;
        PaintSpot(place, 0.17f, color, alpha * 0.4f);
        alpha *= _view.GetVisibility(place);
        var (inside, edge) = (Color(Vector3.Lerp(color, Vector3.One, 0.45f), alpha), Color(color, alpha));
        PaintShape(GlowShapes.Pad, plane, inside, edge);
        foreach (var toe in GlowShapes.Toes)
            PaintShape(toe, plane, inside, edge);
    }

    private Vector4 Color(Vector3 color, float alpha)
        => new(color, Math.Clamp(alpha, 0f, 1f) * _strength);

    private int Count(int usual)
        => (int)MathF.Round(usual * _density);

    private static float Fraction(float value)
        => value - MathF.Floor(value);

    private static float FadeInOut(float progress)
        => Math.Clamp(Math.Min(progress * 6f, (1f - progress) * 3f), 0f, 1f);
}
