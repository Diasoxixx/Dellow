namespace Dellow.Services.BoardGames;

/// <summary>
/// How a position in chess came about, as far as it still matters. A position that comes back three times is a draw, so a chess
/// program has to know the ones before.
/// </summary>
public sealed class ChessHistory
{
    private readonly ChessPosition _start;
    private readonly List<ChessMove> _moves;

    private ChessHistory(ChessPosition start, List<ChessMove> moves, ChessPosition position)
        => (_start, _moves, Position) = (start, moves, position);

    /// <summary> The position that is on the board now. </summary>
    public ChessPosition Position { get; }

    /// <param name="positions"> The positions of the game, the one on the board last. Some can be missing. </param>
    public static ChessHistory Create(IReadOnlyList<ChessPosition> positions)
    {
        var moves = new List<ChessMove>();
        var first = positions.Count - 1;
        // Nothing from before a pawn moved or something was taken can come back.
        while (first > 0 && positions[first].QuietMoves > 0 && FindMove(positions[first - 1], positions[first]) is { } move)
        {
            moves.Insert(0, move);
            first--;
        }

        return new ChessHistory(positions[first], moves, positions[^1]);
    }

    private static ChessMove? FindMove(ChessPosition from, ChessPosition to)
    {
        if (from.Side == to.Side || from.QuietMoves + 1 != to.QuietMoves)
            return null;

        foreach (var move in from.FindLegalMoves())
        {
            var next = new ChessPosition(from);
            next.TryMove(move, out _);
            if (next.Key == to.Key)
                return move;
        }

        return null;
    }

    /// <summary> Whether a move leads back to a position that was on the board already. </summary>
    public bool IsBack(ChessMove move)
    {
        var next = new ChessPosition(Position);
        next.TryMove(move, out _);
        var current = new ChessPosition(_start);
        foreach (var earlier in _moves)
        {
            if (current.Key == next.Key)
                return true;

            current.TryMove(earlier, out _);
        }

        return false;
    }

    /// <summary> The keys of all positions, the one on the board last. </summary>
    public List<ulong> GetKeys()
    {
        var current = new ChessPosition(_start);
        var keys = new List<ulong> { current.Key };
        foreach (var move in _moves)
        {
            current.TryMove(move, out _);
            keys.Add(current.Key);
        }

        return keys;
    }

    public ChessHistory GoOn(ChessMove move)
    {
        var next = new ChessPosition(Position);
        next.TryMove(move, out _);
        return new ChessHistory(_start, [.._moves, move], next);
    }

    /// <summary> As chess programs are told about it. </summary>
    public string ToUci()
        => $"position fen {_start.ToFen()}{(_moves.Count == 0 ? string.Empty : " moves ")}{string.Join(' ', _moves.Select(move => move.ToUci()))}";
}
