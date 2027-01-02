using System.Threading;

namespace Dellow.Services.BoardGames;

public enum GameResult
{
    /// <summary> The game stopped before the board decided it, for example because somebody gave up. </summary>
    Open,
    Won,
    Lost,
    Drawn
}

public enum MoveQuality
{
    Good,
    SmallMistake,
    Mistake,
    BigMistake
}

/// <summary> A move of a game that is over, and what would have been better. </summary>
/// <param name="Number"> As players count: both sides make one move with each number. </param>
/// <param name="Position"> The board before it. </param>
/// <param name="Played"> Describes the move that was made. </param>
/// <param name="Best"> The best move there. </param>
/// <param name="Reply"> The best answer to the move, or null if the game was over. </param>
/// <param name="Before"> How likely the user was to win before the move, from 0 to 1. </param>
/// <param name="After"> The same after it. </param>
/// <param name="Taken"> What was taken, such as "knight" or "2 pieces", or empty. </param>
public sealed record ReviewedMove(int Number, bool IsOwn, IBoardPosition Position, BoardHint Played, BoardHint Best, BoardHint? Reply, float Before, float After,
    string Taken)
{
    private const float SmallMistake = 0.07f;
    private const float Mistake = 0.14f;
    private const float BigMistake = 0.24f;

    public bool IsBest { get; } = Played.From == Best.From && Played.Promotion == Best.Promotion && Played.Path.SequenceEqual(Best.Path);

    /// <summary> How much of the chance to win the side that moved gave away. </summary>
    public float Loss
        => IsBest ? 0f : Math.Max(0f, IsOwn ? Before - After : After - Before);

    public MoveQuality Quality
        => Loss switch
        {
            >= BigMistake => MoveQuality.BigMistake,
            >= Mistake => MoveQuality.Mistake,
            >= SmallMistake => MoveQuality.SmallMistake,
            _ => MoveQuality.Good
        };
}

/// <summary> Looks at every move of a game that is over. </summary>
/// <param name="HowItEnded"> Such as "by checkmate", or empty. </param>
public sealed record GameReview(IReadOnlyList<ReviewedMove> Moves, GameResult Result, string HowItEnded, bool IsChess, bool IsWhole)
{
    private const int OpeningMoves = 10;

    /// <summary> Finds the best move in a position. </summary>
    /// <param name="earlier"> The positions of the game, the one on the board last. </param>
    public delegate BoardHint? Finder(SlappyBoard board, IReadOnlyList<IBoardPosition> earlier);

    /// <param name="report"> Is told how many positions are done. </param>
    public static GameReview Create(GameRecord game, Finder find, Action<int> report, CancellationToken token)
    {
        var positions = game.Positions;
        var all = positions.Select(entry => entry.Position).ToArray();
        var hints = new BoardHint?[positions.Count];
        var chances = new float[positions.Count];
        for (var index = 0; index < positions.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var (moveCount, position, quietMoves) = positions[index];
            var board = new SlappyBoard(SlappyBoardState.Playing, position, game.OwnSide, 0, moveCount, quietMoves);
            hints[index] = CountMoves(position) == 0 ? null : find(board, all[..(index + 1)]);
            var chance = hints[index]?.WinChance ?? (position is ChessPosition { IsCheck: false } ? 0.5f : 0f);
            chances[index] = board.IsOwnTurn ? chance : 1f - chance;
            report(index + 1);
        }

        var moves = new List<ReviewedMove>();
        for (var index = 0; index + 1 < positions.Count; index++)
            // Both may have moved between two looks at the board.
            if (positions[index].MoveCount + 1 == positions[index + 1].MoveCount && hints[index] is { } best
                && DescribePlayed(all[..(index + 1)], all[index + 1], all[index].Side == game.OwnSide) is var (played, taken))
                moves.Add(new ReviewedMove(positions[index].MoveCount / 2 + 1, all[index].Side == game.OwnSide, all[index], played, best, hints[index + 1],
                    chances[index], chances[index + 1], taken));

        var (result, how) = FindResult(game);
        return new GameReview(moves, result, how, all[0] is ChessPosition, positions[0].MoveCount == 0);
    }

    private static int CountMoves(IBoardPosition position)
        => position switch
        {
            ChessPosition chess => chess.FindLegalMoves().Count,
            CheckersPosition checkers => checkers.FindMoves(new CheckersMove[CheckersPosition.MaximumMoves]),
            _ => 0
        };

    private static (BoardHint Played, string Taken)? DescribePlayed(IReadOnlyList<IBoardPosition> earlier, IBoardPosition next, bool isOwn)
    {
        if (earlier[^1] is ChessPosition chess)
        {
            foreach (var move in chess.FindLegalMoves())
            {
                var after = new ChessPosition(chess);
                after.TryMove(move, out _);
                if (after.Key != next.Key)
                    continue;

                var isPassing = Math.Abs(chess[move.From]) == ChessPosition.Pawn && chess[move.To] == 0 && (move.From & 7) != (move.To & 7);
                return (BoardHint.Describe(chess, new ChessHint(move, 0, null, 0), earlier, isOwn ? HintFor.Own : HintFor.Other),
                    isPassing ? "pawn" : chess[move.To] == 0 ? string.Empty : BoardHint.GetChessName(chess[move.To]));
            }

            return null;
        }

        if (earlier[^1] is not CheckersPosition checkers)
            return null;

        var moves = new CheckersMove[CheckersPosition.MaximumMoves];
        foreach (var move in moves.Take(checkers.FindMoves(moves)))
            if (checkers.Move(move).Key == next.Key)
            {
                var taken = BitOperations.PopCount(move.Takes);
                return (BoardHint.Describe(checkers, new CheckersHint(move, 0, null, 0), isOwn ? HintFor.Own : HintFor.Other), taken switch { 0 => string.Empty, 1 => "piece", _ => $"{taken} pieces" });
            }

        return null;
    }

    private static (GameResult Result, string How) FindResult(GameRecord game)
    {
        var last = game.Positions[^1];
        if (CountMoves(last.Position) == 0)
        {
            if (last.Position is ChessPosition { IsCheck: false })
                return (GameResult.Drawn, "because there was no move left");
            var hasLost = last.Position.Side == game.OwnSide;
            return (hasLost ? GameResult.Lost : GameResult.Won,
                last.Position is ChessPosition ? "by checkmate" : $"because {(hasLost ? "you" : "they")} had no move left");
        }

        if (game.Positions.Count(entry => entry.Position.Key == last.Position.Key) >= 3)
            return (GameResult.Drawn, "because the same position came up three times");
        if (last is { Position: ChessPosition, QuietMoves: >= 100 })
            return (GameResult.Drawn, "because nothing was taken for 50 moves");
        if (last.Position is ChessPosition chess && IsTooLittle(chess))
            return (GameResult.Drawn, "because nobody had enough pieces left for a checkmate");
        return game.Reason.Contains("draw", StringComparison.OrdinalIgnoreCase) ? (GameResult.Drawn, string.Empty) : (GameResult.Open, string.Empty);
    }

    private static bool IsTooLittle(ChessPosition position)
    {
        var others = position.Squares.ToArray().Select(Math.Abs).Where(piece => piece is not 0 and not ChessPosition.King).ToArray();
        return others is [] or [ChessPosition.Knight or ChessPosition.Bishop];
    }

    /// <summary> How close the moves of a side were to the best ones, from 0 to 1. Uses the formula that the website Lichess made public. </summary>
    public float GetAccuracy(bool isOwn)
    {
        var moves = Moves.Where(move => move.IsOwn == isOwn).ToArray();
        return moves.Length == 0 ? 1f : Math.Clamp((103.1668f * MathF.Exp(-4.354f * moves.Average(move => move.Loss)) - 3.1669f) / 100f, 0f, 1f);
    }

    public int Count(bool isOwn, MoveQuality quality)
        => Moves.Count(move => move.IsOwn == isOwn && move.Quality == quality);

    /// <summary> The part of the game: 0 for the beginning, 1 for the middle and 2 for the end. </summary>
    public int GetPart(ReviewedMove move)
        => Enumerable.Range(0, 64).Count(square => move.Position[square] != 0) <= (IsChess ? 12 : 8) ? 2 : move.Number <= OpeningMoves ? 0 : 1;
}
