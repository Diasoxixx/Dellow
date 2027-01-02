using System.Collections;
using static Dellow.Services.BoardGames.SlappyLookup;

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
    /// <summary> How the last game stood in the end, if the plugin still shows it. </summary>
    public BoardEnding? Ending { get; init; }

    /// <summary> Whether others play here, and the user only watches. </summary>
    public bool IsWatched { get; init; }

    public bool IsOwnTurn
        => !IsWatched && Position?.Side == OwnSide;

    /// <summary> Who a hint for the next move is for. </summary>
    public HintFor HintFor
        => IsWatched ? HintFor.Watched : IsOwnTurn ? HintFor.Own : HintFor.Other;
}

/// <summary>
/// Looks at the boards of the plugin Slappy and Grabby. That plugin offers nothing to ask for it, so this reads what it has
/// in memory. Nothing in it is changed, except that a move can be made in the same way as with a click.
/// </summary>
public static class SlappyBoardReader
{
    public const string PluginName = "GrabbySlappy";
    private static readonly (SlappyGame Game, string Name, string Key)[] Games =
    [
        (SlappyGame.Cards, "Cards", "cardMine"), (SlappyGame.Boards, "Boards", "boardMine"), (SlappyGame.Pool, "Pool", "poolMine"), (SlappyGame.Race, "Races", "raceMine")
    ];

    /// <summary> Has to be called while windows are drawn, because the plugin changes its boards then. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyBoard Read(object plugin)
    {
        var tables = FindBoards(plugin);
        var key = tables.Get<string>("boardMine");
        if (key.Length == 0 || FindTable(tables, key) is not { } table || Find(table, "Game") is not { } game)
            return new SlappyBoard(SlappyBoardState.NoBoard);

        var ownName = ReadOwnName(plugin);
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
        if (!IsPlaying(game))
            return new SlappyBoard(SlappyBoardState.Waiting) { Ending = ReadEnding(rules) };

        var (position, quietMoves) = Get<object>(game, "Kind").ToString() switch
        {
            "Chess" => ReadChess(rules),
            "Checkers" => ReadCheckers(rules),
            var kind => throw new InvalidDataException($"The game {kind} is not known.")
        };
        return new SlappyBoard(SlappyBoardState.Playing, position, Get<int>(game, "First") == seat ? 1 : -1, Get<int>(game, "Round"),
            Get<ICollection>(game, "Moves").Count, quietMoves, Get<long>(game, "Stake") > 0, ownName, otherName);
    }

    /// <summary> A game of chess that others play. Has to be called while windows are drawn, too. </summary>
    /// <param name="key"> Which table it is, from <see cref="NearbyGames"/>. </param>
    /// <returns> Null if nobody plays chess there now. </returns>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyBoard? ReadWatched(object plugin, string key)
    {
        if (FindTable(FindBoards(plugin), key) is not { } table || Find(table, "Game") is not { } game || !IsChess(game) || !IsPlaying(game))
            return null;

        var (position, quietMoves) = ReadChess(Get<object>(game, "Play"));
        return new SlappyBoard(SlappyBoardState.Playing, position, 1, Get<int>(game, "Round"), Get<ICollection>(game, "Moves").Count, quietMoves)
        {
            IsWatched = true
        };
    }

    internal static bool IsChess(object game)
        => Get<object>(game, "Kind").ToString() == "Chess";

    internal static bool IsPlaying(object game)
        => Get<bool>(game, "On") && Get<object>(Get<object>(game, "Play"), "End").ToString() == "None";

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

        var tables = FindBoards(plugin);
        if (FindTable(tables, tables.Get<string>("boardMine")) is not { } table)
            return false;

        var isChess = board.Position is ChessPosition;
        var number = 0;
        foreach (var move in Get<IEnumerable>(Get<object>(Get<object>(table, "Game"), "Play"), "Moves"))
        {
            if (Get<int>(move, "From") == hint.From && Get<int[]>(move, "Path").SequenceEqual(hint.Path)
                && (!isChess || Get<int>(move, "Becomes") == hint.Promotion))
            {
                tables.Part("Hud").Call("BoardMoves", table, number);
                return true;
            }

            number++;
        }

        return false;
    }

    public static bool CanPlay(SlappyBoard board, OwnPlayers players)
        => !board.HasStake || players.IsDeveloper || players.IsOther(board.OtherName);

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    internal static SlappyPart FindBoards(object plugin)
        => FindTables(plugin, "Boards", "boardMine");

    /// <summary> What the plugin calls the user. It is empty while there is no character. </summary>
    internal static string ReadOwnName(object plugin)
    {
        return FindPeople(plugin) is { } people
            ? Get<string>(people, "Me")
            : FindTables(plugin, "Cards", "cardMine").Get<string>("CardMe");
    }

    /// <summary> The part of the plugin that knows who the players are. Older versions have none. </summary>
    internal static object? FindPeople(object plugin)
    {
        if (!TryFind(plugin, "games", out var games) || games == null)
            games = FindElsewhere(plugin, "People", HasMember("People"));
        return games != null && TryFind(games, "People", out var people) ? people : null;
    }

    internal static object? FindTable(SlappyPart boards, string key)
        => boards.Get<IDictionary>("boardLives")[key];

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
        return (position, Get<int>(rules, "Dull"));
    }

    /// <summary> Only the summary of a game needs it, so nothing else stops if it cannot be read. </summary>
    private static BoardEnding? ReadEnding(object rules)
    {
        try
        {
            var squares = ReadSquares(rules);
            return squares.Length == 64 ? new BoardEnding(Get<object>(rules, "End").ToString() ?? string.Empty, squares) : null;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"Could not read how the game ended: {ex.Message}");
            return null;
        }
    }

    private static int[] ReadSquares(object rules)
        => Get<Array>(rules, "At").Cast<object>().Select(Convert.ToInt32).ToArray();

    /// <summary> Both have to agree on the moves. Otherwise something was read wrong, and a hint would be of no use. </summary>
    private static void CheckMoves<T>(object rules, Func<object, T> convert, IEnumerable<T> expected)
    {
        if (!Get<IEnumerable>(rules, "Moves").Cast<object>().Select(convert).ToHashSet().SetEquals(expected))
            throw new InvalidDataException("The moves on the board are not the ones that were expected.");
    }

    /// <summary> A game that this version keeps in another way does not hide the others. </summary>
    /// <param name="onlyBoards"> For users who only have hints for board games. </param>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyGame FindGame(object plugin, bool onlyBoards)
    {
        InvalidDataException? problem = null;
        foreach (var (game, name, key) in Games)
        {
            if (onlyBoards && game != SlappyGame.Boards)
                continue;

            try
            {
                if (FindTables(plugin, name, key).Get<string>(key).Length > 0)
                    return game;
            }
            catch (InvalidDataException ex)
            {
                problem = ex;
            }
        }

        return problem == null ? SlappyGame.None : throw problem;
    }
}
