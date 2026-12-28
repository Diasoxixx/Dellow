using System.Collections;
using System.Reflection;
using static Dellow.Services.BoardGames.SlappyBoardReader;

namespace Dellow.Services.PoolGames;

/// <summary>
/// Lets the plugin Slappy and Grabby itself work out where the balls roll, so that it is exactly what happens on its table. This only
/// calculates with copies, and changes nothing. Do not keep it for longer than one search, because the plugin could not be unloaded then.
/// </summary>
public sealed class SlappyPoolRules : IPoolRules
{
    private const BindingFlags AllMembers = Members | BindingFlags.Static;

    private readonly MethodInfo _run;
    private readonly MethodInfo _played;
    private readonly MethodInfo _after;
    private readonly ConstructorInfo _shot;
    private readonly FieldInfo _balls;

    /// <param name="game"> The game that will be played on. </param>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public SlappyPoolRules(object game)
    {
        var type = game.GetType();
        var run = FindType(game, "PoolRun");
        var shot = FindType(game, "PoolShot");
        _balls = type.GetField("Balls", AllMembers) ?? throw Missing("Balls");
        _shot = shot.GetConstructor(AllMembers, [typeof(int), typeof(int), typeof(int), typeof(int)]) ?? throw Missing("PoolShot");
        _run = run.GetMethod("Of", AllMembers, [_balls.FieldType, shot]) ?? throw Missing("Of");
        _played = type.GetMethod("Played", AllMembers, [shot, typeof(int), typeof(int)]) ?? throw Missing("Played");
        _after = type.GetMethod("After", AllMembers, [run]) ?? throw Missing("After");
    }

    internal static Type FindType(object game, string name)
        => game.GetType().Assembly.GetType($"{game.GetType().Namespace}.{name}") ?? throw Missing(name);

    private static InvalidDataException Missing(string name)
        => new($"The pool table has no {name} of the expected kind.");

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolLayout ReadLayout(object game)
    {
        var balls = Get<Array>(game, "Balls");
        if (balls.Length != PoolLayout.BallCount)
            throw new InvalidDataException("The pool table has another number of balls.");

        var (x, y, isOn) = (new double[balls.Length], new double[balls.Length], new bool[balls.Length]);
        for (var ball = 0; ball < balls.Length; ball++)
        {
            var value = balls.GetValue(ball)!;
            (x[ball], y[ball], isOn[ball]) = (Get<double>(value, "X"), Get<double>(value, "Y"), Get<bool>(value, "On"));
        }

        var side = Get<int>(game, "Turn") & 1;
        return new PoolLayout(x, y, isOn, Get<bool>(game, "Hand"), Get<bool>(game, "Broken"), TargetOf(side), TargetOf(1 - side), game);

        PoolTarget TargetOf(int player)
        {
            if (Get<bool>(game, "Free"))
                return PoolTarget.Everything;
            if (Get<int>(game, "Group") is var group && group < 0)
                return PoolTarget.Open;
            // The side that got its balls first has this group, and the other one has the rest.
            var own = player == 0 ? group : 1 - group;
            var target = own == 0 ? PoolTarget.Solids : PoolTarget.Stripes;
            return Enumerable.Range(1, PoolLayout.BallCount - 1).Any(ball => isOn[ball] && PoolLayout.IsTarget(target, ball)) ? target : PoolTarget.Black;
        }
    }

    public PoolResult Play(PoolLayout layout, PoolShot shot, bool wantsPaths = false)
    {
        var hit = _shot.Invoke([shot.Way, shot.Speed, shot.Aside, shot.Up]);
        var game = _played.Invoke(layout.Source, [hit, shot.WhiteX, shot.WhiteY])!;
        var run = _run.Invoke(null, [_balls.GetValue(game), hit])!;
        var after = _after.Invoke(game, [run])!;
        var layoutAfter = ReadLayout(after);
        var potted = new List<PoolPotted>();
        foreach (var entry in Get<IEnumerable>(run, "In"))
        {
            var (ball, hole) = ((int, int))entry;
            potted.Add(new PoolPotted(ball, hole));
        }

        var winner = Get<int>(after, "Winner");
        var end = winner >= 0 ? winner == (Get<int>(layout.Source, "Turn") & 1) ? PoolEnd.Won : PoolEnd.Lost
            : !layoutAfter.IsBroken ? PoolEnd.Cleared
            : layoutAfter.CanPlace ? PoolEnd.Foul
            // Somebody who plays alone always has the next turn, so the turn does not tell it.
            : Get<object>(after, "News").ToString() is "Potted" or "Group" or "BlackSpot" ? PoolEnd.GoesOn : PoolEnd.Passes;
        return new PoolResult(end, layoutAfter, [.. potted], wantsPaths ? ReadPaths(run) : []);
    }

    private static PoolPoint[][] ReadPaths(object run)
    {
        var paths = Get<Array>(run, "Path");
        var result = new PoolPoint[paths.Length][];
        for (var ball = 0; ball < paths.Length; ball++)
            result[ball] = paths.GetValue(ball) is not IEnumerable path ? []
                : [.. path.Cast<object>().Select(point => new PoolPoint(Get<float>(point, "T"), Get<float>(point, "X"), Get<float>(point, "Y")))];
        return result;
    }
}
