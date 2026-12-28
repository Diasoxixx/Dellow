using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace Dellow.Services.PoolGames;

/// <summary> The best shot, and what comes of it. </summary>
/// <param name="Planned"> How many shots in a row are planned from here, with this one. </param>
/// <param name="Wins"> Whether the plan goes on until the game is won. </param>
public sealed record PoolAdvice(PoolShot Shot, bool PutsWhite, PoolResult Result, int Planned, bool Wins);

/// <summary>
/// Finds the best shot by playing many of them in advance. The balls always roll in exactly the same way, so what happens here
/// also happens on the table. After a shot that goes on, the next ones are planned too, as far as the time allows.
/// </summary>
public sealed class PoolSolver
{
    private const double Radius = PoolLayout.Radius;
    /// <summary> How many plans are followed at the same time. </summary>
    private const int PlanCount = 10;
    private const int MostPlanned = 9;
    /// <summary> A thinner hit than this moves the ball too little. It is the cosine of the angle. </summary>
    private const double ThinnestHit = 0.16;

    /// <summary> Where a ball has to go to fall into each pocket: the middle of its opening. </summary>
    private static readonly (double X, double Y)[] Openings =
    [
        (-0.955, -0.46), (0, -0.505), (0.955, -0.46), (0.955, 0.46), (0, 0.505), (-0.955, 0.46)
    ];

    private static readonly int[] Speeds = [1000, 1500, 2100, 2900, 4000, 5600];
    private static readonly (int Aside, int Up)[] Spins = [(0, 0), (0, 26), (0, -26), (0, 13), (0, -13), (20, 8), (-20, 8), (20, -12), (-20, -12)];

    private static readonly double[] AllOffsets = [0, 0.7, -0.7];
    private static readonly double[] NoOffset = [0];

    private readonly IPoolRules _rules;
    private readonly CancellationToken _token;
    private readonly long _end;
    private readonly int _threads;

    /// <param name="First"> The first shot of this plan. </param>
    private sealed record Plan(PoolShot First, bool PutsWhite, PoolEnd End, PoolLayout Layout, int Count, double Value);

    private readonly record struct Candidate(PoolLayout Layout, PoolShot Shot, Plan? Before);

    private PoolSolver(IPoolRules rules, TimeSpan time, int threads, CancellationToken token)
    {
        (_rules, _threads, _token) = (rules, threads, token);
        _end = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
    }

    private bool IsTimeUp
        => Stopwatch.GetTimestamp() >= _end;

    /// <returns> Null if there is nothing to hit. </returns>
    /// <exception cref="OperationCanceledException" />
    public static PoolAdvice? Solve(IPoolRules rules, PoolLayout layout, TimeSpan time, int threads, CancellationToken token)
        => new PoolSolver(rules, time, threads, token).Solve(layout);

    private PoolAdvice? Solve(PoolLayout layout)
    {
        var plans = Play(layout.IsBroken ? FindShots(layout, null, 1) : FindBreaks(layout));
        // Nothing falls in directly. There may still be a way over a cushion or another ball.
        if (!plans.Any(plan => plan.End is PoolEnd.GoesOn or PoolEnd.Won or PoolEnd.Cleared))
            plans.AddRange(Play(FindTricks(layout)));
        if (plans.Count == 0)
            return null;

        var best = Best(plans);
        for (var count = 2; count <= MostPlanned && best.End == PoolEnd.GoesOn && !IsTimeUp; count++)
        {
            // Different first shots often end in nearly the same place, so not too many plans may start with the same balls left.
            var kept = plans.Where(plan => plan.End == PoolEnd.GoesOn).OrderByDescending(plan => plan.Value)
                .GroupBy(plan => BallsOf(plan.Layout)).SelectMany(group => group.Take(PlanCount / 3)).OrderByDescending(plan => plan.Value).Take(PlanCount).ToArray();
            plans = Play(kept.SelectMany(plan => FindShots(plan.Layout, plan, 2)));
            var next = plans.Where(plan => plan.End is PoolEnd.GoesOn or PoolEnd.Won or PoolEnd.Cleared).ToList();
            // The plans so far end here. The best one is still good.
            if (next.Count == 0)
                break;
            best = Best(next);
        }

        var result = _rules.Play(layout, best.First, true);
        return new PoolAdvice(best.First, best.PutsWhite, result, best.Count, best.End is PoolEnd.Won or PoolEnd.Cleared);
    }

    private static Plan Best(IEnumerable<Plan> plans)
        => plans.MaxBy(plan => plan.Value)!;

    private static int BallsOf(PoolLayout layout)
    {
        var balls = 0;
        for (var ball = 0; ball < PoolLayout.BallCount; ball++)
            if (layout.IsOn[ball])
                balls |= 1 << ball;
        return balls;
    }

    private List<Plan> Play(IEnumerable<Candidate> candidates)
    {
        var plans = new ConcurrentBag<Plan>();
        Parallel.ForEach(candidates, new ParallelOptions { CancellationToken = _token, MaxDegreeOfParallelism = _threads }, (candidate, state) =>
        {
            // The first few are always played, so that there is something to say on a slow computer as well.
            if (IsTimeUp && plans.Count > 60)
            {
                state.Stop();
                return;
            }

            var result = _rules.Play(candidate.Layout, candidate.Shot);
            plans.Add(new Plan(candidate.Before?.First ?? candidate.Shot, candidate.Before?.PutsWhite ?? candidate.Layout.CanPlace, result.End, result.After,
                (candidate.Before?.Count ?? 0) + 1, ValueOf(result)));
        });
        // The order in which the threads have finished must not change the choice.
        return [.. plans.OrderBy(plan => plan.First.Way).ThenBy(plan => plan.First.Speed).ThenBy(plan => plan.First.Up).ThenBy(plan => plan.First.Aside)];
    }

    /// <summary> How good it is for the player who made the shot. </summary>
    private static double ValueOf(PoolResult result)
    {
        var after = result.After;
        return result.End switch
        {
            PoolEnd.Won => 10,
            PoolEnd.Cleared => 9,
            PoolEnd.GoesOn => 5 + EaseOf(after, after.Target),
            // The other one should have it as hard as possible.
            PoolEnd.Passes => 3 - EaseOf(after, after.Target) + 0.2 * EaseOf(after, after.OtherTarget),
            PoolEnd.Foul => 1 - 0.1 * CountOf(after, after.OtherTarget),
            _ => 0
        };
    }

    private static int CountOf(PoolLayout layout, PoolTarget target)
        => Enumerable.Range(1, PoolLayout.BallCount - 1).Count(ball => layout.IsOn[ball] && PoolLayout.IsTarget(target, ball));

    /// <summary> How easy the next shot is, from 0 to about 1. Several easy ones are better than one. </summary>
    private static double EaseOf(PoolLayout layout, PoolTarget target)
    {
        var (first, second) = (0d, 0d);
        for (var ball = 1; ball < PoolLayout.BallCount; ball++)
        {
            if (!layout.IsOn[ball] || !PoolLayout.IsTarget(target, ball))
                continue;

            var best = 0d;
            for (var hole = 0; hole < Openings.Length; hole++)
                if (FindAim(layout, layout.X[0], layout.Y[0], ball, hole) is { } aim)
                    best = Math.Max(best, aim.Ease);
            if (best > first)
                (first, second) = (best, first);
            else
                second = Math.Max(second, best);
        }

        return 0.8 * first + 0.2 * second;
    }

    /// <param name="X"> Where the white ball is when it touches the other one. </param>
    /// <param name="Tolerance"> How far that may be off, in meters. </param>
    private readonly record struct Aim(double X, double Y, double Tolerance, double Ease);

    /// <returns> Null if something is in the way, or if the angle is impossible. </returns>
    private static Aim? FindAim(PoolLayout layout, double whiteX, double whiteY, int ball, int hole)
    {
        var (ballX, ballY) = (layout.X[ball], layout.Y[ball]);
        var (goesX, goesY) = (Openings[hole].X - ballX, Openings[hole].Y - ballY);
        var far = Math.Sqrt(goesX * goesX + goesY * goesY);
        if (far < 1e-4)
            return null;

        (goesX, goesY) = (goesX / far, goesY / far);
        // The pockets in the middle can only be reached from the front.
        if (hole is 1 or 4 && Math.Abs(goesY) < 0.45 && far > 0.08)
            return null;

        var (x, y) = (ballX - 2 * Radius * goesX, ballY - 2 * Radius * goesY);
        var (toX, toY) = (x - whiteX, y - whiteY);
        var distance = Math.Sqrt(toX * toX + toY * toY);
        var hit = distance < 1e-4 ? 1 : (toX * goesX + toY * goesY) / distance;
        if (hit < ThinnestHit || Math.Abs(x) > PoolLayout.Length / 2 - 0.9 * Radius || Math.Abs(y) > PoolLayout.Width / 2 - 0.9 * Radius)
            return null;
        if (!IsFree(layout, whiteX, whiteY, x, y, ball) || !IsFree(layout, ballX, ballY, Openings[hole].X, Openings[hole].Y, ball))
            return null;

        var tolerance = Math.Min(0.01, 2 * Radius * 0.026 / Math.Max(far, 0.05));
        // For a person: how exact the direction has to be.
        var angle = tolerance * hit / Math.Max(distance, 0.1);
        return new Aim(x, y, tolerance, angle / (angle + 0.004));
    }

    /// <summary> Whether a ball can roll from one place to the other without touching any other ball. </summary>
    private static bool IsFree(PoolLayout layout, double fromX, double fromY, double toX, double toY, int ignored)
    {
        var (wayX, wayY) = (toX - fromX, toY - fromY);
        var length = wayX * wayX + wayY * wayY;
        for (var ball = 1; ball < PoolLayout.BallCount; ball++)
        {
            if (ball == ignored || !layout.IsOn[ball])
                continue;

            var (x, y) = (layout.X[ball] - fromX, layout.Y[ball] - fromY);
            var part = length < 1e-9 ? 0 : Math.Clamp((x * wayX + y * wayY) / length, 0, 1);
            var (offX, offY) = (x - part * wayX, y - part * wayY);
            if (offX * offX + offY * offY < 3.9 * Radius * Radius)
                return false;
        }

        return true;
    }

    /// <summary> All sensible ways to pot a ball directly. </summary>
    /// <param name="coarseness"> Leaves some out, for the shots after the first one. </param>
    private static IEnumerable<Candidate> FindShots(PoolLayout layout, Plan? before, int coarseness)
    {
        var aims = new List<(double X, double Y, Aim Aim)>();
        for (var ball = 1; ball < PoolLayout.BallCount; ball++)
        {
            if (!layout.IsOn[ball] || !PoolLayout.IsTarget(layout.Target, ball))
                continue;

            for (var hole = 0; hole < Openings.Length; hole++)
                foreach (var (x, y) in FindPlaces(layout, ball, hole))
                    if (FindAim(layout, x, y, ball, hole) is { } aim)
                        aims.Add((x, y, aim));
        }

        // The easy ones first, in case the time runs out.
        foreach (var (x, y, aim) in aims.OrderByDescending(entry => entry.Aim.Ease).Take(coarseness == 1 ? 40 : 12))
        {
            for (var spin = 0; spin < (coarseness == 1 ? Spins.Length : 3); spin++)
                for (var speed = 0; speed < Speeds.Length; speed += coarseness)
                    // The balls push each other a bit to the side when they touch, and that depends on the speed and the spin.
                    foreach (var offset in coarseness == 1 ? AllOffsets : NoOffset)
                        yield return new Candidate(layout, Shoot(x, y, aim.X, aim.Y, offset * aim.Tolerance, Speeds[speed], Spins[spin]), before);
        }
    }

    /// <summary> Where the white ball can be for this. That is only one place, unless it can be put down. </summary>
    private static IEnumerable<(double X, double Y)> FindPlaces(PoolLayout layout, int ball, int hole)
    {
        if (!layout.CanPlace)
        {
            yield return (layout.X[0], layout.Y[0]);
            yield break;
        }

        var way = Math.Atan2(Openings[hole].Y - layout.Y[ball], Openings[hole].X - layout.X[ball]);
        foreach (var turn in new[] { 0.12, -0.12, 0.5, -0.5 })
            foreach (var distance in new[] { 0.2, 0.42 })
            {
                var (sin, cos) = Math.SinCos(way + turn);
                var (x, y) = (layout.X[ball] - (distance + 2 * Radius) * cos, layout.Y[ball] - (distance + 2 * Radius) * sin);
                if (layout.HasRoom(x, y, 0))
                    yield return (x, y);
            }
    }

    private static PoolShot Shoot(double x, double y, double toX, double toY, double offset, int speed, (int Aside, int Up) spin)
    {
        // From exactly where the white ball will be, in whole steps.
        var (stepX, stepY) = ((int)Math.Round(x / PoolShot.Step), (int)Math.Round(y / PoolShot.Step));
        var (wayX, wayY) = (toX - stepX * PoolShot.Step, toY - stepY * PoolShot.Step);
        var length = Math.Max(1e-6, Math.Sqrt(wayX * wayX + wayY * wayY));
        return new PoolShot(PoolShot.WayOf(wayX - offset * wayY / length, wayY + offset * wayX / length), speed, spin.Aside, spin.Up, stepX, stepY);
    }

    /// <summary> The first shot of a game: as hard as possible into all the balls, from different places. </summary>
    private static IEnumerable<Candidate> FindBreaks(PoolLayout layout)
    {
        const double line = -PoolLayout.Length / 4;
        var front = Enumerable.Range(1, PoolLayout.BallCount - 1).Where(ball => layout.IsOn[ball]).MinBy(ball => layout.X[ball]);
        var random = new Random(1);
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var (x, y) = layout.CanPlace ? (line - 0.25 * random.NextDouble(), 0.36 * (2 * random.NextDouble() - 1)) : (layout.X[0], layout.Y[0]);
            if (layout.CanPlace && !layout.HasRoom(x, y, 0))
                continue;
            yield return new Candidate(layout, Shoot(x, y, layout.X[front], layout.Y[front], 0.02 * (2 * random.NextDouble() - 1),
                random.Next(6500, PoolShot.MostSpeed + 1), (0, random.Next(-12, 13))), null);
        }
    }

    /// <summary> Shots over the cushions and over other balls, and those that only make it hard for the other side. </summary>
    private static IEnumerable<Candidate> FindTricks(PoolLayout layout)
    {
        var random = new Random(1);
        var targets = Enumerable.Range(1, PoolLayout.BallCount - 1).Where(ball => layout.IsOn[ball] && PoolLayout.IsTarget(layout.Target, ball)).ToArray();
        if (targets.Length == 0)
            yield break;

        for (var attempt = 0; attempt < 6000; attempt++)
        {
            var (x, y) = (layout.X[0], layout.Y[0]);
            if (layout.CanPlace && attempt % 4 != 0)
            {
                (x, y) = ((random.NextDouble() - 0.5) * (PoolLayout.Length - 0.1), (random.NextDouble() - 0.5) * (PoolLayout.Width - 0.1));
                if (!layout.HasRoom(x, y, 0))
                    continue;
            }

            // Slow shots are for hiding the white ball, and fast ones for potting something in a roundabout way.
            var speed = (int)(400 + 5600 * Math.Pow(random.NextDouble(), 1.6));
            var ball = targets[random.Next(targets.Length)];
            // The mirror image of a ball behind a cushion shows where to hit the cushion.
            var (toX, toY) = (attempt % 5) switch
            {
                1 => (layout.X[ball], PoolLayout.Width - 2 * Radius - layout.Y[ball]),
                2 => (layout.X[ball], -PoolLayout.Width + 2 * Radius - layout.Y[ball]),
                3 => (PoolLayout.Length - 2 * Radius - layout.X[ball], layout.Y[ball]),
                4 => (-PoolLayout.Length + 2 * Radius - layout.X[ball], layout.Y[ball]),
                _ => (layout.X[ball], layout.Y[ball])
            };
            yield return new Candidate(layout, Shoot(x, y, toX, toY, 2 * Radius * (2 * random.NextDouble() - 1), speed, Spins[random.Next(Spins.Length)]), null);
        }
    }
}
