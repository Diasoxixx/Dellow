namespace Dellow.Services.BoardGames;

/// <summary> A move in chess. The squares count from 0 (a1) over 7 (h1) to 63 (h8). </summary>
/// <param name="Promotion"> What a pawn turns into, or 0. </param>
public readonly record struct ChessMove(int From, int To, int Promotion = 0)
{
    internal ushort ToNumber()
        => (ushort)(From | To << 6 | Promotion << 12);

    internal static ChessMove FromNumber(ushort number)
        => new(number & 63, number >> 6 & 63, number >> 12);

    /// <summary> As chess programs write it, such as e2e4 or e7e8q. </summary>
    public string ToUci()
        => BoardHint.GetSquareName(From) + BoardHint.GetSquareName(To) + (Promotion == 0 ? string.Empty : "  nbrq"[Promotion]);
}

/// <summary>
/// A position in chess, and the rules for going on from it. The pieces of white have the numbers 1 to 6, and those of black the
/// same numbers below zero.
/// </summary>
public sealed class ChessPosition : IBoardPosition
{
    public const int Pawn = 1;
    public const int Knight = 2;
    public const int Bishop = 3;
    public const int Rook = 4;
    public const int Queen = 5;
    public const int King = 6;

    public const int WhiteShort = 1;
    public const int WhiteLong = 2;
    public const int BlackShort = 4;
    public const int BlackLong = 8;

    // There are never more than 218 moves.
    public const int MaximumMoves = 256;

    private static readonly (int File, int Row)[] KnightSteps = [(1, 2), (2, 1), (2, -1), (1, -2), (-1, -2), (-2, -1), (-2, 1), (-1, 2)];
    // The straight ones first, then the diagonal ones.
    private static readonly (int File, int Row)[] Directions = [(0, 1), (1, 0), (0, -1), (-1, 0), (1, 1), (1, -1), (-1, -1), (-1, 1)];

    private static readonly int[][] KnightTargets = CreateTargets(KnightSteps);
    private static readonly int[][] KingTargets = CreateTargets(Directions);
    /// <summary> For each square and direction all squares up to the edge of the board. </summary>
    private static readonly int[][][] Rays = CreateRays();
    private static readonly int[] KeptRights = CreateKeptRights();

    private static readonly ulong[] PieceKeys = CreateKeys(13 * 64, 0x51A7_10C3_9E2D_4B85);
    private static readonly ulong[] RightsKeys = CreateKeys(16, 0x2F6B_8D10_C7E4_935A);
    private static readonly ulong[] PassingKeys = CreateKeys(64, 0x7C49_E2A6_135F_D80B);
    private const ulong SideKey = 0x93D7_65E1_0B4A_C28F;

    private readonly int[] _squares = new int[64];
    private int _whiteKing;
    private int _blackKing;

    /// <param name="squares"> The 64 pieces, from a1 over h1 to h8. </param>
    /// <param name="side"> Whose turn it is: 1 for white and -1 for black. </param>
    /// <param name="rights"> Who can still castle. </param>
    /// <param name="passing"> The square that a pawn has just jumped over, or -1. </param>
    /// <param name="quietMoves"> How many moves in a row had no pawn in them and took nothing. </param>
    public ChessPosition(IReadOnlyList<int> squares, int side, int rights, int passing, int quietMoves)
    {
        if (squares.Count != 64 || side is not (1 or -1) || passing is < -1 or > 63)
            throw new ArgumentException("This is no position in chess.");

        (_whiteKing, _blackKing) = (-1, -1);
        for (var square = 0; square < 64; square++)
        {
            var piece = squares[square];
            if (piece is < -King or > King)
                throw new ArgumentException("This is no position in chess.");

            _squares[square] = piece;
            if (piece == King)
                _whiteKing = _whiteKing < 0 ? square : throw new ArgumentException("There are two white kings.");
            else if (piece == -King)
                _blackKing = _blackKing < 0 ? square : throw new ArgumentException("There are two black kings.");
        }

        if (_whiteKing < 0 || _blackKing < 0)
            throw new ArgumentException("A king is missing.");

        Side = side;
        Rights = rights & 15;
        Passing = passing;
        QuietMoves = quietMoves;
        Key = CalculateKey();
    }

    public ChessPosition(ChessPosition other)
    {
        other._squares.CopyTo(_squares, 0);
        (_whiteKing, _blackKing, Side, Rights, Passing, QuietMoves, Key)
            = (other._whiteKing, other._blackKing, other.Side, other.Rights, other.Passing, other.QuietMoves, other.Key);
    }

    public int this[int square]
        => _squares[square];

    public ReadOnlySpan<int> Squares
        => _squares;

    public int Side { get; private set; }
    public int Rights { get; private set; }
    public int Passing { get; private set; }
    public int QuietMoves { get; private set; }

    /// <summary> The same for the same position. </summary>
    public ulong Key { get; private set; }

    /// <summary> The position as chess programs write it. The number of the move is not known, and makes no difference. </summary>
    public string ToFen()
    {
        var text = new System.Text.StringBuilder();
        for (var row = 7; row >= 0; row--)
        {
            var empty = 0;
            for (var file = 0; file < 8; file++)
            {
                var piece = _squares[row * 8 + file];
                if (piece == 0)
                {
                    empty++;
                    continue;
                }

                if (empty > 0)
                    text.Append(empty);
                empty = 0;
                text.Append(piece > 0 ? "PNBRQK"[piece - 1] : "pnbrqk"[-piece - 1]);
            }

            if (empty > 0)
                text.Append(empty);
            if (row > 0)
                text.Append('/');
        }

        text.Append(Side > 0 ? " w " : " b ");
        if (Rights == 0)
            text.Append('-');
        for (var right = 0; right < 4; right++)
            if ((Rights & 1 << right) != 0)
                text.Append("KQkq"[right]);
        return $"{text} {(Passing < 0 ? "-" : BoardHint.GetSquareName(Passing))} {QuietMoves} 1";
    }

    public bool IsCheck
        => IsAttacked(Side > 0 ? _whiteKing : _blackKing, -Side);

    /// <summary> What is needed to take a move back. </summary>
    public readonly record struct Undo(int Taken, int Rights, int Passing, int QuietMoves, ulong Key);

    public bool IsAttacked(int square, int by)
    {
        foreach (var target in KnightTargets[square])
            if (_squares[target] == Knight * by)
                return true;
        foreach (var target in KingTargets[square])
            if (_squares[target] == King * by)
                return true;

        // A pawn of white attacks upwards, so it stands one row below.
        var pawnRow = (square >> 3) - by;
        if (pawnRow is >= 0 and < 8)
        {
            var file = square & 7;
            if (file > 0 && _squares[pawnRow * 8 + file - 1] == by || file < 7 && _squares[pawnRow * 8 + file + 1] == by)
                return true;
        }

        for (var direction = 0; direction < 8; direction++)
            foreach (var target in Rays[square][direction])
            {
                var piece = _squares[target] * by;
                if (piece == 0)
                    continue;
                if (piece == Queen || piece == (direction < 4 ? Rook : Bishop))
                    return true;

                break;
            }

        return false;
    }

    /// <summary> Finds all moves of the pieces, also those that leave the own king in check. </summary>
    /// <param name="onlyLoud"> Only moves that take something or make a queen. </param>
    /// <returns> The number of moves. </returns>
    public int FindMoves(Span<ChessMove> moves, bool onlyLoud = false)
    {
        var count = 0;
        for (var from = 0; from < 64; from++)
        {
            var piece = _squares[from] * Side;
            switch (piece)
            {
                case Pawn:
                    FindPawnMoves(from, moves, ref count, onlyLoud);
                    break;
                case Knight:
                case King:
                    foreach (var to in (piece == Knight ? KnightTargets : KingTargets)[from])
                    {
                        var target = _squares[to] * Side;
                        if (target < 0 || target == 0 && !onlyLoud)
                            moves[count++] = new ChessMove(from, to);
                    }

                    if (piece == King && !onlyLoud)
                        FindCastling(from, moves, ref count);
                    break;
                case Bishop:
                case Rook:
                case Queen:
                    var last = piece == Rook ? 4 : 8;
                    for (var direction = piece == Bishop ? 4 : 0; direction < last; direction++)
                        foreach (var to in Rays[from][direction])
                        {
                            var target = _squares[to] * Side;
                            if (target > 0)
                                break;
                            if (target < 0 || !onlyLoud)
                                moves[count++] = new ChessMove(from, to);
                            if (target < 0)
                                break;
                        }

                    break;
            }
        }

        return count;
    }

    private void FindPawnMoves(int from, Span<ChessMove> moves, ref int count, bool onlyLoud)
    {
        var (file, row) = (from & 7, from >> 3);
        var ahead = from + 8 * Side;
        if (ahead is < 0 or > 63)
            return;

        var isLast = ahead >> 3 is 0 or 7;
        if (_squares[ahead] == 0 && (!onlyLoud || isLast))
        {
            AddPawnMove(from, ahead, isLast, moves, ref count, onlyLoud);
            if (!onlyLoud && row == (Side > 0 ? 1 : 6) && _squares[ahead + 8 * Side] == 0)
                moves[count++] = new ChessMove(from, ahead + 8 * Side);
        }

        for (var step = -1; step <= 1; step += 2)
        {
            if (file + step is < 0 or > 7)
                continue;

            var to = ahead + step;
            if (_squares[to] * Side < 0 || to == Passing)
                AddPawnMove(from, to, isLast, moves, ref count, onlyLoud);
        }
    }

    private static void AddPawnMove(int from, int to, bool isLast, Span<ChessMove> moves, ref int count, bool onlyLoud)
    {
        if (!isLast)
        {
            moves[count++] = new ChessMove(from, to);
            return;
        }

        for (var piece = Queen; piece >= (onlyLoud ? Queen : Knight); piece--)
            moves[count++] = new ChessMove(from, to, piece);
    }

    private void FindCastling(int from, Span<ChessMove> moves, ref int count)
    {
        var (shortSide, longSide, home) = Side > 0 ? (WhiteShort, WhiteLong, 4) : (BlackShort, BlackLong, 60);
        if (from != home || (Rights & (shortSide | longSide)) == 0 || IsAttacked(from, -Side))
            return;

        // The square on which the king ends is checked with all other moves.
        if ((Rights & shortSide) != 0 && _squares[from + 3] == Rook * Side && _squares[from + 1] == 0 && _squares[from + 2] == 0
            && !IsAttacked(from + 1, -Side))
            moves[count++] = new ChessMove(from, from + 2);
        if ((Rights & longSide) != 0 && _squares[from - 4] == Rook * Side && _squares[from - 1] == 0 && _squares[from - 2] == 0
            && _squares[from - 3] == 0 && !IsAttacked(from - 1, -Side))
            moves[count++] = new ChessMove(from, from - 2);
    }

    /// <summary> All moves that the rules allow. </summary>
    public List<ChessMove> FindLegalMoves()
    {
        Span<ChessMove> moves = stackalloc ChessMove[MaximumMoves];
        var legal = new List<ChessMove>();
        foreach (var move in moves[..FindMoves(moves)])
        {
            if (TryMove(move, out var undo))
                legal.Add(move);
            TakeBack(move, undo);
        }

        return legal;
    }

    /// <summary> Makes a move. It has to be taken back in any case. </summary>
    /// <returns> False if the own king is in check after it. </returns>
    public bool TryMove(ChessMove move, out Undo undo)
    {
        var piece = _squares[move.From];
        var taken = _squares[move.To];
        undo = new Undo(taken, Rights, Passing, QuietMoves, Key);

        Key ^= RightsKeys[Rights] ^ GetPassingKey();
        QuietMoves = taken != 0 || piece == Pawn * Side ? 0 : QuietMoves + 1;
        Put(move.From, 0);
        Put(move.To, move.Promotion == 0 ? piece : move.Promotion * Side);
        var jumped = -1;
        if (piece == Pawn * Side)
        {
            if (move.To == Passing)
                Put(move.To - 8 * Side, 0);
            else if (Math.Abs(move.To - move.From) == 16)
                jumped = (move.From + move.To) / 2;
        }
        else if (piece == King * Side)
        {
            SetKing(move.To);
            if (move.To - move.From == 2)
            {
                Put(move.From + 3, 0);
                Put(move.From + 1, Rook * Side);
            }
            else if (move.From - move.To == 2)
            {
                Put(move.From - 4, 0);
                Put(move.From - 1, Rook * Side);
            }
        }

        Rights &= KeptRights[move.From] & KeptRights[move.To];
        Passing = jumped;
        Side = -Side;
        Key ^= SideKey ^ RightsKeys[Rights] ^ GetPassingKey();
        return !IsAttacked(Side > 0 ? _blackKing : _whiteKing, Side);
    }

    public void TakeBack(ChessMove move, Undo undo)
    {
        Side = -Side;
        (Rights, Passing, QuietMoves) = (undo.Rights, undo.Passing, undo.QuietMoves);
        var piece = move.Promotion == 0 ? _squares[move.To] : Pawn * Side;
        _squares[move.From] = piece;
        _squares[move.To] = undo.Taken;
        if (piece == Pawn * Side && move.To == Passing)
            _squares[move.To - 8 * Side] = -Pawn * Side;
        else if (piece == King * Side)
        {
            SetKing(move.From);
            if (move.To - move.From == 2)
                (_squares[move.From + 3], _squares[move.From + 1]) = (Rook * Side, 0);
            else if (move.From - move.To == 2)
                (_squares[move.From - 4], _squares[move.From - 1]) = (Rook * Side, 0);
        }

        Key = undo.Key;
    }

    /// <summary> The other side is on without a move. Only to find out how good a position is. </summary>
    public Undo Skip()
    {
        var undo = new Undo(0, Rights, Passing, QuietMoves, Key);
        Key ^= GetPassingKey() ^ SideKey;
        Passing = -1;
        Side = -Side;
        return undo;
    }

    public void TakeSkipBack(Undo undo)
    {
        Side = -Side;
        (Passing, Key) = (undo.Passing, undo.Key);
    }

    private void SetKing(int square)
    {
        if (Side > 0)
            _whiteKing = square;
        else
            _blackKing = square;
    }

    private void Put(int square, int piece)
    {
        Key ^= GetPieceKey(_squares[square], square) ^ GetPieceKey(piece, square);
        _squares[square] = piece;
    }

    private static ulong GetPieceKey(int piece, int square)
        => piece == 0 ? 0 : PieceKeys[(piece + King) * 64 + square];

    /// <summary> It only makes a difference if there is a pawn that can take the one that jumped. </summary>
    private ulong GetPassingKey()
    {
        if (Passing < 0)
            return 0;

        var (file, row) = (Passing & 7, (Passing >> 3) - Side);
        return file > 0 && _squares[row * 8 + file - 1] == Pawn * Side || file < 7 && _squares[row * 8 + file + 1] == Pawn * Side
            ? PassingKeys[Passing]
            : 0;
    }

    private ulong CalculateKey()
    {
        var key = RightsKeys[Rights] ^ GetPassingKey() ^ (Side < 0 ? SideKey : 0);
        for (var square = 0; square < 64; square++)
            key ^= GetPieceKey(_squares[square], square);
        return key;
    }

    private static int[][] CreateTargets((int File, int Row)[] steps)
        => Enumerable.Range(0, 64).Select(square => steps
            .Select(step => (File: (square & 7) + step.File, Row: (square >> 3) + step.Row))
            .Where(target => target is { File: >= 0 and < 8, Row: >= 0 and < 8 })
            .Select(target => target.Row * 8 + target.File).ToArray()).ToArray();

    private static int[][][] CreateRays()
        => Enumerable.Range(0, 64).Select(square => Directions
            .Select(step => Enumerable.Range(1, 7)
                .Select(distance => (File: (square & 7) + step.File * distance, Row: (square >> 3) + step.Row * distance))
                .TakeWhile(target => target is { File: >= 0 and < 8, Row: >= 0 and < 8 })
                .Select(target => target.Row * 8 + target.File).ToArray()).ToArray()).ToArray();

    /// <summary> Whoever moves a king or a rook, or loses a rook, can't castle with it anymore. </summary>
    private static int[] CreateKeptRights()
    {
        var kept = Enumerable.Repeat(15, 64).ToArray();
        kept[0] &= ~WhiteLong;
        kept[4] &= ~(WhiteShort | WhiteLong);
        kept[7] &= ~WhiteShort;
        kept[56] &= ~BlackLong;
        kept[60] &= ~(BlackShort | BlackLong);
        kept[63] &= ~BlackShort;
        return kept;
    }

    private static ulong[] CreateKeys(int count, ulong seed)
    {
        // SplitMix64, so that they are the same each time.
        var keys = new ulong[count];
        for (var index = 0; index < count; index++)
        {
            var value = seed += 0x9E37_79B9_7F4A_7C15;
            value = (value ^ value >> 30) * 0xBF58_476D_1CE4_E5B9;
            value = (value ^ value >> 27) * 0x94D0_49BB_1331_11EB;
            keys[index] = value ^ value >> 31;
        }

        return keys;
    }
}
