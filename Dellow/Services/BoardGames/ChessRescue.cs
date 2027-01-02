using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary> An answer after which a lost game is a draw. </summary>
/// <param name="Answer"> What the other side must not play. </param>
/// <param name="IsStalemate"> Whether it is a draw at once, because there is no move left. </param>
public sealed record DrawTrap(ChessMove Answer, bool IsStalemate);

/// <summary>
/// Chooses moves in a lost game. Against the best answers all of them lose, so this looks for the one after which the answers that
/// seem good are mistakes, such as a stalemate.
/// </summary>
internal static class ChessRescue
{
    /// <summary> Finds the best moves of a game, the very best one first. </summary>
    /// <param name="count"> How many of them. </param>
    internal delegate List<ChessLine> Search(ChessHistory game, int count, TimeSpan time);

    /// <summary> The part of the time to find out whether the game is lost at all. </summary>
    internal const double FirstLook = 0.12;
    private const double MovesLook = 0.34;
    private const double AnswersLook = 0.4;
    private const double TrapLook = 0.08;
    private const double LastLook = 0.06;

    /// <summary> From here on, a game counts as lost, in hundredths of a pawn. </summary>
    private const int Losing = -550;
    /// <summary> Up to here, the other side has given its win away. </summary>
    private const int Saved = -60;
    private const int LineCount = 8;
    private const int MostTraps = 3;
    /// <summary> How often the other side plays what looks good, and does not look any further. </summary>
    private const double Carelessness = 0.6;
    /// <summary> How easily somebody takes something that does not look like the best, in hundredths of a pawn. </summary>
    private const double Doubt = 100;
    /// <summary> How much more of a point a stalemate trap has to bring than the best move. In test games, less than that did not help. </summary>
    private const double ClearlyForStalemate = 0.05;
    private const double Clearly = 0.1;
    /// <summary> A loss that is certain has at least this value, and chances up to this one that the other side still fails. </summary>
    private const int CertainLoss = 1500;
    private const double LongestLoss = 0.05;
    /// <summary> How likely an answer has to be, so that it is worth to be told. </summary>
    private const double LikelyTrap = 0.15;
    /// <summary> How likely a stalemate has to be, so that its move is compared with the best ones. </summary>
    private const double PossibleStalemate = 0.03;

    private readonly record struct Outcome(double Points, DrawTrap? Trap);

    /// <returns> Null if the game is not lost. </returns>
    public static ChessHint? Find(ChessHistory game, Search search, TimeSpan time, SearchMemory memory, CancellationToken token)
    {
        var position = game.Position;
        var moves = position.FindLegalMoves();
        if (moves.Count < 2 || search(game, 1, time * FirstLook) is not [var first, ..] || first.Value > Losing)
            return null;

        var lines = search(game, LineCount, time * MovesLook);
        if (lines.Count == 0)
            return null;
        // There is a way out. The best move is the one that forces it.
        if (lines[0].Value > Losing)
            return lines[0].ToHint();

        var choices = lines.Select(line => line.Moves[0]).ToList();
        choices.AddRange(moves.Except(choices).Select(move => (Move: move, Chance: GetStalemateChance(game.GoOn(move).Position, memory, token)))
            .Where(item => item.Chance > PossibleStalemate).OrderByDescending(item => item.Chance).Take(MostTraps).Select(item => item.Move).ToList());
        var timeForEach = time * AnswersLook / choices.Count;
        var outcomes = choices.Select(move => GetOutcome(game.GoOn(move), search, timeForEach, memory, token)).ToList();
        var best = lines[0].ToHint() with { Trap = outcomes[0].Trap };
        // Without a trap, the best move holds out longest, which gives the other side the most time to go wrong.
        var chosen = Enumerable.Range(0, choices.Count).MaxBy(index => index == 0 || outcomes[index].Trap != null ? outcomes[index].Points : 0);
        if (chosen == 0 || outcomes[chosen].Trap is not { } trap
            || outcomes[chosen].Points < outcomes[0].Points + (trap.IsStalemate ? ClearlyForStalemate : Clearly))
            return best;

        // The answers were only looked at for a moment, so the trap is checked once more.
        var after = game.GoOn(choices[chosen]);
        if (!trap.IsStalemate
            && (search(after.GoOn(trap.Answer), 1, time * TrapLook) is not [var saved, ..] || saved.Value < Saved))
            return best;

        // For what the hint says about it.
        if (search(after, 1, time * LastLook) is not [var answer, ..])
            return best;

        return new ChessHint(choices[chosen], -answer.Score, answer.MateIn switch
        {
            null => null,
            > 0 and var theirs => -theirs,
            // The move itself counts as well.
            var ours => 1 - ours
        }, answer.Depth + 1)
        {
            BestScore = Math.Max(-answer.Value, lines[0].Value),
            Line = [choices[chosen], ..answer.Moves],
            Trap = trap,
            IsForDraw = true
        };
    }

    /// <summary> How a move turns out on average, from 0 for a loss to 1 for a win. </summary>
    /// <param name="after"> The game after the move. </param>
    private static Outcome GetOutcome(ChessHistory after, Search search, TimeSpan time, SearchMemory memory, CancellationToken token)
    {
        var looks = Weigh(after.Position, memory, token);
        if (looks.Count == 0)
            return new Outcome(after.Position.IsCheck ? 1 : 0.5, null);

        var answers = search(after, looks.Count, time).ToDictionary(line => line.Moves[0], line => -line.Value);
        var (sum, weights, worst) = (0.0, 0.0, 1.0);
        (ChessMove Move, double Weight)? trap = null;
        foreach (var (move, weight) in looks)
        {
            // In a very short time, not every answer was looked at.
            if (!answers.TryGetValue(move, out var value))
                continue;

            var chance = GetChance(value);
            sum += chance * weight;
            weights += weight;
            worst = Math.Min(worst, chance);
            if (value >= Saved && weight > (trap?.Weight ?? 0))
                trap = (move, weight);
        }

        if (weights <= 0)
            return default;

        // Without a good answer, it is no trap.
        var isTrap = worst < 0.4 && trap?.Weight >= LikelyTrap * looks.Sum(look => look.Weight);
        return new Outcome(Carelessness * sum / weights + (1 - Carelessness) * worst,
            isTrap ? new DrawTrap(trap!.Value.Move, IsStalemate(after.Position, trap.Value.Move)) : null);
    }

    /// <summary> How likely a game is saved, by its value. Even a certain loss takes the other side some moves that have to be right. </summary>
    private static double GetChance(int value)
        => value <= -CertainLoss
            ? LongestLoss * Math.Clamp((2 * CertainLoss + value) / 40.0, 0, 25) / 25
            : LongestLoss + (1 - LongestLoss) / (1 + Math.Pow(10, -value / 400.0));

    /// <summary> How likely the other side plays each answer if it does not notice a stalemate. </summary>
    private static List<(ChessMove Move, double Weight)> Weigh(ChessPosition position, SearchMemory memory, CancellationToken token)
    {
        var looks = ChessEngine.LookLikePerson(position, memory, token);
        if (looks.Count == 0)
            return [];

        var best = looks.Max(look => look.Looks);
        return looks.ConvertAll(look => (look.Move, Math.Exp((look.Looks - best) / Doubt)));
    }

    private static double GetStalemateChance(ChessPosition position, SearchMemory memory, CancellationToken token)
    {
        // Looking for it first is much faster.
        var found = position.FindLegalMoves().Where(move => IsStalemate(position, move)).ToHashSet();
        if (found.Count == 0)
            return 0;

        var looks = Weigh(position, memory, token);
        return looks.Where(look => found.Contains(look.Move)).Sum(look => look.Weight) / looks.Sum(look => look.Weight);
    }

    private static bool IsStalemate(ChessPosition position, ChessMove move)
    {
        var next = new ChessPosition(position);
        next.TryMove(move, out _);
        return !next.IsCheck && next.FindLegalMoves().Count == 0;
    }

    /// <summary> Finds the best moves without Stockfish. </summary>
    public static List<ChessLine> SearchAlone(ChessHistory game, int count, TimeSpan time, SearchMemory memory, CancellationToken token)
    {
        var earlier = game.GetKeys();
        if (ChessEngine.FindBestMove(game.Position, earlier, time, memory, token) is not { } best)
            return [];

        var first = new ChessLine(best.Line, best.Score, best.MateIn, best.Depth);
        return count == 1 ? [first]
            : [first, ..ChessEngine.LookAtAll(game.Position, earlier, memory, token).Where(item => item.Move != best.Move)
                .OrderByDescending(item => item.Seen.Value).Take(count - 1)
                // The short look can like a move more than the long one did.
                .Select(item => new ChessLine([item.Move], (int)Math.Min(item.Seen.Value, first.Value), null, 0))];
    }
}
