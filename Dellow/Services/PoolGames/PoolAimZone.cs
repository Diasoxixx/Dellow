namespace Dellow.Services.PoolGames;

/// <summary> Where the user can point so that they mean this shot. All angles are in degrees, and more is to the left. </summary>
/// <param name="Ball"> The ball that the white one touches first. 0 if it goes to a cushion. </param>
/// <param name="Least"> How far beside the right direction, to the right. Never above 0. </param>
/// <param name="Most"> The same to the left. </param>
public readonly record struct PoolAimZone(int Ball, double Least, double Most)
{
    /// <summary> Also for a ball that is far away. </summary>
    private const double Smallest = 3;
    private const double Largest = 30;

    public bool Has(double off)
        => off >= Least && off <= Most;

    /// <summary> How far this shot is to the left of another direction, from -180 to 180. </summary>
    /// <param name="way"> In parts of a full turn. </param>
    public static double OffOf(PoolShot shot, int way)
        => Math.IEEERemainder((shot.Way - way) * (360.0 / PoolShot.WaysPerTurn), 360);

    public static PoolAimZone Find(PoolLayout layout, PoolShot shot)
    {
        var (sin, cos) = Math.SinCos(shot.Way * (Math.Tau / PoolShot.WaysPerTurn));
        var (x, y) = (shot.WhiteX * PoolShot.Step, shot.WhiteY * PoolShot.Step);
        // How far it is to the cushions.
        var nearest = Math.Min(ToCushion(x, cos, PoolLayout.Length), ToCushion(y, sin, PoolLayout.Width));
        var found = 0;
        for (var ball = 1; ball < PoolLayout.BallCount; ball++)
        {
            if (!layout.IsOn[ball])
                continue;

            var (toX, toY) = (layout.X[ball] - x, layout.Y[ball] - y);
            var (along, aside) = (toX * cos + toY * sin, toY * cos - toX * sin);
            var room = 4 * PoolLayout.Radius * PoolLayout.Radius - aside * aside;
            if (along <= 0 || room <= 0 || along - Math.Sqrt(room) >= nearest)
                continue;

            (nearest, found) = (along - Math.Sqrt(room), ball);
        }

        if (found == 0)
            return new PoolAimZone(0, -Smallest, Smallest);

        var (ballX, ballY) = (layout.X[found] - x, layout.Y[found] - y);
        var middle = Math.Atan2(ballY * cos - ballX * sin, ballX * cos + ballY * sin) * (180 / Math.PI);
        // As long as the white ball would touch it anywhere.
        var half = Math.Asin(Math.Min(1, 2 * PoolLayout.Radius / Math.Sqrt(ballX * ballX + ballY * ballY))) * (180 / Math.PI);
        // These are for the direction of the user, seen from the shot. What is left of the shot has to be turned to the right.
        return new PoolAimZone(found, Math.Clamp(-(middle + half), -Largest, -Smallest), Math.Clamp(half - middle, Smallest, Largest));

        static double ToCushion(double from, double way, double size)
            => Math.Abs(way) < 1e-9 ? double.MaxValue : (Math.Sign(way) * (size / 2 - PoolLayout.Radius) - from) / way;
    }
}
