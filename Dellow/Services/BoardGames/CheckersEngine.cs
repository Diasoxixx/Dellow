using System.Diagnostics;
using System.Numerics;
using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary> The best move that was found in checkers. </summary>
/// <param name="Score"> How good the position is for the side that moves. A man is worth 100. </param>
/// <param name="WinIn"> In how many own moves this side wins, or below zero, in how many it loses. Null if that is open. </param>
public sealed record CheckersHint(CheckersMove Move, int Score, int? WinIn, int Depth)
{
    /// <summary> The score of the best move, if this one was chosen for another reason. </summary>
    public int BestScore { get; init; } = Score;

    /// <summary> Whether it can be a bad move, which was chosen to play like a beginner. </summary>
    public bool IsCareless { get; init; }
}

/// <summary> Looks for the best next move in checkers. An instance is for one search only. </summary>
public sealed class CheckersEngine
{
    private const int MaximumDepth = 60;
    private const int MaximumPly = 100;
    /// <summary> After so many moves of kings in a row without taking anything, it is a draw. </summary>
    private const int MaximumQuietMoves = 80;
    /// <summary> The part of the time in which the best move is looked for. The rest is for traps. </summary>
    private const double FirstLook = 0.5;
    private const int Winning = 150;
    /// <summary> How far ahead all moves are compared to play like a beginner. </summary>
    private const int ShortDepth = 5;

    private readonly HashSet<ulong> _earlier;
    private TimeSpan _time;
    private readonly SearchMemory _memory;
    private readonly CheckersEndings? _endings;
    private readonly CheckersPatterns? _patterns;
    private readonly CancellationToken _token;
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly ulong[] _line = new ulong[MaximumPly + 1];
    /// <summary> The moves of each step of the line that is looked at. They would be too large for the stack. </summary>
    private readonly CheckersMove[]?[] _moves = new CheckersMove[MaximumPly + 1][];
    /// <summary> How often a quiet move was good enough in another line. Such a move is looked at early. </summary>
    private readonly int[] _history = new int[2 * 64 * 64];
    /// <summary> The last quiet moves that were good enough at each step. </summary>
    private readonly int[] _quietBest = new int[MaximumPly + 1];
    private long _nodes;
    private bool _canStop;
    private int _best;

    private CheckersEngine(CheckersPosition position, IEnumerable<ulong> earlier, TimeSpan time, SearchMemory memory, CancellationToken token)
    {
        _earlier = earlier.ToHashSet();
        _earlier.Remove(position.Key);
        _time = time;
        _memory = memory;
        _endings = CheckersEndings.Find(position);
        _patterns = CheckersPatterns.For(position.Rules);
        // Whether a position was on the board already is part of the scores in it, and that changes with each move.
        _memory.Clear();
        _token = token;
    }

    /// <summary> Finds the best move, or null if there is none. </summary>
    /// <param name="style"> With an attack, a part of the time is used to look for traps. </param>
    /// <param name="quietMoves"> How many moves of kings in a row took nothing. </param>
    /// <param name="earlier"> The keys of positions that were on the board already, because the same one three times is a draw. </param>
    public static CheckersHint? FindBestMove(CheckersPosition position, PlayStyle style, int quietMoves, IEnumerable<ulong> earlier, TimeSpan time,
        SearchMemory memory, CancellationToken token)
    {
        var moves = new CheckersMove[CheckersPosition.MaximumMoves];
        var count = position.FindMoves(moves);
        if (count == 0)
            return null;
        if (style == PlayStyle.Beginner && count > 1)
            return FindCareless(position, quietMoves, earlier.ToList(), moves[..count], time, memory, token);
        if (CheckersEndings.Find(position)?.FindBestMove(position, moves[..count], earlier) is { } known)
            return known;
        if (style == PlayStyle.Normal || count == 1)
            return new CheckersEngine(position, earlier, time, memory, token).Run(position, quietMoves, moves[..count]);

        var engine = new CheckersEngine(position, earlier, time * FirstLook, memory, token);
        var best = engine.Run(position, quietMoves, moves[..count]);
        engine._time = time;
        // A win or a loss that is certain is played out in the shortest or longest way.
        return best.WinIn != null ? best : engine.FindTrap(position, quietMoves, moves[..count], best, style);
    }

    private static CheckersHint FindCareless(CheckersPosition position, int quietMoves, List<ulong> earlier, CheckersMove[] moves, TimeSpan time,
        SearchMemory memory, CancellationToken token)
    {
        var best = new CheckersEngine(position, earlier, time * FirstLook, memory, token).Run(position, quietMoves, moves);
        var engine = new CheckersEngine(position, earlier, time * (1 - FirstLook), memory, token);
        engine._line[0] = position.Key;
        var (scores, reached) = (new int[moves.Length], 0);
        try
        {
            // Mostly this only takes a moment, but not with many kings that go far.
            for (var depth = 1; depth <= ShortDepth; depth++)
            {
                scores = moves.Select(move => -engine.Search(position.Move(move), CountQuiet(position, move, quietMoves), depth, 1, -WinScore.Infinite, WinScore.Infinite))
                    .ToArray();
                reached = depth;
                engine._canStop = true;
            }
        }
        catch (OutOfTimeException)
        {
            // The last round that was finished counts.
        }

        token.ThrowIfCancellationRequested();
        var chosen = Beginner.Choose(moves.Select((move, index) => new SeenMove(-engine.Evaluate(position.Move(move)), Beginner.GetValue(scores[index]))).ToList(), Random.Shared);
        var winIn = WinScore.GetMoves(scores[chosen]);
        var score = Beginner.GetScore(scores[chosen], winIn);
        return moves[chosen] == best.Move ? best : new CheckersHint(moves[chosen], score, winIn, reached + 1)
        {
            BestScore = Math.Max(Beginner.GetScore(best.Score, best.WinIn), score),
            IsCareless = true
        };
    }

    /// <summary> Looks for a move that is almost as good as the best one, and to which it is hard to find a good answer. </summary>
    private CheckersHint FindTrap(CheckersPosition position, int quietMoves, CheckersMove[] moves, CheckersHint best, PlayStyle style)
    {
        // Without the limits, many small gifts in a row would lose the game against somebody good, or lead to a draw.
        var least = best.Score > Winning
            ? Math.Max(best.Score - 40, Winning)
            : Math.Max(best.Score - (style == PlayStyle.AllOut ? 40 : 20), style == PlayStyle.AllOut ? -40 : -15);
        var result = best;
        var answers = new CheckersMove[CheckersPosition.MaximumMoves];
        try
        {
            for (var depth = Math.Min(4, best.Depth); depth < best.Depth; depth++)
            {
                CheckersHint? found = null;
                var most = double.NegativeInfinity;
                foreach (var move in moves)
                {
                    var next = position.Move(move);
                    var nextQuiet = CountQuiet(position, move, quietMoves);
                    var isBest = move == best.Move;
                    var score = -Search(next, nextQuiet, depth, 1, -WinScore.Infinite, -least + 1);
                    if (score < least && !isBest || !isBest && best.Score > 0 && WasThere(next.Key, nextQuiet, 1))
                        continue;

                    _line[1] = next.Key;
                    var chances = new List<(double, double)>();
                    var count = next.FindMoves(answers);
                    for (var index = 0; index < count; index++)
                    {
                        var after = next.Move(answers[index]);
                        var afterQuiet = CountQuiet(next, answers[index], nextQuiet);
                        // Without looking ahead, it only sees what can be taken right away, as most people do.
                        chances.Add((GetValue(-Search(after, afterQuiet, 0, 2, -WinScore.Infinite, WinScore.Infinite)),
                            GetValue(-Search(after, afterQuiet, depth - 1, 2, -WinScore.Infinite, WinScore.Infinite))));
                    }

                    var chance = Traps.GetChance(chances);
                    if (chance > most)
                        (most, found) = (chance, new CheckersHint(move, score, WinScore.GetMoves(score), depth + 1) { BestScore = best.Score });
                }

                result = found ?? result;
            }
        }
        catch (OutOfTimeException)
        {
            // The last round that was finished counts.
        }

        _token.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary> A win counts for more than any number of pieces, and the sooner it comes, the better. </summary>
    private static double GetValue(int score)
        => WinScore.GetMoves(score) switch
        {
            > 0 and var moves => 1500 - Math.Min(500, 20 * moves),
            <= 0 and var moves => -1500 + Math.Min(500, -20 * moves),
            _ => Math.Clamp(score, -1000, 1000)
        };

    /// <summary> How many moves of kings in a row took nothing, with this move. </summary>
    internal static int CountQuiet(CheckersPosition position, CheckersMove move, int quietMoves)
        => move.Takes == 0 && (position.Kings >> move.From & 1) != 0 ? quietMoves + 1 : 0;

    private CheckersHint Run(CheckersPosition position, int quietMoves, CheckersMove[] moves)
    {
        var hint = new CheckersHint(moves[0], 0, null, 0);
        try
        {
            for (var depth = 1; depth <= MaximumDepth; depth++)
            {
                var score = Search(position, quietMoves, depth, 0, -WinScore.Infinite, WinScore.Infinite);
                hint = new CheckersHint(moves[_best], score, WinScore.GetMoves(score), depth);
                // The first round always ends, so that there is a move in any case.
                _canStop = true;
                if (moves.Length == 1 && depth >= 6 || hint.WinIn is { } win && depth >= Math.Abs(win) * 2
                    || Stopwatch.GetElapsedTime(_start) > _time * 0.6)
                    break;
            }
        }
        catch (OutOfTimeException)
        {
            // The last round that was finished counts.
        }

        _token.ThrowIfCancellationRequested();
        return hint;
    }

    private void CountNode()
    {
        if ((++_nodes & 1023) != 0)
            return;
        if (_token.IsCancellationRequested || _canStop && Stopwatch.GetElapsedTime(_start) > _time)
            throw new OutOfTimeException();
    }

    private int Search(CheckersPosition position, int quietMoves, int depth, int ply, int alpha, int beta)
    {
        CountNode();
        var key = position.Key;
        if (ply > 0)
        {
            if (quietMoves >= MaximumQuietMoves || WasThere(key, quietMoves, ply))
                return 0;

            // Nothing is better than a win that was found already and is shorter.
            alpha = Math.Max(alpha, -WinScore.Win + ply);
            beta = Math.Min(beta, WinScore.Win - ply - 1);
            if (alpha >= beta)
                return alpha;

            // Where it is known how the game ends, nothing has to be looked at, unless there are too few moves left for a win.
            if (_endings != null && _endings.TryFind(position, out var steps) && quietMoves + Math.Abs(steps ?? 0) <= MaximumQuietMoves)
                return steps switch
                {
                    null => 0,
                    > 0 and var left => WinScore.Win - ply - left,
                    var left => -WinScore.Win + ply - left.Value
                };
        }

        Span<CheckersMove> moves = _moves[ply] ??= new CheckersMove[CheckersPosition.MaximumMoves];
        moves = moves[..position.FindMoves(moves)];
        if (moves.Length == 0)
            return -WinScore.Win + ply;
        if (ply >= MaximumPly)
            return Evaluate(position);

        // It plays on until nothing can be taken anymore, so that no piece is lost right after the last move that was looked at.
        if (depth <= 0)
        {
            if (moves[0].Takes == 0)
                return Evaluate(position);
            if (position.Rules.HasFlag(CheckersRules.TakingIsFree))
            {
                alpha = Math.Max(alpha, Evaluate(position));
                if (alpha >= beta)
                    return alpha;

                // Those that take something come first.
                var taking = 0;
                while (taking < moves.Length && moves[taking].Takes != 0)
                    taking++;
                moves = moves[..taking];
            }

            return SearchTaking(position, moves, ply, alpha, beta);
        }

        _line[ply] = key;
        ref var entry = ref _memory[key];
        var known = entry.Key == key ? entry : default;
        if (ply > 0 && known.Bound != ScoreBound.None && known.Depth >= depth)
        {
            var score = WinScore.FromMemory(known.Score, ply);
            if (known.Bound == ScoreBound.Exact || known.Bound == ScoreBound.AtLeast && score >= beta
                || known.Bound == ScoreBound.AtMost && score <= alpha)
                return score;
        }

        // The only move is followed one step further, because it costs nothing.
        if (moves.Length == 1 && ply > 0)
            depth++;

        // The moves are always found in the same order, so a number is enough to know one again.
        var knownMove = known.Bound != ScoreBound.None && known.Move < moves.Length ? known.Move : 0;
        var first = alpha;
        var best = -WinScore.Infinite;
        var bestMove = 0;
        Span<int> ranks = stackalloc int[moves.Length];
        var hasRanks = false;
        for (var turn = 0; turn < moves.Length; turn++)
        {
            var index = knownMove;
            if (turn > 0)
            {
                // Often the first move is enough, and the others need no order then.
                if (!hasRanks)
                {
                    RankMoves(position, moves, ranks, ply);
                    ranks[knownMove] = int.MinValue;
                    hasRanks = true;
                }

                index = 0;
                for (var other = 1; other < ranks.Length; other++)
                    if (ranks[other] > ranks[index])
                        index = other;
                ranks[index] = int.MinValue;
            }

            var move = moves[index];
            var isQuiet = move.Takes == 0 && (position.Kings >> move.From & 1) != 0;
            var next = position.Move(move);
            var nextQuiet = isQuiet ? quietMoves + 1 : 0;
            int score;
            if (turn == 0)
                score = -Search(next, nextQuiet, depth - 1, ply + 1, -beta, -alpha);
            else
            {
                // Later moves are seldom the best, so a short look comes first.
                var less = depth < 3 || turn < 2 || move.Takes != 0 || move.Crowns ? 0 : depth >= 5 && turn >= 5 ? 1 + depth / 5 : 1;
                score = -Search(next, nextQuiet, depth - 1 - less, ply + 1, -alpha - 1, -alpha);
                if (score > alpha && (less > 0 || score < beta))
                    score = -Search(next, nextQuiet, depth - 1, ply + 1, -beta, -alpha);
            }

            if (score > best)
            {
                (best, bestMove) = (score, index);
                if (ply == 0)
                    _best = index;
            }

            alpha = Math.Max(alpha, score);
            if (alpha < beta)
                continue;

            if (move.Takes == 0)
            {
                var number = GetNumber(position, move);
                _quietBest[ply] = number;
                _history[number] = Math.Min(_history[number] + depth * depth, 1 << 24);
            }

            break;
        }

        entry = new SearchMemory.Entry(key, (ushort)bestMove, (short)WinScore.ToMemory(best, ply), (sbyte)Math.Min(depth, sbyte.MaxValue),
            best >= beta ? ScoreBound.AtLeast : best > first ? ScoreBound.Exact : ScoreBound.AtMost);
        return best;
    }

    private static int GetNumber(CheckersPosition position, CheckersMove move)
        => (position.Side > 0 ? 0 : 1 << 12) | move.From << 6 | move.To;

    /// <summary> The better a move looks, the higher its number. </summary>
    private void RankMoves(CheckersPosition position, Span<CheckersMove> moves, Span<int> ranks, int ply)
    {
        for (var index = 0; index < moves.Length; index++)
        {
            var move = moves[index];
            if (move.Takes != 0)
                ranks[index] = (1 << 28) + BitOperations.PopCount(move.Takes) * 2 + BitOperations.PopCount(move.Takes & position.Kings);
            else if (move.Crowns)
                ranks[index] = 1 << 27;
            else
            {
                var number = GetNumber(position, move);
                ranks[index] = number == _quietBest[ply] ? 1 << 26 : _history[number];
            }
        }
    }

    private int SearchTaking(CheckersPosition position, Span<CheckersMove> moves, int ply, int alpha, int beta)
    {
        // Where nobody has to take, alpha is already at least what the position is worth without it.
        var best = position.Rules.HasFlag(CheckersRules.TakingIsFree) ? alpha : -WinScore.Infinite;
        foreach (var move in moves)
        {
            var score = -Search(position.Move(move), 0, 0, ply + 1, -beta, -alpha);
            best = Math.Max(best, score);
            alpha = Math.Max(alpha, score);
            if (alpha >= beta)
                break;
        }

        return best;
    }

    private bool WasThere(ulong key, int quietMoves, int ply)
    {
        if (quietMoves == 0)
            return false;
        if (_earlier.Contains(key))
            return true;

        for (var index = ply - 2; index >= 0 && index >= ply - quietMoves; index -= 2)
            if (_line[index] == key)
                return true;
        return false;
    }

    /// <summary> How good the position looks for the side that moves, without looking ahead. </summary>
    private int Evaluate(CheckersPosition position)
    {
        var values = CheckersValues.For(position.Rules);
        var (early, late) = (0, 0);
        AddValues(values, position.Own, position.Kings, position.Side, 1, ref early, ref late);
        AddValues(values, position.Other, position.Kings, -position.Side, -1, ref early, ref late);
        _patterns?.AddValues(position.Own & ~position.Kings, position.Other & ~position.Kings, position.Side, ref early, ref late);
        var count = BitOperations.PopCount(position.Own | position.Other);
        var fullness = Math.Clamp(count - 4, 0, 16);
        var result = (early * fullness + late * (16 - fullness)) / 16;
        // Whoever has more wins sooner by changing piece for piece.
        return result + result * (24 - count) / 150;
    }

    private static void AddValues(ReadOnlySpan<short> values, ulong pieces, ulong kings, int side, int sign, ref int early, ref int late)
    {
        // Each side sees the board from its own end.
        var turn = side > 0 ? 0 : 63;
        for (var rest = pieces; rest != 0; rest &= rest - 1)
        {
            var square = BitOperations.TrailingZeroCount(rest);
            var place = (square ^ turn) >> 1;
            if ((kings >> square & 1) != 0)
                place += CheckersValues.KingPart;
            early += sign * values[place];
            late += sign * values[place + CheckersValues.LatePart];
        }
    }
}
