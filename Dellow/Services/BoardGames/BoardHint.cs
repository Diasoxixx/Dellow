using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary> Whose move a hint is, which changes how it is said. </summary>
public enum HintFor
{
    /// <summary> The user makes the move. </summary>
    Own,
    /// <summary> The one who plays against the user makes it. </summary>
    Other,
    /// <summary> Two others play, and the user only watches. </summary>
    Watched
}

/// <summary> The best next move, in words and squares. </summary>
/// <param name="Path"> Where the piece lands, one square after the other. </param>
/// <param name="Piece"> What is moved, such as "knight". </param>
/// <param name="Title"> The whole move in a few words. </param>
/// <param name="Details"> What the move does, and how the game stands. </param>
/// <param name="Depth"> How many moves it looked ahead. </param>
/// <param name="Promotion"> What a pawn in chess turns into, or 0. </param>
public sealed record BoardHint(int From, IReadOnlyList<int> Path, string Piece, string Title, string Details, int Depth, int Promotion = 0)
{
    /// <summary> A win or a loss that is certain counts like this many hundredths of a pawn. </summary>
    private const int CertainScore = 1500;

    /// <summary> How good the position is with this move for the side that makes it, in hundredths of a pawn or a piece. </summary>
    public int Score { get; private init; }

    /// <summary> How good it is with the best move. This one can have been chosen for another reason. </summary>
    public int BestScore { get; private init; }

    /// <summary> About how likely this side wins, from 0 to 1. Half of a draw counts as a win. </summary>
    public float WinChance
        => Math.Abs(BestScore) == CertainScore ? BestScore > 0 ? 1f : 0f : 1f / (1f + MathF.Pow(10f, -BestScore / 400f));

    /// <summary> Why the move is good, and what comes next. Only for chess. </summary>
    public ChessExplanation? Explanation { get; init; }

    /// <summary> What the last move of the other side does, if it is known. Only for chess. </summary>
    public ChessExplanation? LastMove { get; init; }

    /// <summary> The key of the position after the move. </summary>
    public ulong NextKey { get; private init; }

    /// <summary> Finds the best move. Takes about as long as it may. Null if there is none. </summary>
    /// <param name="style"> Chess needs Stockfish to attack, so that is the same as the best move here. </param>
    /// <param name="earlier"> The positions that were on the board so far, and the one that is on it now. </param>
    /// <param name="goesForDraw"> Whether a lost game of chess is played for a draw. </param>
    public static BoardHint? Find(SlappyBoard board, PlayStyle style, IReadOnlyList<IBoardPosition> earlier, TimeSpan time, SearchMemory memory, CancellationToken token,
        bool goesForDraw = false)
        => board.Position switch
        {
            ChessPosition chess => FindMove(chess, style, earlier, goesForDraw, time, memory, token) is { } hint ? Describe(chess, hint, earlier, board.HintFor) : null,
            CheckersPosition checkers => CheckersEngine.FindBestMove(checkers, style, board.QuietMoves, earlier.Select(before => before.Key), time, memory, token) is { } hint
                ? Describe(checkers, hint, board.HintFor)
                : null,
            _ => null
        };

    private static ChessHint? FindMove(ChessPosition position, PlayStyle style, IReadOnlyList<IBoardPosition> positions, bool goesForDraw, TimeSpan time, SearchMemory memory,
        CancellationToken token)
    {
        if (goesForDraw && style != PlayStyle.Beginner)
        {
            var game = ChessHistory.Create(positions.OfType<ChessPosition>().ToList());
            if (ChessRescue.Find(game, (next, count, searchTime) => ChessRescue.SearchAlone(next, count, searchTime, memory, token), time, memory, token) is { } rescue)
                return rescue;
            time *= 1 - ChessRescue.FirstLook;
        }

        var earlier = positions.Select(before => before.Key).ToList();
        return style == PlayStyle.Beginner
            ? Beginner.FindMove(position, earlier, (move, lookTime) => FindBest(move is { } first ? After(first) : position, lookTime), time, memory, Random.Shared, token)
            : FindBest(position, time);

        ChessHint? FindBest(ChessPosition current, TimeSpan searchTime)
            => ChessEngine.FindBestMove(current, earlier, searchTime, memory, token);

        ChessPosition After(ChessMove move)
        {
            var next = new ChessPosition(position);
            next.TryMove(move, out _);
            return next;
        }
    }

    public static string GetSquareName(int square)
        => $"{(char)('a' + (square & 7))}{(square >> 3) + 1}";

    /// <param name="earlier"> The positions of the game, the one on the board last. </param>
    public static BoardHint Describe(ChessPosition position, ChessHint hint, IReadOnlyList<IBoardPosition> earlier, HintFor hintFor)
    {
        var isOwn = hintFor == HintFor.Own;
        var move = hint.Move;
        var piece = GetChessName(position[move.From]);
        var (from, to) = (GetSquareName(move.From), GetSquareName(move.To));
        var isCastling = Math.Abs(position[move.From]) == ChessPosition.King && Math.Abs(move.From - move.To) == 2;
        var parts = new List<string>();
        if (isCastling)
            parts.Add(isOwn ? $"Move the king from {from} to {to}." : $"The king goes from {from} to {to}.");
        if (position[move.To] != 0)
            parts.Add($"Takes the {GetChessName(position[move.To])}.");
        else if (piece == "pawn" && move.To == position.Passing)
            parts.Add("Takes the pawn next to it in passing.");
        if (move.Promotion != 0)
            parts.Add(isOwn ? $"Choose the {GetChessName(move.Promotion)} for the pawn{(move.Promotion == ChessPosition.Queen ? string.Empty : ", not the queen")}." : $"The pawn turns into a {GetChessName(move.Promotion)}.");

        var before = earlier is [.., ChessPosition last, _] ? last : null;
        var next = new ChessPosition(position);
        next.TryMove(move, out _);
        if (hint.MateIn == 1)
            parts.Add("Checkmate!");
        else
        {
            if (next.IsCheck)
                parts.Add("Gives check.");
            parts.Add(DescribeScore(hint.Score, hint.MateIn, 120, 500, hint.IsCareless || hint.IsForDraw, hintFor, position.Side));
            if (hint.Trap is { } trap && isOwn)
                parts.Add($"If they answer with {GetChessName(next[trap.Answer.From])} {GetSquareName(trap.Answer.From)} to {GetSquareName(trap.Answer.To)}, "
                          + (trap.IsStalemate ? "it is stalemate, and the game is a draw." : "you can still save the game."));
        }

        return new BoardHint(move.From, [move.To], piece, isCastling ? "Castle" : $"{char.ToUpperInvariant(piece[0])}{piece[1..]} {from} to {to}{(move.Promotion == 0 ? string.Empty : $" ({GetChessName(move.Promotion)})")}",
            string.Join(' ', parts), hint.Depth, move.Promotion)
        {
            Score = GetScore(hint.Score, hint.MateIn),
            // A careless move can lose at once although the best one does not.
            BestScore = GetScore(hint.BestScore, hint.IsCareless || hint.IsForDraw ? null : hint.MateIn),
            NextKey = next.Key,
            Explanation = ChessExplanation.Explain(position, hint, before, hintFor),
            LastMove = before == null || hintFor == HintFor.Other ? null : ChessExplanation.ExplainLast(before, position, hintFor)
        };
    }

    public static BoardHint Describe(CheckersPosition position, CheckersHint hint, HintFor hintFor)
    {
        var move = hint.Move;
        var path = move.GetPath();
        var isKing = Math.Abs(position[move.From]) == CheckersPosition.King;
        var piece = isKing ? "king" : "piece";
        var parts = new List<string>();
        if (path.Length > 1)
            parts.Add($"Lands on {string.Join(", ", path[..^1].Select(GetSquareName))} on the way.");
        var taken = System.Numerics.BitOperations.PopCount(move.Takes);
        if (taken > 0)
            parts.Add(taken == 1 ? "Takes a piece." : $"Takes {taken} pieces.");
        if (move.Crowns)
            parts.Add("Becomes a king.");
        parts.Add(hint.WinIn == 1 ? "This wins the game!" : DescribeScore(hint.Score, hint.WinIn, 70, 250, hint.IsCareless, hintFor, position.Side));
        return new BoardHint(move.From, path, piece,
            $"{(isKing ? "King" : "Piece")} {GetSquareName(move.From)} to {GetSquareName(move.To)}", string.Join(' ', parts), hint.Depth)
        {
            Score = GetScore(hint.Score, hint.WinIn),
            BestScore = GetScore(hint.BestScore, hint.IsCareless ? null : hint.WinIn),
            NextKey = position.Move(move).Key
        };
    }

    private static int GetScore(int score, int? winIn)
        => winIn == null ? Math.Clamp(score, -CertainScore, CertainScore) : winIn > 0 ? CertainScore : -CertainScore;

    private static string DescribeScore(int score, int? winIn, int ahead, int winning, bool isCareless, HintFor hintFor, int side)
    {
        var (mover, other) = hintFor switch
        {
            HintFor.Own => ("You", "They"),
            HintFor.Other => ("They", "You"),
            _ => (GetSideName(side), GetSideName(-side))
        };
        var are = hintFor == HintFor.Watched ? "is" : "are";
        return winIn switch
        {
            > 0 => $"{mover} can win in {winIn} moves.",
            < 0 when isCareless => $"{other} can force a win after this.",
            < 0 => $"{other} can force a win, but this holds out longest.",
            _ when score > winning => $"{mover} {are} winning.",
            _ when score > ahead => $"{mover} {are} ahead.",
            _ when score < -winning => $"{mover} {are} losing.",
            _ when score < -ahead => $"{mover} {are} behind.",
            _ => "The game is even."
        };
    }

    public static string GetSideName(int side)
        => side > 0 ? "White" : "Black";

    internal static string GetChessName(int piece)
        => Math.Abs(piece) switch
        {
            ChessPosition.Pawn => "pawn",
            ChessPosition.Knight => "knight",
            ChessPosition.Bishop => "bishop",
            ChessPosition.Rook => "rook",
            ChessPosition.Queen => "queen",
            _ => "king"
        };
}
