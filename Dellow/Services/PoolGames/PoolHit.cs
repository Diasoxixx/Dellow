namespace Dellow.Services.PoolGames;

/// <summary> The first part of a shot, which is all that the user has to aim at. </summary>
/// <param name="Ball"> The ball that the white one touches first, also after a cushion. 0 if it touches none. </param>
/// <param name="At"> Where this ball lies. </param>
/// <param name="Way"> Where the white ball rolls until then. </param>
public sealed record PoolHit(int Ball, PoolPoint At, IReadOnlyList<PoolPoint> Way)
{
    /// <summary> The points of a path are not exactly where the balls touch. </summary>
    private const double Reach = 2 * PoolLayout.Radius * 1.02;

    /// <param name="layout"> How the balls lie before the shot. None of them moves until it is touched. </param>
    /// <param name="white"> The whole path of the white ball. </param>
    /// <param name="known"> The ball that is touched first, or 0 to find it. The path alone does not tell it if balls lie close together. </param>
    public static PoolHit Find(PoolLayout layout, IReadOnlyList<PoolPoint> white, int known = 0)
    {
        if (known != 0 && FindTouch(layout, white, ball => ball == known) is { Ball: not 0 } hit)
            return hit;
        return FindTouch(layout, white, _ => true);
    }

    private static PoolHit FindTouch(PoolLayout layout, IReadOnlyList<PoolPoint> white, Predicate<int> isWanted)
    {
        var way = new List<PoolPoint>();
        for (var i = 0; i < white.Count; i++)
        {
            if (i > 0)
            {
                var (from, to) = (white[i - 1], white[i]);
                var (nearest, found) = (double.MaxValue, 0);
                for (var ball = 1; ball < PoolLayout.BallCount; ball++)
                    if (layout.IsOn[ball] && isWanted(ball) && FindTouch(from, to, layout.X[ball], layout.Y[ball]) is { } part && part < nearest)
                        (nearest, found) = (part, ball);

                if (found != 0)
                {
                    var part = (float)nearest;
                    way.Add(new PoolPoint(from.Time + (to.Time - from.Time) * part, from.X + (to.X - from.X) * part, from.Y + (to.Y - from.Y) * part));
                    return new PoolHit(found, new PoolPoint(0, (float)layout.X[found], (float)layout.Y[found]), way);
                }
            }

            way.Add(white[i]);
        }

        return new PoolHit(0, default, way);
    }

    /// <summary> Which part of a line is before the touch, from 0 to 1, or null if there is none. </summary>
    private static double? FindTouch(PoolPoint from, PoolPoint to, double x, double y)
    {
        double wayX = to.X - from.X, wayY = to.Y - from.Y, toX = x - from.X, toY = y - from.Y;
        var length = Math.Sqrt(wayX * wayX + wayY * wayY);
        if (length < 1e-9)
            return null;

        var (along, aside) = ((toX * wayX + toY * wayY) / length, (toY * wayX - toX * wayY) / length);
        var room = Reach * Reach - aside * aside;
        // It rolls past, or away from a ball that lies right next to it.
        if (along <= 0 || room <= 0)
            return null;

        var part = (along - Math.Sqrt(room)) / length;
        return part <= 1 ? Math.Max(0, part) : null;
    }
}
