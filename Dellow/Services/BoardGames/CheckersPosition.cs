using System.Numerics;

namespace Dellow.Services.BoardGames;

[Flags]
public enum CheckersRules
{
    /// <summary> As it is played in America. </summary>
    None = 0,
    /// <summary> A king goes as far as it likes. </summary>
    LongKings = 1,
    /// <summary> Men also take backwards, and go on as a king if they become one on the way. </summary>
    MenTakeBackwards = 2,
    /// <summary> Nobody has to take. </summary>
    TakingIsFree = 4
}

/// <summary> A move in checkers. </summary>
/// <param name="Path"> The squares where the piece lands, with six bits for each, the first one lowest. </param>
/// <param name="Takes"> A bit for each square from which a piece is taken. </param>
/// <param name="Crowns"> Whether a man becomes a king. </param>
public readonly record struct CheckersMove(int From, int To, UInt128 Path, int StepCount, ulong Takes, bool Crowns)
{
    public int[] GetPath()
    {
        var path = new int[StepCount];
        for (var step = 0; step < StepCount; step++)
            path[step] = (int)(Path >> step * 6 & 63);
        return path;
    }
}

/// <summary> A position in checkers, and the rules for going on from it. It never changes. </summary>
/// <param name="Own"> A bit for each piece of the side whose turn it is. </param>
/// <param name="Other"> The pieces of the other side. </param>
/// <param name="Kings"> Which pieces of both sides are kings. </param>
public readonly record struct CheckersPosition(ulong Own, ulong Other, ulong Kings, int Side, CheckersRules Rules) : IBoardPosition
{
    public const int Man = 1;
    public const int King = 2;

    // More than this is not possible in a real game.
    public const int MaximumMoves = 256;
    private const int MaximumSteps = 20;

    private static readonly (int File, int Row)[] Directions = [(-1, 1), (1, 1), (-1, -1), (1, -1)];

    /// <param name="squares"> The 64 squares, from a1 over h1 to h8. </param>
    public static CheckersPosition Create(IReadOnlyList<int> squares, int side, CheckersRules rules)
    {
        if (squares.Count != 64 || side is not (1 or -1))
            throw new ArgumentException("This is no position in checkers.");

        var (own, other, kings) = (0UL, 0UL, 0UL);
        for (var square = 0; square < 64; square++)
        {
            var piece = squares[square] * side;
            if (piece is < -King or > King)
                throw new ArgumentException("This is no position in checkers.");

            var bit = 1UL << square;
            if (piece > 0)
                own |= bit;
            else if (piece < 0)
                other |= bit;
            if (Math.Abs(piece) == King)
                kings |= bit;
        }

        return new CheckersPosition(own, other, kings, side, rules);
    }

    public int this[int square]
    {
        get
        {
            var bit = 1UL << square;
            var kind = (Kings & bit) != 0 ? King : Man;
            return (Own & bit) != 0 ? kind * Side : (Other & bit) != 0 ? -kind * Side : 0;
        }
    }

    public ulong Key
        => Mix(Own * 3 + 1) ^ Mix(Other * 5 + 2) ^ Mix(Kings * 7 + 3) ^ (Side > 0 ? 0UL : 0x6A09_E667_F3BC_C908UL);

    private static ulong Mix(ulong value)
    {
        value = (value ^ value >> 30) * 0xBF58_476D_1CE4_E5B9;
        value = (value ^ value >> 27) * 0x94D0_49BB_1331_11EB;
        return value ^ value >> 31;
    }

    public CheckersPosition Move(CheckersMove move)
    {
        var from = 1UL << move.From;
        var to = 1UL << move.To;
        var isKing = move.Crowns || (Kings & from) != 0;
        var kings = Kings & ~move.Takes & ~from;
        return new CheckersPosition(Other & ~move.Takes, Own & ~from | to, isKing ? kings | to : kings, -Side, Rules);
    }

    /// <summary> Finds all moves that the rules allow. </summary>
    /// <returns> The number of moves. </returns>
    public int FindMoves(Span<CheckersMove> moves)
    {
        var count = 0;
        for (var pieces = Own; pieces != 0; pieces &= pieces - 1)
        {
            var from = BitOperations.TrailingZeroCount(pieces);
            TakeOn(new CheckersMove(from, from, 0, 0, 0, false), (Kings >> from & 1) != 0, moves, ref count);
        }

        if (count > 0 && !Rules.HasFlag(CheckersRules.TakingIsFree))
            return count;

        var all = Own | Other;
        for (var pieces = Own; pieces != 0; pieces &= pieces - 1)
        {
            var from = BitOperations.TrailingZeroCount(pieces);
            var isKing = (Kings >> from & 1) != 0;
            foreach (var direction in Directions)
            {
                if (!isKing && direction.Row != Side)
                    continue;

                for (var to = GetNext(from, direction); to >= 0 && (all >> to & 1) == 0; to = GetNext(to, direction))
                {
                    Add(new CheckersMove(from, to, (UInt128)(uint)to, 1, 0, !isKing && IsLastRow(to)), moves, ref count);
                    if (!isKing || !Rules.HasFlag(CheckersRules.LongKings))
                        break;
                }
            }
        }

        return count;
    }

    /// <summary> Finds everything that the piece can take from where it is now, one after the other. </summary>
    /// <returns> False if there is nothing to take. </returns>
    private bool TakeOn(CheckersMove move, bool isKing, Span<CheckersMove> moves, ref int count)
    {
        // Pieces that were taken stay on the board until the move is over.
        var all = (Own | Other) & ~(1UL << move.From);
        var isFar = isKing && Rules.HasFlag(CheckersRules.LongKings);
        var canTake = false;
        foreach (var direction in Directions)
        {
            if (!isKing && direction.Row != Side && !Rules.HasFlag(CheckersRules.MenTakeBackwards))
                continue;

            var over = GetNext(move.To, direction);
            while (isFar && over >= 0 && (all >> over & 1) == 0)
                over = GetNext(over, direction);
            if (over < 0 || (Other & ~move.Takes & 1UL << over) == 0)
                continue;

            var first = GetNext(over, direction);
            var goesOn = false;
            for (var to = first; to >= 0 && (all >> to & 1) == 0; to = isFar ? GetNext(to, direction) : -1)
            {
                canTake = true;
                var next = Land(move, over, to, isKing);
                // In most rules, the move is over for a man that becomes a king.
                if (next.Crowns && !isKing && !Rules.HasFlag(CheckersRules.MenTakeBackwards) || next.StepCount >= MaximumSteps)
                {
                    Add(next, moves, ref count);
                    goesOn = true;
                }
                else if (TakeOn(next, isKing || next.Crowns, moves, ref count))
                    goesOn = true;
            }

            // A piece that can take more from one of the squares has to land there.
            if (goesOn)
                continue;
            for (var to = first; to >= 0 && (all >> to & 1) == 0; to = isFar ? GetNext(to, direction) : -1)
                Add(Land(move, over, to, isKing), moves, ref count);
        }

        return canTake;
    }

    private CheckersMove Land(CheckersMove move, int over, int to, bool isKing)
        => move with
        {
            To = to,
            Path = move.Path | (UInt128)(uint)to << move.StepCount * 6,
            StepCount = move.StepCount + 1,
            Takes = move.Takes | 1UL << over,
            Crowns = move.Crowns || !isKing && IsLastRow(to)
        };

    private static void Add(CheckersMove move, Span<CheckersMove> moves, ref int count)
    {
        if (count < moves.Length)
            moves[count++] = move;
    }

    private bool IsLastRow(int square)
        => square >> 3 == (Side > 0 ? 7 : 0);

    /// <summary> The next square in a direction, or -1 at the edge of the board. </summary>
    private static int GetNext(int square, (int File, int Row) direction)
    {
        var file = (square & 7) + direction.File;
        var row = (square >> 3) + direction.Row;
        return file is < 0 or > 7 || row is < 0 or > 7 ? -1 : row * 8 + file;
    }
}
