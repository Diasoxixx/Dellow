using System.Collections;
using System.Globalization;
using System.Reflection;
using static Dellow.Services.BoardGames.SlappyBoardReader;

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
    private const BindingFlags AllMembers = Members | BindingFlags.Static;

    /// <summary> Has to be called while windows are drawn, because the plugin changes its tables then. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolTable Read(object plugin)
    {
        var tables = Get<object>(Get<object>(plugin, "games"), "Pool");
        if (FindTable(tables) is not { } table)
            return new PoolTable(PoolTableState.NoTable);

        var game = Get<object>(table, "Game");
        if (Get<int>(game, "Winner") >= 0)
            return new PoolTable(PoolTableState.Over);
        // At the start of a turn, the plugin first gets everything ready for it.
        var turn = Get<int>(game, "Shots") * 4096 + Get<int>(game, "Turn");
        if (!(bool)Call(tables, "PoolTurnMine", table)! || Get<int>(tables, "poolTurnFor") != turn)
            return new PoolTable(PoolTableState.Waiting);
        if (Get<float>(tables, "poolSet") > 0 || Get<bool>(tables, "poolHeld"))
            return new PoolTable(PoolTableState.Shooting);

        var layout = SlappyPoolRules.ReadLayout(game);
        if (!Get<bool>(tables, "poolPlacing") && layout.CanPlace)
        {
            // The user has already put down the white ball.
            var white = Get<Vector2>(tables, "poolWhite");
            (layout.X[0], layout.Y[0]) = (white.X, white.Y);
            layout = layout with { CanPlace = false };
        }

        return new PoolTable(PoolTableState.OwnTurn, KeyOf(layout, turn), layout, Get<float>(Get<object>(tables, "tipsy"), "Drunk") > 0.05f, turn);
    }

    /// <summary> Where the table is that the user plays at. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolPlace? ReadPlace(object plugin)
    {
        var tables = Get<object>(Get<object>(plugin, "games"), "Pool");
        if (Get<string>(tables, "poolMine") is not { Length: > 0 } key || Call(tables, "PoolItem", key) is not { } item)
            return null;

        var frame = Call(tables, "PoolFrameOf", Get<object>(item, "P"))!;
        return new PoolPlace(Get<Vector3>(frame, "At"), Get<Quaternion>(frame, "Turn"), Get<float>(frame, "Size"), Get<float>(frame, "Bed"));
    }

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static PoolAim ReadAim(object plugin)
    {
        var tables = Get<object>(Get<object>(plugin, "games"), "Pool");
        var way = Get<Vector2>(tables, "poolWay");
        return new PoolAim(PoolShot.WayOf(way.X, way.Y), Get<float>(tables, "poolPower"));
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
        var tables = Get<object>(Get<object>(plugin, "games"), "Pool");
        if (FindTable(tables) is not { } table || Get<int>(tables, "poolTurnFor") != turn || Get<bool>(tables, "poolPlacing"))
            return false;

        // With the wheel, the user can turn the aim away from the mouse. The plugin does the same for this correction.
        var fine = Get<float>(tables, "poolFine");
        var way = Get<Vector2>(tables, "poolWay");
        var isFixed = Get<bool>(tables, "poolHeld") || Get<float>(tables, "poolSet") > 0;
        var (sin, cos) = MathF.SinCos(isFixed ? 0f : -fine);
        var off = PoolAimZone.OffOf(shot, PoolShot.WayOf(way.X * cos - way.Y * sin, way.X * sin + way.Y * cos));
        // The plugin itself forgets the correction when the mouse goes away from the ball.
        if (!zone.Has(off))
            return false;

        if (isFixed)
        {
            // From here on the direction stays, so it can be set to exactly the right one.
            Set(tables, "poolWay", FindWay(Get<object>(table, "Game"), shot.Way));
        }
        else
        {
            Set(tables, "poolFine", (float)(off * (Math.PI / 180)));
            // Otherwise the plugin forgets the correction as soon as the mouse moves a bit.
            Set(tables, "poolAimAt", ImGui.GetMousePos());
        }

        Set(tables, "poolSpin", new Vector2(shot.Aside / 60f, shot.Up / 60f));
        return true;
    }

    /// <summary> How far the cue has to be drawn back for this shot, from 0 to 1. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static float FindStrength(object plugin, PoolShot shot)
        => FindPull(Get<object>(Get<object>(plugin, "games"), "Pool"), shot.Speed);

    /// <summary> Aims for the user and lets go of the cue. Has to be called while windows are drawn, too. </summary>
    /// <param name="key"> The table for which the shot was found. </param>
    /// <returns> False if the table has changed since then. </returns>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static bool Shoot(object plugin, string key, PoolAdvice advice)
    {
        if (Read(plugin) is not { State: PoolTableState.OwnTurn, Layout: { } layout } table || table.Key != key)
            return false;

        var tables = Get<object>(Get<object>(plugin, "games"), "Pool");
        var shot = advice.Shot;
        var way = FindWay(layout.Source, shot.Way);
        var pull = FindPull(tables, shot.Speed);
        // Everything has worked, so now it can be changed.
        if (layout.CanPlace)
        {
            var white = new Vector2((float)(shot.WhiteX * PoolShot.Step), (float)(shot.WhiteY * PoolShot.Step));
            Set(tables, "poolWhite", white);
            Set(tables, "poolPlacing", false);
            Call(tables, "PoolPutDown", FindTable(tables)!, white);
        }

        Set(tables, "poolWay", way);
        Set(tables, "poolSpin", new Vector2(shot.Aside / 60f, shot.Up / 60f));
        Set(tables, "poolSetFor", 0f);
        Set(tables, "poolSet", pull);
        return true;
    }

    private static object? FindTable(object tables)
        => Get<string>(tables, "poolMine") is { Length: > 0 } key ? Get<IDictionary>(tables, "poolLives")[key] : null;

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
    private static float FindPull(object tables, int speed)
    {
        var (least, most) = (0f, 1f);
        for (var step = 0; step < 40; step++)
        {
            var middle = (least + most) / 2;
            var found = (int)Call(tables, "PoolSpeedOf", middle)!;
            if (found == speed)
                return middle;
            if (found < speed)
                least = middle;
            else
                most = middle;
        }

        return (int)Call(tables, "PoolSpeedOf", 1f)! == speed ? 1 : throw new InvalidDataException("The plugin measures speeds in another way.");
    }

    private static object? Call(object owner, string name, params object[] arguments)
    {
        var type = owner as Type ?? owner.GetType();
        var method = type.GetMethod(name, AllMembers, [.. arguments.Select(argument => argument.GetType())])
                     ?? throw new InvalidDataException($"{type.Name} has no {name} of the expected kind.");
        return method.Invoke(method.IsStatic ? null : owner, arguments);
    }

    private static void Set(object owner, string name, object value)
    {
        var field = owner.GetType().GetField(name, Members);
        if (field == null || field.FieldType != value.GetType())
            throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");
        field.SetValue(owner, value);
    }
}
