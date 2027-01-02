namespace Dellow.Services.BoardGames;

/// <summary> What an arrow that belongs to a reason shows. </summary>
public enum MarkKind
{
    /// <summary> What the move attacks, protects or makes possible. </summary>
    Reason,
    /// <summary> What the other side will most likely do then. </summary>
    Answer,
    /// <summary> What comes after that. </summary>
    Next,
    /// <summary> What the other side threatens. </summary>
    Danger
}

/// <summary> An arrow from one square to another. </summary>
public readonly record struct BoardMark(int From, int To, MarkKind Kind);

/// <summary> A sentence about a move, with the arrows that show it on the board. </summary>
public sealed record MoveReason(string Text, params IReadOnlyList<BoardMark> Marks);

/// <summary> Says in plain words why a move in chess is good, and what it is for. Only says what can be seen on the board or in the moves that were looked at. </summary>
/// <param name="Move"> The move that it is about, in words. </param>
/// <param name="Why"> What the move does, the most important first. </param>
/// <param name="What"> What is meant to come next. </param>
public sealed record ChessExplanation(string Move, IReadOnlyList<MoveReason> Why, IReadOnlyList<MoveReason> What)
{
    private const int MostReasons = 4;
    /// <summary> A bishop for a knight is still an even trade, in hundredths of a pawn. </summary>
    private const int Even = 50;
    private const int SmallestGift = 5;
    private const int EndgamePieces = 12;
    private const int OpeningPieces = 20;

    private static readonly int[] Values = [0, 100, 300, 320, 500, 900, 10_000];
    private static readonly int[] Centre = [27, 28, 35, 36];
    private static readonly (int File, int Row)[] KnightSteps = [(1, 2), (2, 1), (2, -1), (1, -2), (-1, -2), (-2, -1), (-2, 1), (-1, 2)];
    // The straight ones first, then the diagonal ones.
    private static readonly (int File, int Row)[] Directions = [(0, 1), (1, 0), (0, -1), (-1, 0), (1, 1), (1, -1), (-1, -1), (-1, 1)];

    /// <summary> Explains the move of a hint. </summary>
    /// <param name="before"> The position before the last move of the other side, or null. </param>
    public static ChessExplanation Explain(ChessPosition position, ChessHint hint, ChessPosition? before, HintFor hintFor)
        => new Writer(position, hint.Line is { Count: > 0 } line ? line : [hint.Move], hintFor)
        {
            MateIn = hint.MateIn,
            GivenUp = hint.BestScore - hint.Score,
            IsCareless = hint.IsCareless,
            IsForDraw = hint.IsForDraw,
            Trap = hint.Trap,
            Last = before == null ? null : FindMove(before, position)
        }.Write();

    /// <summary> Explains the move that the other side has just made. Null if it is not known. </summary>
    /// <param name="nextFor"> Who a hint for the next move is for. </param>
    public static ChessExplanation? ExplainLast(ChessPosition before, ChessPosition position, HintFor nextFor)
        => FindMove(before, position) is { } move ? new Writer(before, [move], nextFor == HintFor.Watched ? HintFor.Watched : HintFor.Other).Write() : null;

    private static ChessMove? FindMove(ChessPosition before, ChessPosition position)
    {
        if (before.Side == position.Side)
            return null;

        foreach (var move in before.FindLegalMoves())
            if (After(before, move).Key == position.Key)
                return move;
        return null;
    }

    private static ChessPosition After(ChessPosition position, ChessMove move)
    {
        var next = new ChessPosition(position);
        next.TryMove(move, out _);
        return next;
    }

    /// <summary> The same position with the other side on. </summary>
    private static ChessPosition Turn(ChessPosition position)
    {
        var turned = new ChessPosition(position);
        turned.Skip();
        return turned;
    }

    private static int GetValue(int piece)
        => Values[Math.Abs(piece)];

    private static string Name(int square)
        => BoardHint.GetSquareName(square);

    /// <summary> What the side that is on wins at least if it starts to take on a square, or 0. </summary>
    private static int GetGain(ChessPosition position, int square)
    {
        if (position[square] * position.Side >= 0)
            return 0;

        var takers = position.FindLegalMoves().Where(move => move.To == square).ToList();
        if (takers.Count == 0)
            return 0;

        // The cheapest piece goes first, and a pawn becomes a queen.
        var taker = takers.MinBy(move => (GetValue(position[move.From]), -move.Promotion));
        var more = taker.Promotion == 0 ? 0 : GetValue(taker.Promotion) - Values[ChessPosition.Pawn];
        return Math.Max(0, GetValue(position[square]) + more - GetGain(After(position, taker), square));
    }

    /// <summary> The pieces that the side that is on can win something with, and how much. </summary>
    private static Dictionary<int, int> FindGains(ChessPosition position)
    {
        var result = new Dictionary<int, int>();
        for (var square = 0; square < 64; square++)
            if (Math.Abs(position[square]) != ChessPosition.King && GetGain(position, square) is > Even and var gain)
                result[square] = gain;
        return result;
    }

    private static ChessMove? FindMate(ChessPosition position)
    {
        foreach (var move in position.FindLegalMoves())
            if (After(position, move) is { IsCheck: true } after && after.FindLegalMoves().Count == 0)
                return move;
        return null;
    }

    /// <summary> The squares that a piece attacks or protects. </summary>
    private static List<int> FindTargets(ChessPosition position, int square)
    {
        var result = new List<int>();
        var piece = position[square];
        switch (Math.Abs(piece))
        {
            case ChessPosition.Pawn:
                Add((-1, Math.Sign(piece)), 1);
                Add((1, Math.Sign(piece)), 1);
                break;
            case ChessPosition.Knight:
                foreach (var step in KnightSteps)
                    Add(step, 1);
                break;
            case ChessPosition.King:
                foreach (var step in Directions)
                    Add(step, 1);
                break;
            case var kind and not 0:
                foreach (var step in GetDirections(kind))
                    Add(step, 7);
                break;
        }

        return result;

        void Add((int File, int Row) step, int length)
        {
            foreach (var target in Walk(square, step).Take(length))
            {
                result.Add(target);
                if (position[target] != 0)
                    break;
            }
        }
    }

    private static (int File, int Row)[] GetDirections(int kind)
        => kind switch
        {
            ChessPosition.Bishop => Directions[4..],
            ChessPosition.Rook => Directions[..4],
            ChessPosition.Queen => Directions,
            _ => []
        };

    private static IEnumerable<int> Walk(int square, (int File, int Row) step)
    {
        var (file, row) = ((square & 7) + step.File, (square >> 3) + step.Row);
        for (; file is >= 0 and < 8 && row is >= 0 and < 8; file += step.File, row += step.Row)
            yield return row * 8 + file;
    }

    private static int FindKing(ChessPosition position, int side)
        => position.Squares.IndexOf(side * ChessPosition.King);

    private static int GetDistance(int first, int second)
        => Math.Max(Math.Abs((first & 7) - (second & 7)), Math.Abs((first >> 3) - (second >> 3)));

    /// <summary> How much more one side has than the other. </summary>
    private static int GetBalance(ChessPosition position, int side)
    {
        var sum = 0;
        foreach (var piece in position.Squares)
            if (Math.Abs(piece) != ChessPosition.King)
                sum += Math.Sign(piece) * side * GetValue(piece);
        return sum;
    }

    private static bool IsCastling(ChessPosition position, ChessMove move)
        => Math.Abs(position[move.From]) == ChessPosition.King && Math.Abs(move.From - move.To) == 2;

    private static bool IsPassing(ChessPosition position, ChessMove move)
        => Math.Abs(position[move.From]) == ChessPosition.Pawn && position[move.To] == 0 && (move.From & 7) != (move.To & 7);

    private static string Describe(ChessPosition position, ChessMove move)
        => IsCastling(position, move) ? "castling" : $"{BoardHint.GetChessName(position[move.From])} {Name(move.From)} to {Name(move.To)}";

    /// <summary> Writes one explanation. </summary>
    /// <param name="line"> The move, and what comes after it as far as it is known. </param>
    private sealed class Writer(ChessPosition position, IReadOnlyList<ChessMove> line, HintFor hintFor)
    {
        private readonly bool _isOwn = hintFor == HintFor.Own;
        private readonly List<MoveReason> _why = [];
        private readonly List<MoveReason> _what = [];
        private readonly HashSet<int> _named = [];
        private readonly ChessMove _move = line[0];
        private readonly ChessPosition _after = After(position, line[0]);
        private readonly int _side = position.Side;
        private readonly int _kind = Math.Abs(position[line[0].From]);
        private readonly string _piece = BoardHint.GetChessName(position[line[0].From]);
        // The side that moves, and the other one.
        private readonly (string They, string Their) _mover = hintFor switch
        {
            HintFor.Own => ("you", "your"),
            HintFor.Other => ("they", "their"),
            _ => NameSide(position.Side)
        };
        private readonly (string They, string Their) _other = hintFor switch
        {
            HintFor.Own => ("they", "their"),
            HintFor.Other => ("you", "your"),
            _ => NameSide(-position.Side)
        };

        public int? MateIn { get; init; }
        public int GivenUp { get; init; }
        /// <summary> Whether it is a move that a beginner would make. </summary>
        public bool IsCareless { get; init; }
        /// <summary> Whether it was chosen because the best move loses, too. </summary>
        public bool IsForDraw { get; init; }
        public DrawTrap? Trap { get; init; }
        /// <summary> The last move of the other side. </summary>
        public ChessMove? Last { get; init; }

        private static (string They, string Their) NameSide(int side)
            => side > 0 ? ("white", "white's") : ("black", "black's");

        public ChessExplanation Write()
        {
            var name = Describe(position, _move);
            var answers = _after.FindLegalMoves().Count;
            if (answers == 0)
                return new ChessExplanation(name, [new MoveReason(_after.IsCheck ? "It is checkmate." : "The game ends in a draw, because there is no move left.")], []);

            if (Trap is { } trap)
                Why(trap.IsStalemate
                    ? $"It sets a trap: if {_other.They} answer with {Describe(_after, trap.Answer)}, {_mover.They} have no move left. That is stalemate, and the game is a draw."
                    : $"It sets a trap: if {_other.They} answer with {Describe(_after, trap.Answer)}, {_mover.They} can still save the game.");
            if (MateIn is > 1)
                Why($"It forces checkmate in {MateIn} moves.");
            if (position.FindLegalMoves().Count == 1)
                Why("It is the only possible move.");
            else if (position.IsCheck)
                Why(_isOwn ? IsCareless ? "It gets your king out of check." : "You are in check, and this is the best way out." : $"It gets {_mover.Their} king out of check.");

            var risk = GetGain(_after, _move.To);
            var isTaking = position[_move.To] != 0 || IsPassing(position, _move);
            ExplainTaking(risk);
            if (_move.Promotion != 0)
                Why($"The pawn becomes a {BoardHint.GetChessName(_move.Promotion)}.");
            ExplainCheck(answers);
            ExplainAttack(risk);
            ExplainPin();
            ExplainDefence(isTaking);
            ExplainPlace(isTaking);
            ExplainLater(isTaking && risk == 0);
            if (_why.Count < 2 && !isTaking && !_after.IsCheck)
                ExplainSmallGains();
            if (_why.Count == 0)
                Why(_isOwn ? "It is a quiet move that gets ready for what comes next." : "It is a quiet move. Nothing is in danger because of it.");

            var why = _why.Take(MostReasons).ToList();
            if (GivenUp >= SmallestGift || IsForDraw)
                why = [.._why.Take(MostReasons - 1), new MoveReason(DescribeGift())];

            ExplainThreat();
            ExplainPressure();
            ExplainLine();
            return new ChessExplanation(name, why, _what);
        }

        private string DescribeGift()
        {
            if (IsForDraw)
                return "The best move loses, too. This one makes it easier for them to go wrong.";
            if (!IsCareless)
                return string.Create(CultureInfo.InvariantCulture, $"For more attack, it gives up {GivenUp / 100f:0.0#} pawns against the best move.");
            return MateIn < 0 ? "It is a mistake on purpose: they can force checkmate after it."
                : string.Create(CultureInfo.InvariantCulture, $"It is worse than the best move on purpose, by {GivenUp / 100f:0.0#} pawns.");
        }

        private void Why(string text, params BoardMark[] marks)
            => _why.Add(new MoveReason(text, marks));

        private MarkKind Kind
            => _isOwn ? MarkKind.Reason : MarkKind.Danger;

        private void ExplainTaking(int risk)
        {
            if (IsPassing(position, _move))
            {
                Why("It takes a pawn in passing.");
                return;
            }

            var taken = position[_move.To];
            var square = Name(_move.To);
            if (taken == 0)
            {
                if (risk > Even && _move.Promotion == 0)
                    Why($"It offers the {_piece} on {square}.");
                return;
            }

            var victim = BoardHint.GetChessName(taken);
            var left = GetValue(taken) - risk;
            if (Last is { } last && last.To == _move.To)
                Why($"It takes the {victim} on {square} back.");
            else if (risk == 0)
                Why($"It wins the {victim} on {square}, and nothing is lost there.");
            else if (left > Even)
                Why($"It takes the {victim} on {square}, which is worth more than what {_mover.They} can lose there.");
            else if (left >= -Even)
                Why($"It trades {_mover.Their} {_piece} for the {victim} on {square}.");
            else
                Why($"It gives up the {_piece} for the {victim} on {square}.");
        }

        private void ExplainCheck(int answers)
        {
            if (!_after.IsCheck)
                return;

            var king = FindKing(_after, -_side);
            // When the king castles, the rook gives the check.
            var checks = Enumerable.Range(0, 64).Where(square => _after[square] * _side > 0 && FindTargets(_after, square).Contains(king)).ToArray();
            var marks = checks.Select(square => new BoardMark(square, king, Kind)).ToArray();
            var left = answers == 1 ? "only one answer" : $"only {answers} answers";
            if (checks.Length > 1)
                Why("It gives check with two pieces at once, so the king has to move.", marks);
            else if (checks is [var from] && from != _move.To && !IsCastling(position, _move))
                Why($"It opens the way for a check by the {BoardHint.GetChessName(_after[from])} on {Name(from)}.", marks);
            else
                Why($"It gives check, and {_other.They} {(hintFor == HintFor.Watched ? "has" : "have")} {left}.", marks);
        }

        private void ExplainAttack(int risk)
        {
            if (risk > Even)
                return;

            var turned = Turn(_after);
            var attacked = FindTargets(_after, _move.To)
                .Where(square => _after[square] * _side < 0 && Math.Abs(_after[square]) != ChessPosition.King)
                // Only what this piece itself can take with a profit.
                .Where(square => turned.FindLegalMoves().Any(move => move.From == _move.To && move.To == square)
                                 && GetValue(_after[square]) - GetGain(After(turned, new ChessMove(_move.To, square)), square) > Even)
                .OrderByDescending(square => GetValue(_after[square])).ToList();
            if (attacked.Count == 0)
                return;

            _named.UnionWith(attacked);
            var isCheck = FindTargets(_after, _move.To).Contains(FindKing(_after, -_side));
            var names = attacked.Take(2).Select(square => $"the {BoardHint.GetChessName(_after[square])} on {Name(square)}").ToList();
            var marks = attacked.Take(2).Select(square => new BoardMark(_move.To, square, Kind)).ToArray();
            if (isCheck)
                Why($"It attacks {names[0]} at the same time as the king.", marks[0]);
            else
                Why(names.Count > 1 ? $"It attacks {names[0]} and {names[1]} at the same time." : $"It attacks {names[0]}.", marks);
        }

        private void ExplainPin()
        {
            var king = FindKing(_after, -_side);
            foreach (var step in GetDirections(Math.Abs(_after[_move.To])))
            {
                var pieces = Walk(_move.To, step).Where(square => _after[square] != 0).Take(2).ToArray();
                if (pieces is not [var first, var second] || second != king || _after[first] * _side > 0)
                    continue;

                Why($"It pins the {BoardHint.GetChessName(_after[first])} on {Name(first)}, because {_other.Their} king is behind it.", new BoardMark(_move.To, first, Kind));
                return;
            }
        }

        private void ExplainDefence(bool isTaking)
        {
            // In check, nothing else can be defended.
            if (position.IsCheck)
                return;

            var theirs = Turn(position);
            if (FindMate(theirs) is { } mate)
            {
                if (FindMate(_after) == null)
                    Why($"It stops checkmate with {Describe(theirs, mate)}.", _isOwn ? [new BoardMark(mate.From, mate.To, MarkKind.Danger)] : []);
                return;
            }

            var before = FindGains(theirs);
            var after = FindGains(_after);
            if (before.ContainsKey(_move.From) && !after.ContainsKey(_move.To) && !isTaking)
                Why($"It brings the {_piece} out of danger.");
            var saved = before.Keys.Where(square => square != _move.From && !after.ContainsKey(square) && position[square] * _side > 0 && _after[square] == position[square])
                .OrderByDescending(square => GetValue(position[square])).ToList();
            if (saved is [var best, ..])
                Why($"It protects the {BoardHint.GetChessName(position[best])} on {Name(best)}.",
                    _isOwn && FindTargets(_after, _move.To).Contains(best) ? [new BoardMark(_move.To, best, MarkKind.Reason)] : []);
        }

        private void ExplainPlace(bool isTaking)
        {
            if (IsCastling(position, _move))
            {
                Why("It brings the king to safety and a rook into the game.", _isOwn
                    ? [new BoardMark(_move.To > _move.From ? _move.From + 3 : _move.From - 4, (_move.From + _move.To) / 2, MarkKind.Reason)]
                    : []);
                return;
            }

            if (_kind is ChessPosition.Knight or ChessPosition.Bishop && !isTaking && _move.From >> 3 == (_side > 0 ? 0 : 7) && CountPieces() > OpeningPieces)
                Why($"It brings the {_piece} into the game.", ShowMiddle());
            if (_kind != ChessPosition.Pawn || _move.Promotion != 0)
                return;

            if (Centre.Contains(_move.To))
                Why("It takes space in the middle.");
            if (IsFree(_after, _move.To))
                Why("No pawn can stop this pawn anymore on its way to become a queen.",
                    _isOwn ? [new BoardMark(_move.To, (_side > 0 ? 56 : 0) + (_move.To & 7), MarkKind.Reason)] : []);
        }

        /// <summary> An arrow to the square in the middle that the piece reaches, if there is one. </summary>
        private BoardMark[] ShowMiddle()
            => _isOwn && FindTargets(_after, _move.To).Where(Centre.Contains).OrderByDescending(square => (square >> 3) * _side).ToArray() is [var square, ..]
                ? [new BoardMark(_move.To, square, MarkKind.Reason)]
                : [];

        /// <summary> Whether no pawn of the other side is ahead of a pawn, on its file or next to it. </summary>
        private bool IsFree(ChessPosition current, int pawn)
            => !Enumerable.Range(0, 64).Any(square => current[square] == -_side * ChessPosition.Pawn && Math.Abs((square & 7) - (pawn & 7)) <= 1
                                                                                               && ((square >> 3) - (pawn >> 3)) * _side > 0);

        private int CountPieces()
        {
            var count = 0;
            foreach (var piece in position.Squares)
                count += piece == 0 ? 0 : 1;
            return count;
        }

        /// <summary> What is only won later. Counted where nothing is in the middle of a trade. </summary>
        private void ExplainLater(bool hasWon)
        {
            if (hasWon || MateIn != null)
                return;

            var current = new ChessPosition(position);
            var start = GetBalance(position, _side);
            for (var index = 0; index < line.Count; index++)
            {
                current.TryMove(line[index], out _);
                // After a move of the other side, and with nothing left to take for them.
                if (index < 3 || current.Side != _side || (index + 1 < line.Count && current[line[index + 1].To] != 0))
                    continue;

                if (GetBalance(current, _side) - start <= Even || FindGains(Turn(current)).Count > 0)
                    continue;

                Why($"It wins material within the next {(index + 1) / 2} moves.");
                return;
            }
        }

        private void ExplainSmallGains()
        {
            var file = _move.To & 7;
            if (_kind == ChessPosition.Rook && file != (_move.From & 7) && !Enumerable.Range(0, 8).Any(row => Math.Abs(position[row * 8 + file]) == ChessPosition.Pawn))
                Why($"It puts the rook on the {(char)('a' + file)} file, where no pawn is in its way.",
                    _isOwn ? [new BoardMark(_move.To, FindTargets(_after, _move.To).Where(square => (square & 7) == file).MaxBy(square => GetDistance(square, _move.To)), MarkKind.Reason)] : []);
            else if (_kind == ChessPosition.King)
            {
                if (CountPieces() <= EndgamePieces && Centre.Min(square => GetDistance(square, _move.To)) < Centre.Min(square => GetDistance(square, _move.From)))
                    Why("It brings the king closer to the middle, where it helps now that few pieces are left.");
            }
            else if (_kind == ChessPosition.Pawn)
            {
                // Whoever stands behind the pawn can see further now.
                var opened = Enumerable.Range(0, 64).Where(square => _after[square] * _side is ChessPosition.Bishop or ChessPosition.Rook or ChessPosition.Queen)
                    .Select(square => (Square: square, More: FindTargets(_after, square).Count - FindTargets(position, square).Count))
                    .Where(item => item.More >= 2).OrderByDescending(item => item.More).ToList();
                if (opened is [var best, ..])
                    Why($"It opens the way for the {BoardHint.GetChessName(_after[best.Square])} on {Name(best.Square)}.", _isOwn
                        ? [new BoardMark(best.Square, FindTargets(_after, best.Square).Except(FindTargets(position, best.Square)).MaxBy(square => GetDistance(square, best.Square)), MarkKind.Reason)]
                        : []);
            }
            else if (FindTargets(_after, _move.To).Count is var now && FindTargets(position, _move.From).Count is var then && now > then)
                Why($"The {_piece} reaches {now} squares from there, instead of {then}.", ShowMiddle());
        }

        private void ExplainThreat()
        {
            if (_after.IsCheck)
                return;

            // What would happen if the other side did nothing.
            var turned = Turn(_after);
            if (FindMate(turned) is { } mate)
            {
                _what.Add(new MoveReason($"It threatens checkmate with {Describe(turned, mate)}.", new BoardMark(mate.From, mate.To, Kind)));
                return;
            }

            var before = position.IsCheck ? [] : FindGains(position);
            var fresh = FindGains(turned).Where(item => !_named.Contains(item.Key) && item.Value > before.GetValueOrDefault(item.Key) + Even)
                .OrderByDescending(item => item.Value).ToList();
            if (fresh is not [var (square, _), ..])
                return;

            var taker = turned.FindLegalMoves().Where(move => move.To == square).MinBy(move => GetValue(turned[move.From]));
            _what.Add(new MoveReason($"It threatens to win the {BoardHint.GetChessName(turned[square])} on {Name(square)}.",
                new BoardMark(taker.From, square, Kind)));
        }

        private void ExplainPressure()
        {
            if (Count(_after) - Count(position) >= 2)
                _what.Add(new MoveReason($"It puts more pressure on {_other.Their} king."));
            return;

            int Count(ChessPosition current)
            {
                var king = FindKing(current, -_side);
                return Enumerable.Range(0, 64).Count(square => GetDistance(square, king) <= 1 && current.IsAttacked(square, _side));
            }
        }

        private void ExplainLine()
        {
            var current = new ChessPosition(_after);
            for (var index = 1; index < Math.Min(line.Count, 4); index++)
            {
                var move = line[index];
                var isAnswer = index % 2 == 1;
                // A later answer is no news for itself.
                if (index == 3)
                    break;

                var text = isAnswer
                    ? $"{char.ToUpperInvariant(_other.They[0])}{_other.They[1..]} will most likely answer with {Describe(current, move)}."
                    : $"Then {_mover.They} can {DescribeAim(current, move)}.";
                _what.Add(new MoveReason(text, new BoardMark(move.From, move.To, isAnswer ? MarkKind.Answer : MarkKind.Next)));
                current.TryMove(move, out _);
            }
        }

        private string DescribeAim(ChessPosition current, ChessMove move)
        {
            var piece = BoardHint.GetChessName(current[move.From]);
            var (from, to) = (Name(move.From), Name(move.To));
            var next = After(current, move);
            if (next.IsCheck)
                return $"give {(next.FindLegalMoves().Count == 0 ? "checkmate" : "check")} with the {piece} from {from} to {to}";
            if (IsCastling(current, move))
                return "castle to bring the king to safety";
            if (move.Promotion != 0)
                return $"turn the pawn on {from} into a {BoardHint.GetChessName(move.Promotion)}";
            if (IsPassing(current, move))
                return $"take a pawn in passing with the pawn on {from}";
            return current[move.To] != 0
                ? $"take the {BoardHint.GetChessName(current[move.To])} on {to} with the {piece} on {from}"
                : $"move the {piece} from {from} to {to}";
        }
    }
}
