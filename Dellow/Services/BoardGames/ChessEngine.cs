using System.Diagnostics;
using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary> The best move that was found. </summary>
/// <param name="Score"> How good the position is for the side that moves, in hundredths of a pawn. </param>
/// <param name="MateIn"> In how many own moves this side wins, or below zero, in how many it loses. Null if that is open. </param>
/// <param name="Depth"> How many moves it looked ahead, those of both sides counted. </param>
public sealed record ChessHint(ChessMove Move, int Score, int? MateIn, int Depth)
{
    /// <summary> The score of the best move, if this one was chosen for another reason. </summary>
    public int BestScore { get; init; } = Score;

    /// <summary> The move and what both sides will most likely do after it, as far as it was looked at. </summary>
    public IReadOnlyList<ChessMove> Line { get; init; } = [Move];

    /// <summary> Whether it can be a bad move, which was chosen to play like a beginner. </summary>
    public bool IsCareless { get; init; }

    /// <summary> Whether it is another move than the best one, because the game is lost and this one may still save a draw. </summary>
    public bool IsForDraw { get; init; }

    /// <summary> What the other side must not answer in a lost game, if there is something that looks good. </summary>
    public DrawTrap? Trap { get; init; }
}

/// <summary> Looks for the best next move in chess. An instance is for one search only. </summary>
public sealed class ChessEngine
{
    private const int MaximumDepth = 40;
    private const int MaximumPly = 96;
    /// <summary> How far ahead all moves are compared, which only takes a moment. </summary>
    private const int ShortDepth = 3;

    private readonly ChessPosition _position;
    private readonly HashSet<ulong> _earlier;
    private readonly TimeSpan _time;
    private readonly CancellationToken _token;
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly SearchMemory _memory;
    private readonly ChessMove[,] _quietBest = new ChessMove[MaximumPly + 1, 2];
    private readonly int[] _history = new int[2 * 64 * 64];
    private readonly ulong[] _line = new ulong[MaximumPly + 1];
    private long _nodes;
    private bool _canStop;
    private ChessMove _best;

    private ChessEngine(ChessPosition position, IEnumerable<ulong> earlier, TimeSpan time, SearchMemory memory,
        CancellationToken token)
    {
        _position = new ChessPosition(position);
        _earlier = earlier.ToHashSet();
        _earlier.Remove(position.Key);
        _time = time;
        _memory = memory;
        // Whether a position was on the board already is part of the scores in it, and that changes with each move.
        _memory.Clear();
        _token = token;
    }

    /// <summary> Finds the best move, or null if there is none. </summary>
    /// <param name="earlier"> The keys of positions that were on the board already, because the same one three times is a draw. </param>
    public static ChessHint? FindBestMove(ChessPosition position, IEnumerable<ulong> earlier, TimeSpan time, SearchMemory memory,
        CancellationToken token)
        => position.FindLegalMoves() is { Count: > 0 } moves ? new ChessEngine(position, earlier, time, memory, token).Run(moves) : null;

    /// <summary> Looks at each move for a moment. </summary>
    internal static List<(ChessMove Move, SeenMove Seen)> LookAtAll(ChessPosition position, IEnumerable<ulong> earlier, SearchMemory memory, CancellationToken token)
    {
        var engine = new ChessEngine(position, earlier, TimeSpan.Zero, memory, token);
        engine._line[0] = position.Key;
        try
        {
            return position.FindLegalMoves().Select(move => (move, engine.LookAt(move))).ToList();
        }
        catch (OutOfTimeException)
        {
            // It may take as long as it needs, so it was canceled.
            throw new OperationCanceledException(token);
        }
    }

    /// <summary> How good each move seems to somebody who sees what can be taken next, but does not think of a stalemate. </summary>
    internal static List<(ChessMove Move, int Looks)> LookLikePerson(ChessPosition position, SearchMemory memory, CancellationToken token)
    {
        var engine = new ChessEngine(position, [], TimeSpan.Zero, memory, token);
        try
        {
            return position.FindLegalMoves().ConvertAll(move =>
            {
                engine._position.TryMove(move, out var undo);
                var looks = Beginner.GetValue(-engine.SearchLoud(1, -WinScore.Infinite, WinScore.Infinite));
                engine._position.TakeBack(move, undo);
                return (move, looks);
            });
        }
        catch (OutOfTimeException)
        {
            throw new OperationCanceledException(token);
        }
    }

    private SeenMove LookAt(ChessMove move)
    {
        _position.TryMove(move, out var undo);
        var seen = new SeenMove(-Evaluate(), Beginner.GetValue(-Search(ShortDepth - 1, 1, -WinScore.Infinite, WinScore.Infinite, true)));
        _position.TakeBack(move, undo);
        return seen;
    }

    private ChessHint Run(List<ChessMove> moves)
    {
        _best = moves[0];
        var hint = new ChessHint(_best, 0, null, 0);
        try
        {
            for (var depth = 1; depth <= MaximumDepth; depth++)
            {
                var score = Search(depth, 0, -WinScore.Infinite, WinScore.Infinite, true);
                hint = new ChessHint(_best, score, WinScore.GetMoves(score), depth) { Line = ReadLine() };
                // The first round always ends, so that there is a move in any case.
                _canStop = true;
                if (moves.Count == 1 && depth >= 4 || hint.MateIn is { } mate && depth >= Math.Abs(mate) * 2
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

    /// <summary> The best moves of both sides, as they are in the memory after a round. </summary>
    private List<ChessMove> ReadLine()
    {
        var line = new List<ChessMove> { _best };
        var current = new ChessPosition(_position);
        current.TryMove(_best, out _);
        while (line.Count < ChessAttack.LookedAhead && _memory[current.Key] is { Bound: ScoreBound.Exact } entry && entry.Key == current.Key)
        {
            var move = ChessMove.FromNumber(entry.Move);
            if (!current.FindLegalMoves().Contains(move))
                break;

            line.Add(move);
            current.TryMove(move, out _);
        }

        return line;
    }

    private void CountNode()
    {
        if ((++_nodes & 1023) != 0)
            return;
        if (_token.IsCancellationRequested || _canStop && Stopwatch.GetElapsedTime(_start) > _time)
            throw new OutOfTimeException();
    }

    private int Search(int depth, int ply, int alpha, int beta, bool canSkip)
    {
        CountNode();
        if (ply > 0)
        {
            if (_position.QuietMoves >= 100 || WasThere(ply) || HasTooLittleToMate())
                return 0;

            // Nothing is better than a mate that was found already and is shorter.
            alpha = Math.Max(alpha, -WinScore.Win + ply);
            beta = Math.Min(beta, WinScore.Win - ply - 1);
            if (alpha >= beta)
                return alpha;
        }

        var isCheck = _position.IsCheck;
        if (isCheck)
            depth++;
        if (depth <= 0 || ply >= MaximumPly)
            return SearchLoud(ply, alpha, beta);

        _line[ply] = _position.Key;
        ref var entry = ref _memory[_position.Key];
        var known = entry.Key == _position.Key ? entry : default;
        if (ply > 0 && known.Bound != ScoreBound.None && known.Depth >= depth)
        {
            var score = WinScore.FromMemory(known.Score, ply);
            if (known.Bound == ScoreBound.Exact || known.Bound == ScoreBound.AtLeast && score >= beta
                || known.Bound == ScoreBound.AtMost && score <= alpha)
                return score;
        }

        // If the other side can move twice and it is still too good, this position will not come up.
        if (canSkip && !isCheck && ply > 0 && depth >= 3 && Math.Abs(beta) < WinScore.Limit && HasPieces() && Evaluate() >= beta)
        {
            var skipped = _position.Skip();
            var score = -Search(depth - 3, ply + 1, -beta, -beta + 1, false);
            _position.TakeSkipBack(skipped);
            if (score >= beta)
                return score > WinScore.Limit ? beta : score;
        }

        Span<ChessMove> moves = stackalloc ChessMove[ChessPosition.MaximumMoves];
        moves = moves[.._position.FindMoves(moves)];
        Span<int> orders = stackalloc int[moves.Length];
        for (var index = 0; index < moves.Length; index++)
            orders[index] = GetOrder(moves[index], known.Bound == ScoreBound.None ? default : ChessMove.FromNumber(known.Move), ply);

        var first = alpha;
        var best = -WinScore.Infinite;
        var bestMove = default(ChessMove);
        var tried = 0;
        for (var index = 0; index < moves.Length; index++)
        {
            var move = TakeNext(moves, orders, index);
            var isLoud = IsLoud(move);
            if (!_position.TryMove(move, out var undo))
            {
                _position.TakeBack(move, undo);
                continue;
            }

            tried++;
            int score;
            if (tried == 1)
                score = -Search(depth - 1, ply + 1, -beta, -alpha, true);
            else
            {
                // Later moves are seldom the best, so a short look comes first.
                var less = depth >= 3 && tried > 4 && !isLoud && !isCheck ? tried > 12 ? 2 : 1 : 0;
                score = -Search(depth - 1 - less, ply + 1, -alpha - 1, -alpha, true);
                if (score > alpha && less > 0)
                    score = -Search(depth - 1, ply + 1, -alpha - 1, -alpha, true);
                if (score > alpha && score < beta)
                    score = -Search(depth - 1, ply + 1, -beta, -alpha, true);
            }

            _position.TakeBack(move, undo);
            if (score > best)
            {
                (best, bestMove) = (score, move);
                if (ply == 0)
                    _best = move;
            }

            alpha = Math.Max(alpha, score);
            if (alpha < beta)
                continue;

            if (!isLoud)
                RememberQuiet(move, ply, depth);
            break;
        }

        if (tried == 0)
            return isCheck ? -WinScore.Win + ply : 0;

        entry = new SearchMemory.Entry(_position.Key, bestMove.ToNumber(), (short)WinScore.ToMemory(best, ply), (sbyte)depth,
            best >= beta ? ScoreBound.AtLeast : best > first ? ScoreBound.Exact : ScoreBound.AtMost);
        return best;
    }

    /// <summary> Plays on until nothing can be taken anymore, so that no piece is lost right after the last move that was looked at. </summary>
    private int SearchLoud(int ply, int alpha, int beta)
    {
        CountNode();
        var isCheck = ply < MaximumPly && _position.IsCheck;
        var best = -WinScore.Infinite;
        if (!isCheck)
        {
            best = Evaluate();
            if (best >= beta || ply >= MaximumPly)
                return best;

            alpha = Math.Max(alpha, best);
        }

        Span<ChessMove> moves = stackalloc ChessMove[ChessPosition.MaximumMoves];
        moves = moves[.._position.FindMoves(moves, !isCheck)];
        Span<int> orders = stackalloc int[moves.Length];
        for (var index = 0; index < moves.Length; index++)
            orders[index] = GetOrder(moves[index], default, ply);

        var standing = best;
        for (var index = 0; index < moves.Length; index++)
        {
            var move = TakeNext(moves, orders, index);
            // Even with the taken piece it would be too little.
            if (!isCheck && move.Promotion == 0 && standing + GetValue(_position[move.To]) + 200 < alpha)
                continue;

            if (_position.TryMove(move, out var undo))
            {
                var score = -SearchLoud(ply + 1, -beta, -alpha);
                best = Math.Max(best, score);
                alpha = Math.Max(alpha, score);
            }

            _position.TakeBack(move, undo);
            if (alpha >= beta)
                break;
        }

        return best == -WinScore.Infinite ? -WinScore.Win + ply : best;
    }

    private bool WasThere(int ply)
    {
        if (_earlier.Contains(_position.Key))
            return true;

        for (var index = ply - 2; index >= 0 && index >= ply - _position.QuietMoves; index -= 2)
            if (_line[index] == _position.Key)
                return true;
        return false;
    }

    private bool HasPieces()
    {
        foreach (var piece in _position.Squares)
            if (piece * _position.Side is > ChessPosition.Pawn and < ChessPosition.King)
                return true;
        return false;
    }

    private bool HasTooLittleToMate()
    {
        var small = 0;
        foreach (var piece in _position.Squares)
            switch (Math.Abs(piece))
            {
                case ChessPosition.Knight:
                case ChessPosition.Bishop:
                    if (++small > 1)
                        return false;
                    break;
                case ChessPosition.Pawn:
                case ChessPosition.Rook:
                case ChessPosition.Queen:
                    return false;
            }

        return true;
    }

    private bool IsLoud(ChessMove move)
        => _position[move.To] != 0 || move.Promotion != 0
           || move.To == _position.Passing && Math.Abs(_position[move.From]) == ChessPosition.Pawn;

    private int GetOrder(ChessMove move, ChessMove known, int ply)
    {
        if (move == known)
            return int.MaxValue;
        if (IsLoud(move))
            return 1 << 28 | GetValue(_position[move.To]) * 16 + GetValue(move.Promotion) * 16 - Math.Abs(_position[move.From]);
        if (move == _quietBest[ply, 0])
            return (1 << 27) + 1;
        if (move == _quietBest[ply, 1])
            return 1 << 27;

        return _history[GetHistoryIndex(move)];
    }

    private int GetHistoryIndex(ChessMove move)
        => (_position.Side > 0 ? 0 : 64 * 64) + move.From * 64 + move.To;

    private void RememberQuiet(ChessMove move, int ply, int depth)
    {
        if (_quietBest[ply, 0] != move)
            (_quietBest[ply, 1], _quietBest[ply, 0]) = (_quietBest[ply, 0], move);
        ref var history = ref _history[GetHistoryIndex(move)];
        history = Math.Min(history + depth * depth, 1 << 26);
    }

    /// <summary> The most promising move that is left comes first. </summary>
    private static ChessMove TakeNext(Span<ChessMove> moves, Span<int> orders, int index)
    {
        var next = index;
        for (var other = index + 1; other < moves.Length; other++)
            if (orders[other] > orders[next])
                next = other;
        (moves[index], moves[next]) = (moves[next], moves[index]);
        (orders[index], orders[next]) = (orders[next], orders[index]);
        return moves[index];
    }

    private static int GetValue(int piece)
        => Math.Abs(piece) switch
        {
            ChessPosition.Pawn => 100,
            ChessPosition.Knight => 320,
            ChessPosition.Bishop => 335,
            ChessPosition.Rook => 500,
            ChessPosition.Queen => 950,
            _ => 0
        };

    /// <summary> How good the position looks for the side that moves, without looking ahead. </summary>
    private int Evaluate()
    {
        // The lowest and highest row with a pawn in each file, with an empty file at both sides.
        Span<int> whiteLowest = stackalloc int[10];
        Span<int> blackHighest = stackalloc int[10];
        Span<int> whitePawns = stackalloc int[10];
        Span<int> blackPawns = stackalloc int[10];
        whiteLowest.Fill(8);
        blackHighest.Fill(-1);
        whitePawns.Clear();
        blackPawns.Clear();
        var pieces = 0;
        for (var square = 0; square < 64; square++)
        {
            var piece = _position[square];
            var file = (square & 7) + 1;
            if (piece == ChessPosition.Pawn)
            {
                whiteLowest[file] = Math.Min(whiteLowest[file], square >> 3);
                whitePawns[file]++;
            }
            else if (piece == -ChessPosition.Pawn)
            {
                blackHighest[file] = square >> 3;
                blackPawns[file]++;
            }
            else if (Math.Abs(piece) is var kind and > 0 and < ChessPosition.King)
                pieces += kind switch { ChessPosition.Queen => 4, ChessPosition.Rook => 2, _ => 1 };
        }

        // From 24 at the start to 0 if only kings and pawns are left.
        pieces = Math.Min(pieces, 24);
        var (white, black) = (0, 0);
        var (whiteBishops, blackBishops) = (0, 0);
        for (var square = 0; square < 64; square++)
        {
            var piece = _position[square];
            if (piece == 0)
                continue;

            var file = (square & 7) + 1;
            var isWhite = piece > 0;
            var row = isWhite ? square >> 3 : 7 - (square >> 3);
            var own = isWhite ? whitePawns : blackPawns;
            var other = isWhite ? blackPawns : whitePawns;
            var kind = Math.Abs(piece);
            var score = GetValue(kind) + GetPlaceValue(kind, square & 7, row, pieces);
            switch (kind)
            {
                case ChessPosition.Pawn:
                    if (own[file] > 1)
                        score -= 12;
                    if (own[file - 1] == 0 && own[file + 1] == 0)
                        score -= 14;
                    if (IsPassed(whiteLowest, blackHighest, file, square >> 3, isWhite))
                        score += row * row * (36 - pieces) / 14;
                    break;
                case ChessPosition.Bishop when isWhite:
                    whiteBishops++;
                    break;
                case ChessPosition.Bishop:
                    blackBishops++;
                    break;
                case ChessPosition.Rook:
                    if (own[file] == 0)
                        score += other[file] == 0 ? 22 : 11;
                    break;
                case ChessPosition.King when pieces > 8:
                    // The pawns in front of it keep it safe.
                    for (var near = Math.Max(1, file - 1); near <= Math.Min(8, file + 1); near++)
                        if (own[near] == 0)
                            score -= pieces;
                    break;
            }

            if (isWhite)
                white += score;
            else
                black += score;
        }

        if (whiteBishops > 1)
            white += 35;
        if (blackBishops > 1)
            black += 35;
        var result = white - black;
        // A win needs the kings close together once there is not much left.
        if (pieces <= 8 && Math.Abs(result) > 300)
            result += Math.Sign(result) * GetMatingValue(result > 0);
        // Whoever moves is a little ahead.
        return result * _position.Side + 10;
    }

    private static bool IsPassed(Span<int> whiteLowest, Span<int> blackHighest, int file, int row, bool isWhite)
    {
        for (var near = file - 1; near <= file + 1; near++)
            if (isWhite ? blackHighest[near] > row : whiteLowest[near] < row)
                return false;
        return true;
    }

    private int GetMatingValue(bool isWhiteAhead)
    {
        var (winner, loser, bishop) = (0, 0, -1);
        var (hasKnight, hasOthers) = (false, false);
        for (var square = 0; square < 64; square++)
        {
            if (_position[square] == (isWhiteAhead ? ChessPosition.King : -ChessPosition.King))
                winner = square;
            else if (_position[square] == (isWhiteAhead ? -ChessPosition.King : ChessPosition.King))
                loser = square;
            else if (Math.Abs(_position[square]) == ChessPosition.Bishop && bishop < 0)
                bishop = square;
            else if (Math.Abs(_position[square]) == ChessPosition.Knight && !hasKnight)
                hasKnight = true;
            else if (_position[square] != 0)
                hasOthers = true;
        }

        var distance = Math.Max(Math.Abs((winner & 7) - (loser & 7)), Math.Abs((winner >> 3) - (loser >> 3)));
        var nearness = GetEdgeDistance(loser & 7, loser >> 3) * -8 + (7 - distance) * 5;
        if (bishop < 0 || !hasKnight || hasOthers)
            return nearness;

        // A bishop and a knight only win in a corner of the color on which the bishop stands.
        var (file, row) = (loser & 7, loser >> 3);
        if (((bishop & 7) + (bishop >> 3)) % 2 != 0)
            file = 7 - file;
        return nearness - Math.Min(file + row, 14 - file - row) * 20;
    }

    /// <summary> How far a square is from the edges, from 0 in a corner to 6 in the middle. </summary>
    private static int GetEdgeDistance(int file, int row)
        => Math.Min(file, 7 - file) + Math.Min(row, 7 - row);

    /// <param name="row"> Counted from the own side of the board. </param>
    private static int GetPlaceValue(int kind, int file, int row, int pieces)
    {
        var middle = GetEdgeDistance(file, row);
        switch (kind)
        {
            case ChessPosition.Pawn:
                var isCenter = file is 3 or 4;
                return row * (28 - pieces) / 4 + (isCenter ? row switch { 1 => -18, 2 => 6, 3 => 24, 4 => 28, _ => 20 }
                    : file is 2 or 5 ? row is 3 or 4 ? 10 : 0 : row == 2 ? 2 : 0);
            case ChessPosition.Knight:
                return middle * 11 - 38 - (row == 0 ? 8 : 0);
            case ChessPosition.Bishop:
                return middle * 5 - 14 - (row == 0 ? 8 : 0);
            case ChessPosition.Rook:
                return row == 6 ? 18 : file is 3 or 4 ? 5 : 0;
            case ChessPosition.Queen:
                return middle * 2 - 6;
            default:
                // Safe in a corner at first, and in the middle of the board at the end.
                var safe = row > 0 ? row * -22 : file is 1 or 2 or 6 ? 28 : file is 0 or 7 ? 18 : 0;
                return (safe * pieces + (middle * 11 - 30) * (24 - pieces)) / 24;
        }
    }
}
