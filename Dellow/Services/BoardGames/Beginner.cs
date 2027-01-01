using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary> A move as somebody sees it who does not look ahead, and how good it really is, both in hundredths of a pawn or man. </summary>
internal readonly record struct SeenMove(double Looks, double Value);

/// <summary>
/// Plays badly on purpose, like a person who just learned the game: it often does not see what the other side can do after a move,
/// so it gives pieces away and misses chances, but it still wants to take things and to win.
/// </summary>
internal static class Beginner
{
    /// <summary> How often it sees what comes after a move. </summary>
    private const double Attention = 0.6;
    /// <summary> How far off its feeling for a move is. </summary>
    private const double Doubt = 55;
    /// <summary> The part of the time for the best move, and again for the answer to the move that is made. Both are only to tell how the game stands. </summary>
    private const double LookShare = 0.4;
    /// <summary> How much a win or a loss counts that is certain. </summary>
    private const int Certain = 1500;

    /// <summary> Chooses the place of a move in the list. </summary>
    public static int Choose(IReadOnlyList<SeenMove> moves, Random random)
        => Enumerable.Range(0, moves.Count).MaxBy(index =>
            (random.NextDouble() < Attention ? moves[index].Value : moves[index].Looks) + GetDoubt(random) * Doubt);

    /// <summary> Mostly between -1 and 1, and seldom further away. </summary>
    private static double GetDoubt(Random random)
        => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(Math.Tau * random.NextDouble());

    /// <summary> Finds a move in chess, or null if there is none. </summary>
    /// <param name="earlier"> The keys of positions that were on the board already. </param>
    /// <param name="findBest"> Finds the best move in a time, now or after a move. </param>
    public static ChessHint? FindMove(ChessPosition position, IReadOnlyCollection<ulong> earlier, Func<ChessMove?, TimeSpan, ChessHint?> findBest,
        TimeSpan time, SearchMemory memory, Random random, CancellationToken token)
    {
        if (findBest(null, time * LookShare) is not { } best)
            return null;

        var moves = ChessEngine.LookAtAll(position, earlier, memory, token);
        var move = moves[Choose(moves.Select(seen => seen.Seen).ToList(), random)].Move;
        if (move == best.Move)
            return best;

        var next = new ChessPosition(position);
        next.TryMove(move, out _);
        var bestScore = GetScore(best.Score, best.MateIn);
        if (next.FindLegalMoves().Count == 0)
            return next.IsCheck
                ? new ChessHint(move, Certain, 1, 1)
                : new ChessHint(move, 0, null, 1) { BestScore = Math.Max(0, bestScore), IsCareless = true };

        var answer = findBest(move, time * LookShare)!;
        var score = -GetScore(answer.Score, answer.MateIn);
        int? mateIn = answer.MateIn switch
        {
            null => null,
            > 0 and var theirs => -theirs,
            // The move itself counts as well.
            var ours => 1 - ours
        };
        return new ChessHint(move, score, mateIn, answer.Depth + 1)
        {
            // Two looks of different length can disagree a little.
            BestScore = Math.Max(score, bestScore),
            Line = [move, ..answer.Line],
            IsCareless = true
        };
    }

    /// <summary> The score with wins and losses in it that are certain. </summary>
    public static int GetScore(int score, int? winIn)
        => winIn switch
        {
            > 0 => Certain,
            <= 0 => -Certain,
            _ => Math.Clamp(score, -Certain, Certain)
        };

    /// <summary> The value of a move in the scores of Dellow's own searches, to compare it with others. A win that it sees is what it wants the most. </summary>
    public static int GetValue(int score)
        => WinScore.GetMoves(score) switch
        {
            > 0 and var moves => 2 * Certain - 100 * moves,
            <= 0 and var moves => -2 * Certain - 100 * moves,
            _ => Math.Clamp(score, -Certain, Certain)
        };
}
