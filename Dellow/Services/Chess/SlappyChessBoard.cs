using System.Collections;
using System.Reflection;

namespace Dellow.Services.Chess;

public enum ChessBoardState
{
    /// <summary> The user is not at a board. </summary>
    NoBoard,
    Checkers,
    /// <summary> At a board, but no game is on. </summary>
    Waiting,
    /// <summary> Something is played for, so there are no hints. </summary>
    HasStake,
    Playing
}

/// <summary> The board that the user sits at. </summary>
/// <param name="Position"> Only while a game is on. </param>
/// <param name="OwnSide"> 1 if the user has the white pieces, and -1 for the black ones. </param>
/// <param name="Round"> Counts the games at this board. </param>
/// <param name="MoveCount"> How many moves were made so far. </param>
public sealed record ChessBoard(ChessBoardState State, ChessPosition? Position = null, int OwnSide = 1, int Round = 0, int MoveCount = 0)
{
    public bool IsOwnTurn
        => Position?.Side == OwnSide;
}

/// <summary>
/// Looks at the chess board of the plugin Slappy and Grabby. That plugin offers nothing to ask for it, so this reads what it has
/// in memory. Nothing in it is changed.
/// </summary>
public static class SlappyChessBoard
{
    public const string PluginName = "GrabbySlappy";
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary> Has to be called while windows are drawn, because the plugin changes its boards then. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static ChessBoard Read(object plugin)
    {
        var games = Get<object>(plugin, "games");
        var tables = Get<object>(games, "Boards");
        var key = Get<string>(tables, "boardMine");
        if (key.Length == 0 || Get<IDictionary>(tables, "boardLives")[key] is not { } table || Find(table, "Game") is not { } game)
            return new ChessBoard(ChessBoardState.NoBoard);

        var ownName = Get<string>(Get<object>(games, "Cards"), "CardMe");
        var seat = -1;
        var seats = Get<Array>(game, "Seats");
        for (var index = 0; index < seats.Length; index++)
            if (ownName.Length > 0 && Get<string>(seats.GetValue(index)!, "Who") == ownName)
                seat = index;
        if (seat < 0)
            return new ChessBoard(ChessBoardState.NoBoard);
        if (Get<object>(game, "Kind").ToString() != "Chess")
            return new ChessBoard(ChessBoardState.Checkers);
        if (Get<long>(game, "Stake") > 0)
            return new ChessBoard(ChessBoardState.HasStake);

        var rules = Get<object>(game, "Play");
        if (!Get<bool>(game, "On") || Get<object>(rules, "End").ToString() != "None")
            return new ChessBoard(ChessBoardState.Waiting);

        return new ChessBoard(ChessBoardState.Playing, ReadPosition(rules), Get<int>(game, "First") == seat ? 1 : -1,
            Get<int>(game, "Round"), Get<ICollection>(game, "Moves").Count);
    }

    private static ChessPosition ReadPosition(object rules)
    {
        var spot = Get<object>(rules, "Spot");
        // The plugin has a frame around the board: ten squares in a row, and two more rows at the bottom.
        var passing = Get<int>(spot, "Past");
        var position = new ChessPosition(Get<sbyte[]>(rules, "At").Select(piece => (int)piece).ToArray(), Get<int>(rules, "Turn"),
            Get<int>(spot, "Rights"), passing == 0 ? -1 : (passing / 10 - 2) * 8 + passing % 10 - 1, Get<int>(spot, "Dull"));

        // Both have to agree on the moves. Otherwise something was read wrong, and a hint would be of no use.
        var allowed = Get<IEnumerable>(rules, "Moves").Cast<object>()
            .Select(move => new ChessMove(Get<int>(move, "From"), Get<int>(move, "To"), Get<int>(move, "Becomes"))).ToHashSet();
        if (!allowed.SetEquals(position.FindLegalMoves()))
            throw new InvalidDataException("The moves on the board are not the ones that were expected.");

        return position;
    }

    private static T Get<T>(object owner, string name)
        => Find(owner, name) is T value ? value : throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");

    /// <summary> Nothing about the types is kept, because the plugin could not be unloaded then. </summary>
    private static object? Find(object owner, string name)
    {
        for (var type = owner.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetField(name, Members) is { } field)
                return field.GetValue(owner);
            if (type.GetProperty(name, Members) is { CanRead: true } property)
                return property.GetValue(owner);
        }

        throw new InvalidDataException($"{owner.GetType().Name} has no {name}.");
    }
}
