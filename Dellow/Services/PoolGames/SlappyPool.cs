using System.Collections;
using System.Globalization;
using Dellow.Services.BoardGames;
using static Dellow.Services.BoardGames.SlappyLookup;

namespace Dellow.Services.PoolGames;

public enum PoolTableState
{
    /// <summary> The user is not at a pool table. </summary>
    NoTable,
    /// <summary> It is the turn of somebody else, or the balls still roll. </summary>
    Waiting,
    OwnTurn,
    /// <summary> The user has already let go of the cue, or draws it back now. </summary>
    Shooting,
    Over
}

/// <summary> The pool table that the user plays at. </summary>
/// <param name="Key"> The same as long as nothing has changed for the next shot. </param>
/// <param name="Layout"> Only when it is the turn of the user. It belongs to the other plugin, so do not keep it. </param>
/// <param name="IsDrunk"> The other plugin lets the cue of a drunk character sway, so that a shot does not go where it was aimed. </param>
/// <param name="Turn"> Different for every shot of a game. </param>
public sealed record PoolTable(PoolTableState State, string Key = "", PoolLayout? Layout = null, bool IsDrunk = false, int Turn = -1);

/// <summary> Where a pool table stands in the world. </summary>
/// <param name="Size"> Tables can be made larger and smaller. </param>
/// <param name="Height"> Of its cloth over the floor. </param>
public readonly record struct PoolPlace(Vector3 Position, Quaternion Turn, float Size, float Height)
{
    /// <param name="up"> How far over the cloth, in the size of the table. </param>
    public Vector3 ToWorld(float x, float y, float up)
        => Position + Vector3.Transform(new Vector3(x * Size, y * Size, Height + up * Size), Turn);
}

/// <summary> How the user aims at the moment. </summary>
/// <param name="Way"> The direction, in parts of a full turn like in <see cref="PoolShot"/>. </param>
/// <param name="Strength"> How far the cue is drawn back, from 0 to 1. </param>
public readonly record struct PoolAim(int Way, float Strength);

/// <summary>
/// Looks at the pool tables of the plugin Slappy and Grabby, and lets the user take a shot there. The plugin itself still walks
/// to the table, bends over it and hits the ball, in the same way as if the user had aimed with the mouse.
/// </summary>
public static class SlappyPoolReader
{
    /// <summary> Has to be called while windows are drawn, because the plugin changes its tables then. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolTable Read(object plugin)
    {
        var tables = FindPool(plugin);
        var aim = tables.Part("Aim");
        if (FindTable(tables) is not { } table)
            return new PoolTable(PoolTableState.NoTable);

        var game = Get<object>(table, "Game");
        if (Get<int>(game, "Winner") >= 0)
            return new PoolTable(PoolTableState.Over);
        // At the start of a turn, the plugin first gets everything ready for it.
        var turn = Get<int>(game, "Shots") * 4096 + Get<int>(game, "Turn");
        if (!(bool)aim.Call("PoolTurnMine", table)! || aim.Get<int>("poolTurnFor") != turn)
            return new PoolTable(PoolTableState.Waiting);
        if (aim.Get<float>("poolSet") > 0 || aim.Get<bool>("poolHeld"))
            return new PoolTable(PoolTableState.Shooting);

        var layout = SlappyPoolRules.ReadLayout(game);
        if (!aim.Get<bool>("poolPlacing") && layout.CanPlace)
        {
            // The user has already put down the white ball.
            var white = aim.Get<Vector2>("poolWhite");
            (layout.X[0], layout.Y[0]) = (white.X, white.Y);
            layout = layout with { CanPlace = false };
        }

        return new PoolTable(PoolTableState.OwnTurn, KeyOf(layout, turn), layout, IsDrunk(aim), turn);
    }

    /// <summary> Where the table is that the user plays at. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolPlace? ReadPlace(object plugin)
    {
        var tables = FindPool(plugin);
        if (tables.Get<string>("poolMine") is not { Length: > 0 } key || tables.Call("PoolItem", key) is not { } item)
            return null;

        var frame = tables.Part("Bodies").Call("PoolFrameOf", Get<object>(item, "P"))!;
        return new PoolPlace(Get<Vector3>(frame, "At"), Get<Quaternion>(frame, "Turn"), Get<float>(frame, "Size"), Get<float>(frame, "Bed"));
    }

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolAim ReadAim(object plugin)
    {
        var tables = FindPool(plugin);
        var aim = tables.Part("Aim");
        var way = aim.Get<Vector2>("poolWay");
        return new PoolAim(PoolShot.WayOf(way.X, way.Y), aim.Get<float>("poolPower"));
    }

    /// <summary>
    /// Turns the aim of the user exactly to this shot, if they point at the right ball. The strength stays theirs. Has to be called
    /// in every frame while windows are drawn, because the plugin aims at the mouse again each time.
    /// </summary>
    /// <param name="turn"> See <see cref="PoolTable.Turn"/>. </param>
    /// <returns> False if they point somewhere else. </returns>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static bool CorrectAim(object plugin, int turn, PoolShot shot, PoolAimZone zone)
    {
        var tables = FindPool(plugin);
        var aim = tables.Part("Aim");
        if (FindTable(tables) is not { } table || aim.Get<int>("poolTurnFor") != turn || aim.Get<bool>("poolPlacing"))
            return false;

        // With the wheel, the user can turn the aim away from the mouse. The plugin does the same for this correction.
        var fine = aim.Get<float>("poolFine");
        var way = aim.Get<Vector2>("poolWay");
        var isFixed = aim.Get<bool>("poolHeld") || aim.Get<float>("poolSet") > 0;
        var (sin, cos) = MathF.SinCos(isFixed ? 0f : -fine);
        var off = PoolAimZone.OffOf(shot, PoolShot.WayOf(way.X * cos - way.Y * sin, way.X * sin + way.Y * cos));
        // The plugin itself forgets the correction when the mouse goes away from the ball.
        if (!zone.Has(off))
            return false;

        if (isFixed)
        {
            // From here on the direction stays, so it can be set to exactly the right one.
            aim.Set("poolWay", FindWay(Get<object>(table, "Game"), shot.Way));
        }
        else
        {
            aim.Set("poolFine", (float)(off * (Math.PI / 180)));
            // Otherwise the plugin forgets the correction as soon as the mouse moves a bit.
            aim.Set("poolAimAt", ImGui.GetMousePos());
        }

        aim.Set("poolSpin", new Vector2(shot.Aside / 60f, shot.Up / 60f));
        return true;
    }

    /// <summary> How far the cue has to be drawn back for this shot, from 0 to 1. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static float FindStrength(object plugin, PoolShot shot)
        => FindPull(FindPool(plugin), shot.Speed);

    /// <summary> Aims for the user and lets go of the cue. Has to be called while windows are drawn, too. </summary>
    /// <param name="key"> The table for which the shot was found. </param>
    /// <returns> False if the table has changed since then. </returns>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static bool Shoot(object plugin, string key, PoolAdvice advice)
    {
        if (Read(plugin) is not { State: PoolTableState.OwnTurn, Layout: { } layout } table || table.Key != key)
            return false;

        var tables = FindPool(plugin);
        var aim = tables.Part("Aim");
        var shot = advice.Shot;
        var way = FindWay(layout.Source, shot.Way);
        var pull = FindPull(tables, shot.Speed);
        // Everything has worked, so now it can be changed.
        if (layout.CanPlace)
        {
            var white = new Vector2((float)(shot.WhiteX * PoolShot.Step), (float)(shot.WhiteY * PoolShot.Step));
            aim.Set("poolWhite", white);
            aim.Set("poolPlacing", false);
            tables.Call("PoolPutDown", FindTable(tables)!, white);
        }

        aim.Set("poolWay", way);
        aim.Set("poolSpin", new Vector2(shot.Aside / 60f, shot.Up / 60f));
        tables.Part("Walk").Set("poolSetFor", 0f);
        aim.Set("poolSet", pull);
        return true;
    }

    private static SlappyPart FindPool(object plugin)
        => FindTables(plugin, "Pool", "poolMine");

    /// <summary> Only for a warning, so everything else also works without it. </summary>
    private static bool IsDrunk(SlappyPart aim)
        => TryFind(aim.Itself, "tipsy", out var tipsy) && tipsy != null && GetOr(tipsy, "Drunk", 0f) > 0.05f;

    private static object? FindTable(SlappyPart tables)
        => tables.Get<string>("poolMine") is { Length: > 0 } key ? tables.Get<IDictionary>("poolLives")[key] : null;

    private static string KeyOf(PoolLayout layout, int turn)
        => string.Create(CultureInfo.InvariantCulture, $"{turn}|{layout.CanPlace}|{layout.IsBroken}|{layout.Target}|")
           + string.Join('|', Enumerable.Range(0, PoolLayout.BallCount).Where(ball => layout.IsOn[ball] && !(ball == 0 && layout.CanPlace))
               .Select(ball => string.Create(CultureInfo.InvariantCulture, $"{ball}:{layout.X[ball]:0.00000},{layout.Y[ball]:0.00000}")));

    /// <summary> A direction that the plugin turns into exactly this number again. </summary>
    private static Vector2 FindWay(object game, int way)
    {
        var (sin, cos) = Math.SinCos(way * (Math.Tau / PoolShot.WaysPerTurn));
        var result = new Vector2((float)cos, (float)sin);
        var part = (int)Call(SlappyPoolRules.FindType(game, "PoolTable"), "Part", (double)result.X, (double)result.Y)!;
        return part == way ? result : throw new InvalidDataException("The plugin measures directions in another way.");
    }

    /// <summary> How far the cue has to be drawn back for this speed. </summary>
    private static float FindPull(SlappyPart tables, int speed)
    {
        var (least, most) = (0f, 1f);
        for (var step = 0; step < 40; step++)
        {
            var middle = (least + most) / 2;
            var found = (int)tables.Call("PoolSpeedOf", middle)!;
            if (found == speed)
                return middle;
            if (found < speed)
                least = middle;
            else
                most = middle;
        }

        return (int)tables.Call("PoolSpeedOf", 1f)! == speed ? 1 : throw new InvalidDataException("The plugin measures speeds in another way.");
    }
}
