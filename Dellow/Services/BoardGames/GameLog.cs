namespace Dellow.Services.BoardGames;

/// <summary> How a game stood when it was over. </summary>
/// <param name="Reason"> What the other plugin calls the end, or empty. </param>
/// <param name="Squares"> The pieces on the board. </param>
public sealed record BoardEnding(string Reason, IReadOnlyList<int> Squares);

/// <param name="MoveCount"> How many moves were made before it. </param>
public readonly record struct GamePosition(int MoveCount, IBoardPosition Position, int QuietMoves);

/// <summary> A game that is over. </summary>
/// <param name="Positions"> What was seen of it, in order. The beginning can be missing. </param>
public sealed record GameRecord(IReadOnlyList<GamePosition> Positions, int OwnSide, string Reason);

/// <summary> Writes down a game while it is played. </summary>
public sealed class GameLog
{
    private readonly List<GamePosition> _positions = [];
    private int _round;
    private int _ownSide;
    private bool _isOver = true;

    /// <summary> Has to be told about each look at the board. </summary>
    /// <returns> The game that has just ended, or null. </returns>
    public GameRecord? Follow(SlappyBoard board)
    {
        if (board.Position is not { } position)
            return Finish(board.Ending);

        GameRecord? finished = null;
        if (_positions.Count > 0 && (_round != board.Round || _ownSide != board.OwnSide))
        {
            // The next game has started already.
            finished = Finish(null);
            _positions.Clear();
        }

        (_round, _ownSide, _isOver) = (board.Round, board.OwnSide, false);
        // A move can also be taken back.
        _positions.RemoveAll(earlier => earlier.MoveCount >= board.MoveCount);
        _positions.Add(new GamePosition(board.MoveCount, position, board.QuietMoves));
        return finished;
    }

    public void Forget()
    {
        _positions.Clear();
        _isOver = true;
    }

    private GameRecord? Finish(BoardEnding? ending)
    {
        if (_isOver)
            return null;

        _isOver = true;
        // The board is not read as a game anymore after the last move.
        if (ending != null && FindLast(_positions[^1], ending.Squares) is { } last)
            _positions.Add(last);
        return _positions.Count < 2 ? null : new GameRecord(_positions.ToArray(), _ownSide, ending?.Reason ?? string.Empty);
    }

    private static GamePosition? FindLast(GamePosition before, IReadOnlyList<int> squares)
    {
        foreach (var next in FindNext(before))
            if (Enumerable.Range(0, 64).All(square => next.Position[square] == squares[square]))
                return next;
        return null;
    }

    /// <summary> What one move can lead to. </summary>
    private static IEnumerable<GamePosition> FindNext(GamePosition before)
    {
        if (before.Position is ChessPosition chess)
            return chess.FindLegalMoves().Select(move =>
            {
                var next = new ChessPosition(chess);
                next.TryMove(move, out _);
                return new GamePosition(before.MoveCount + 1, next, next.QuietMoves);
            });
        if (before.Position is not CheckersPosition checkers)
            return [];

        var moves = new CheckersMove[CheckersPosition.MaximumMoves];
        return moves.Take(checkers.FindMoves(moves))
            .Select(move => new GamePosition(before.MoveCount + 1, checkers.Move(move), CheckersEngine.CountQuiet(checkers, move, before.QuietMoves)));
    }
}
