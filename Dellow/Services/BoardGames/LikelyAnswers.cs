using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary> What the other player may do next, so that the hint for it can be found while they still think. </summary>
public static class LikelyAnswers
{
    /// <summary> Finds the boards after their best moves, the very best one first. </summary>
    /// <param name="board"> Where it is the turn of the other player. </param>
    /// <param name="earlier"> The keys of the positions that were on the board so far. </param>
    public static List<SlappyBoard> Find(SlappyBoard board, int count, IReadOnlyCollection<ulong> earlier, TimeSpan time, SearchMemory memory, CancellationToken token)
    {
        var all = FindAll(board);
        if (all.Count < 2)
            return all;

        // What is the worst for the user is the best for them. A game that ends needs no hint.
        var timeForEach = time / all.Count;
        return all.Select(after => (Board: after, Hint: BoardHint.Find(after, PlayStyle.Normal, earlier, timeForEach, memory, token)))
            .Where(answer => answer.Hint != null)
            .OrderBy(answer => answer.Hint!.BestScore)
            .Take(count)
            .Select(answer => answer.Board)
            .ToList();
    }

    public static SlappyBoard After(SlappyBoard board, ChessPosition position, ChessMove move)
    {
        var next = new ChessPosition(position);
        next.TryMove(move, out _);
        return board with { Position = next, MoveCount = board.MoveCount + 1, QuietMoves = next.QuietMoves };
    }

    private static List<SlappyBoard> FindAll(SlappyBoard board)
    {
        if (board.Position is ChessPosition chess)
            return chess.FindLegalMoves().Select(move => After(board, chess, move)).ToList();
        if (board.Position is not CheckersPosition checkers)
            return [];

        var moves = new CheckersMove[CheckersPosition.MaximumMoves];
        var count = checkers.FindMoves(moves);
        return moves.Take(count).Select(move => board with
        {
            Position = checkers.Move(move),
            MoveCount = board.MoveCount + 1,
            QuietMoves = CheckersEngine.CountQuiet(checkers, move, board.QuietMoves)
        }).ToList();
    }
}
