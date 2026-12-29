using System.Collections;
using System.Reflection;

namespace Dellow.Services.BoardGames;

public enum SlappyBoardState
{
    /// <summary> The user is not at a board. </summary>
    NoBoard,
    /// <summary> At a board, but no game is on. </summary>
    Waiting,
    Playing
}

/// <summary> What the user sits at. </summary>
public enum SlappyGame
{
    None,
    Boards,
    Cards,
    Pool,
    Race
}

/// <summary> The board that the user sits at. </summary>
/// <param name="Position"> Only while a game is on. </param>
/// <param name="OwnSide"> 1 if the user has the pieces that began, and -1 for the other ones. </param>
/// <param name="Round"> Counts the games at this board. </param>
/// <param name="MoveCount"> How many moves were made so far. </param>
/// <param name="QuietMoves"> How many moves in a row brought no change that lasts. Too many of them are a draw. </param>
/// <param name="HasStake"> Whether the game is played for gil. </param>
/// <param name="OwnName"> What the plugin calls the user, a few letters. </param>
/// <param name="OtherName"> What the plugin calls the other player. </param>
public sealed record SlappyBoard(SlappyBoardState State, IBoardPosition? Position = null, int OwnSide = 1, int Round = 0, int MoveCount = 0,
    int QuietMoves = 0, bool HasStake = false, string OwnName = "", string OtherName = "")
{
    public bool IsOwnTurn
        => Position?.Side == OwnSide;
}

/// <summary>
/// Looks at the boards of the plugin Slappy and Grabby. That plugin offers nothing to ask for it, so this reads what it has
/// in memory. Nothing in it is changed, except that a move can be made in the same way as with a click.
/// </summary>
public static class SlappyBoardReader
{
    public const string PluginName = "GrabbySlappy";
    internal const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary> Has to be called while windows are drawn, because the plugin changes its boards then. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyBoard Read(object plugin)
    {
        var games = Get<object>(plugin, "games");
        var tables = Get<object>(games, "Boards");
        var key = Get<string>(tables, "boardMine");
        if (key.Length == 0 || FindTable(tables, key) is not { } table || Find(table, "Game") is not { } game)
            return new SlappyBoard(SlappyBoardState.NoBoard);

        var ownName = ReadOwnName(games);
        var (seat, otherName) = (-1, string.Empty);
        var seats = Get<Array>(game, "Seats");
        for (var index = 0; index < seats.Length; index++)
        {
            var name = Get<string>(seats.GetValue(index)!, "Who");
            if (ownName.Length > 0 && name == ownName)
                seat = index;
            else
                otherName = name;
        }

        if (seat < 0)
            return new SlappyBoard(SlappyBoardState.NoBoard);
        var rules = Get<object>(game, "Play");
        if (!Get<bool>(game, "On") || Get<object>(rules, "End").ToString() != "None")
            return new SlappyBoard(SlappyBoardState.Waiting);

        var (position, quietMoves) = Get<object>(game, "Kind").ToString() switch
        {
            "Chess" => ReadChess(rules),
            "Checkers" => ReadCheckers(rules),
            var kind => throw new InvalidDataException($"The game {kind} is not known.")
        };
        return new SlappyBoard(SlappyBoardState.Playing, position, Get<int>(game, "First") == seat ? 1 : -1, Get<int>(game, "Round"),
            Get<ICollection>(game, "Moves").Count, quietMoves, Get<long>(game, "Stake") > 0, ownName, otherName);
    }

    /// <summary>
    /// Makes a move for the user, as if it had been clicked on the board. Not in a game for gil, where the other player would lose it
    /// to a program, unless both players are the user. Has to be called while windows are drawn, too.
    /// </summary>
    /// <param name="players"> Knows who else is the user. </param>
    /// <param name="expected"> The board for which the move was found. </param>
    /// <returns> False if the board has changed since then, or if it is not allowed there. </returns>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static bool Play(object plugin, OwnPlayers players, SlappyBoard expected, BoardHint hint)
    {
        var board = Read(plugin);
        if (!CanPlay(board, players) || !board.IsOwnTurn || board.Round != expected.Round || board.MoveCount != expected.MoveCount
            || board.Position?.Key != expected.Position?.Key)
            return false;

        var tables = Get<object>(Get<object>(plugin, "games"), "Boards");
        if (FindTable(tables, Get<string>(tables, "boardMine")) is not { } table)
            return false;

        var isChess = board.Position is ChessPosition;
        var number = 0;
        foreach (var move in Get<IEnumerable>(Get<object>(Get<object>(table, "Game"), "Play"), "Moves"))
        {
            if (Get<int>(move, "From") == hint.From && Get<int[]>(move, "Path").SequenceEqual(hint.Path)
                && (!isChess || Get<int>(move, "Becomes") == hint.Promotion))
            {
                var hud = PartOf(tables, "Hud");
                var make = hud.GetType().GetMethod("BoardMoves", Members, [table.GetType(), typeof(int)])
                           ?? throw new InvalidDataException("The plugin has no BoardMoves.");
                make.Invoke(hud, [table, number]);
                return true;
            }

            number++;
        }

        return false;
    }

    public static bool CanPlay(SlappyBoard board, OwnPlayers players)
        => !board.HasStake || players.IsDeveloper || players.IsOther(board.OtherName);

    /// <summary> A part of the tables that has its own class in newer versions of the plugin. In older ones, the tables did it all. </summary>
    internal static object PartOf(object tables, string name)
        => TryFind(tables, name, out var part) && part != null ? part : tables;

    /// <summary> What the plugin calls the user. It is empty while there is no character. </summary>
    internal static string ReadOwnName(object games)
        => TryFind(games, "People", out var people) && people != null ? Get<string>(people, "Me") : Get<string>(Get<object>(games, "Cards"), "CardMe");

    internal static object? FindTable(object tables, string key)
        => Get<IDictionary>(tables, "boardLives")[key];

    private static (IBoardPosition Position, int QuietMoves) ReadChess(object rules)
    {
        var spot = Get<object>(rules, "Spot");
        // The plugin has a frame around the board: ten squares in a row, and two more rows at the bottom.
        var passing = Get<int>(spot, "Past");
        var quietMoves = Get<int>(spot, "Dull");
        var position = new ChessPosition(ReadSquares(rules), Get<int>(rules, "Turn"), Get<int>(spot, "Rights"),
            passing == 0 ? -1 : (passing / 10 - 2) * 8 + passing % 10 - 1, quietMoves);
        CheckMoves(rules, move => new ChessMove(Get<int>(move, "From"), Get<int>(move, "To"), Get<int>(move, "Becomes")),
            position.FindLegalMoves());
        return (position, quietMoves);
    }

    private static (IBoardPosition Position, int QuietMoves) ReadCheckers(object rules)
    {
        var position = CheckersPosition.Create(ReadSquares(rules), Get<int>(rules, "Turn"), (CheckersRules)Get<int>(rules, "rules"));
        var moves = new CheckersMove[CheckersPosition.MaximumMoves];
        CheckMoves(rules, move =>
        {
            var path = Get<int[]>(move, "Path");
            var steps = path.Select((square, step) => (UInt128)(uint)square << step * 6).Aggregate((UInt128)0, (all, step) => all | step);
            var takes = Get<int[]>(move, "Takes").Aggregate(0UL, (all, square) => all | 1UL << square);
            return new CheckersMove(Get<int>(move, "From"), Get<int>(move, "To"), steps, path.Length, takes, Get<int>(move, "Becomes") != 0);
        }, moves[..position.FindMoves(moves)]);
        // Newer versions write it large.
        return (position, TryFind(rules, "dull", out var quiet) && quiet is int quietMoves ? quietMoves : Get<int>(rules, "Dull"));
    }

    private static int[] ReadSquares(object rules)
        => Get<sbyte[]>(rules, "At").Select(piece => (int)piece).ToArray();

    /// <summary> Both have to agree on the moves. Otherwise something was read wrong, and a hint would be of no use. </summary>
    private static void CheckMoves<T>(object rules, Func<object, T> convert, IEnumerable<T> expected)
    {
        if (!Get<IEnumerable>(rules, "Moves").Cast<object>().Select(convert).ToHashSet().SetEquals(expected))
            throw new InvalidDataException("The moves on the board are not the ones that were expected.");
    }

    /// <param name="onlyBoards"> For users who only have hints for board games. </param>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyGame FindGame(object plugin, bool onlyBoards)
    {
        var games = Get<object>(plugin, "games");
        if (onlyBoards)
            return Get<string>(Get<object>(games, "Boards"), "boardMine").Length > 0 ? SlappyGame.Boards : SlappyGame.None;
        if (Get<string>(Get<object>(games, "Cards"), "cardMine").Length > 0)
            return SlappyGame.Cards;
        if (Get<string>(Get<object>(games, "Boards"), "boardMine").Length > 0)
            return SlappyGame.Boards;
        if (Get<string>(Get<object>(games, "Pool"), "poolMine").Length > 0)
            return SlappyGame.Pool;
        return Get<string>(Get<object>(games, "Races"), "raceMine").Length > 0 ? SlappyGame.Race : SlappyGame.None;
    }

    internal static T Get<T>(object owner, string name)
        => Find(owner, name) is T value ? value : throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");

    /// <summary> Nothing about the types is kept, because the plugin could not be unloaded then. </summary>
    internal static object? Find(object owner, string name)
        => TryFind(owner, name, out var value) ? value : throw new InvalidDataException($"{owner.GetType().Name} has no {name}.");

    /// <summary> Changes a value of the plugin. In newer versions many of them are properties. </summary>
    /// <exception cref="InvalidDataException"> There is none with this name and kind. </exception>
    internal static void Set(object owner, string name, object value)
    {
        var type = owner.GetType();
        if (type.GetField(name, Members) is { } field && field.FieldType == value.GetType())
            field.SetValue(owner, value);
        else if (type.GetProperty(name, Members) is { CanWrite: true } property && property.PropertyType == value.GetType())
            property.SetValue(owner, value);
        else
            throw new InvalidDataException($"{type.Name} has no {name} of the expected kind.");
    }

    private static bool TryFind(object owner, string name, out object? value)
    {
        for (var type = owner.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetField(name, Members) is { } field)
            {
                value = field.GetValue(owner);
                return true;
            }

            if (type.GetProperty(name, Members) is { CanRead: true } property)
            {
                value = property.GetValue(owner);
                return true;
            }
        }

        value = null;
        return false;
    }
}
