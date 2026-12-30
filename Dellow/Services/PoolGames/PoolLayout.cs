namespace Dellow.Services.PoolGames;

/// <summary> What a player has to pot. </summary>
public enum PoolTarget
{
    /// <summary> Everything but the black ball, because nobody knows yet who has which balls. </summary>
    Open = -1,
    Solids = 0,
    Stripes = 1,
    Black = 2,
    /// <summary> Everything, in a game without rules. </summary>
    Everything = 3
}

/// <summary> How a shot has ended. </summary>
public enum PoolEnd
{
    /// <summary> The same player goes on. </summary>
    GoesOn,
    /// <summary> It is the turn of somebody else. </summary>
    Passes,
    /// <summary> Against the rules. The other side can put the white ball where they like. </summary>
    Foul,
    Won,
    Lost,
    /// <summary> All balls are gone in a game without rules, and it starts again. </summary>
    Cleared
}

/// <summary> Where all balls lie, and what counts now. Ball 0 is the white one, and 8 the black one. </summary>
/// <param name="X"> Along the table, in meters from its middle. </param>
/// <param name="Y"> Across the table. </param>
/// <param name="CanPlace"> Whether the white ball can be put down anywhere. </param>
/// <param name="IsBroken"> Whether the first shot of the game was already played. </param>
/// <param name="Target"> For the player whose turn it is. </param>
/// <param name="OtherTarget"> For the other side. </param>
/// <param name="Source"> What the rules need to go on from here. </param>
public sealed record PoolLayout(double[] X, double[] Y, bool[] IsOn, bool CanPlace, bool IsBroken, PoolTarget Target, PoolTarget OtherTarget, object Source)
{
    public const int BallCount = 16;
    public const int Black = 8;
    public const double Length = 1.98;
    public const double Width = 0.99;
    public const double Radius = 0.028575;

    public static bool IsTarget(PoolTarget target, int ball)
        => target switch
        {
            PoolTarget.Open => ball is not (0 or Black),
            PoolTarget.Solids => ball is > 0 and < Black,
            PoolTarget.Stripes => ball > Black,
            PoolTarget.Black => ball == Black,
            _ => ball != 0
        };

    /// <summary> Whether a ball of this size has room there. </summary>
    /// <param name="ignored"> The ball that would lie there, which does not count itself. </param>
    public bool HasRoom(double x, double y, int ignored)
    {
        if (Math.Abs(x) > Length / 2 - Radius - 0.0015 || Math.Abs(y) > Width / 2 - Radius - 0.0015)
            return false;

        for (var ball = 0; ball < BallCount; ball++)
        {
            var (toX, toY) = (X[ball] - x, Y[ball] - y);
            if (ball != ignored && IsOn[ball] && toX * toX + toY * toY < 4.05 * Radius * Radius)
                return false;
        }

        return true;
    }
}

/// <summary> How the white ball is hit. All of it in whole steps, so that it is exactly the same on every computer. </summary>
/// <param name="Way"> The direction, in parts of a full turn. </param>
/// <param name="Speed"> In millimeters per second. </param>
/// <param name="Aside"> How far beside the middle it is hit, in sixtieths of the size of the ball. That makes it spin. </param>
/// <param name="Up"> The same for above and below the middle. </param>
/// <param name="WhiteX"> Where the white ball lies or is put, in fiftieths of a millimeter. </param>
public readonly record struct PoolShot(int Way, int Speed, int Aside, int Up, int WhiteX, int WhiteY)
{
    public const int WaysPerTurn = 1 << 22;
    public const double Step = 0.00002;
    public const int LeastSpeed = 250;
    public const int MostSpeed = 8200;

    public static int WayOf(double x, double y)
        => (int)Math.Round(Math.Atan2(y, x) / Math.Tau * WaysPerTurn) & (WaysPerTurn - 1);
}

/// <summary> Where a ball is at one moment. </summary>
public readonly record struct PoolPoint(float Time, float X, float Y);

/// <param name="Hole"> The pocket that a ball went into, from 0 to 5. </param>
public readonly record struct PoolPotted(int Ball, int Hole);

/// <param name="Paths"> Where each ball has rolled. Empty for those that did not move, and only there if it was asked for. </param>
public sealed record PoolResult(PoolEnd End, PoolLayout After, PoolPotted[] Potted, PoolPoint[][] Paths)
{
    /// <summary> The ball that the white one touches first, or 0 if that is not known. </summary>
    public int FirstBall { get; init; }
}

/// <summary> Knows how the balls roll and what the rules say. </summary>
public interface IPoolRules
{
    /// <summary> Can be asked by several threads at the same time. </summary>
    PoolResult Play(PoolLayout layout, PoolShot shot, bool wantsPaths = false);
}
