using System.Collections.Concurrent;
using System.Numerics;
using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary>
/// Knows how every position ends that has only kings and no more than five of them. It is worked out backwards from the positions in
/// which somebody has lost. That takes a while, so it happens once in the background when a game comes near its end.
/// </summary>
public sealed class CheckersEndings
{
    private const int MostPieces = 5;
    /// <summary> From here on, it is likely that such a position comes up. </summary>
    private const int NearPieces = 12;
    private const int DarkSquares = 32;
    private const byte Unknown = 0;
    /// <summary> There are never more steps than this, so that they fit into the numbers. </summary>
    private const int MostSteps = 250;

    private static readonly ConcurrentDictionary<CheckersRules, Lazy<CheckersEndings>> Known = new();
    /// <summary> In how many ways a number of pieces, which comes second, can stand on a number of squares. </summary>
    private static readonly int[,] Ways = CountWays();
    /// <summary> For each number of pieces, all ways in which they can stand, in the order of <see cref="GetPlace(ulong)"/>. </summary>
    private static readonly ulong[][] Places = Enumerable.Range(0, MostPieces).Select(FindPlaces).ToArray();

    private readonly CheckersRules _rules;
    /// <summary>
    /// For each number of own and other pieces, one more than the number of steps until somebody has lost. It is even if the side that
    /// moves wins. Unknown is a draw.
    /// </summary>
    private readonly byte[]?[,] _steps = new byte[]?[MostPieces, MostPieces];
    /// <summary> All positions with up to so many pieces are worked out. </summary>
    private volatile int _ready = 1;

    private CheckersEndings(CheckersRules rules)
    {
        _rules = rules;
        // The game must not have to wait for it.
        new Thread(FindAll) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Dellow checkers endings" }.Start();
    }

    /// <summary> Starts to work it out if the game comes near its end. Null as long as that is far away. </summary>
    public static CheckersEndings? Find(CheckersPosition position)
        => BitOperations.PopCount(position.Own | position.Other) > NearPieces
            ? null
            : Known.GetOrAdd(position.Rules, rules => new Lazy<CheckersEndings>(() => new CheckersEndings(rules))).Value;

    /// <summary> In how many steps of both sides the side that moves wins, or zero and below, in how many it loses. Null is a draw. </summary>
    /// <returns> False if the position is not one of these, or not worked out yet. </returns>
    public bool TryFind(CheckersPosition position, out int? steps)
    {
        steps = null;
        var all = position.Own | position.Other;
        if ((all & ~position.Kings) != 0 || position.Own == 0 || position.Other == 0 || BitOperations.PopCount(all) > _ready)
            return false;

        var known = Read(position.Own, position.Other);
        steps = known == Unknown ? null : known % 2 == 0 ? known - 1 : 1 - known;
        return true;
    }

    /// <summary> The shortest way to win, or the longest to lose. In a draw, the move after which the other side can go wrong most easily. </summary>
    /// <returns> Null if the position is not one of these. </returns>
    public CheckersHint? FindBestMove(CheckersPosition position, CheckersMove[] moves, IEnumerable<ulong> earlier)
    {
        if (!TryFind(position, out var steps))
            return null;

        var seen = earlier.ToHashSet();
        var answers = new CheckersMove[CheckersPosition.MaximumMoves];
        return moves.Select(move => (Move: move, Rank: Rank(position.Move(move)))).MaxBy(entry => entry.Rank) is var best && steps is { } left
            ? new CheckersHint(best.Move, left > 0 ? WinScore.Win - left : -WinScore.Win - left, left > 0 ? (left + 1) / 2 : left / 2, Math.Abs(left))
            : new CheckersHint(best.Move, 0, null, MostPieces);

        double Rank(CheckersPosition next)
        {
            // Without a piece, the other side has lost at once.
            int? after = 0;
            if (next.Own != 0)
                TryFind(next, out after);
            if (after is { } left)
                return left > 0 ? -1000 + left : 1000 + left;

            var count = next.FindMoves(answers);
            var mistakes = 0;
            for (var index = 0; index < count; index++)
                if (TryFind(next.Move(answers[index]), out var end) && end > 0)
                    mistakes++;
            // The same positions again and again would end the game as a draw.
            return (double)mistakes / Math.Max(1, count) - (seen.Contains(next.Key) ? 0.5 : 0);
        }
    }

    private byte Read(ulong own, ulong other)
        => _steps[BitOperations.PopCount(own), BitOperations.PopCount(other)]![GetPlace(own, other)];

    private void FindAll()
    {
        try
        {
            // Something that is taken leads to a position with fewer pieces.
            for (var count = 2; count <= MostPieces; count++)
            {
                FindSteps(count);
                _ready = count;
            }
        }
        catch (Exception ex)
        {
            // An error in an own thread would close the game. Without this, the engine still looks ahead as far as it can.
            PluginLog.Error($"The endings of checkers could not be worked out: {ex}");
        }
    }

    private void FindSteps(int count)
    {
        for (var own = 1; own < count; own++)
            _steps[own, count - own] = new byte[Places[own].Length * Places[count - own].Length];

        // The positions that can be decided after each number of steps.
        var next = new List<(ulong Own, ulong Other)>?[MostSteps + 2];
        var moves = new CheckersMove[CheckersPosition.MaximumMoves];
        for (var pieces = 1; pieces < count; pieces++)
            foreach (var own in Places[pieces])
                foreach (var other in Places[count - pieces])
                    if ((own & other) == 0)
                        AddStart(own, other);

        for (var steps = 0; steps <= MostSteps; steps++)
        {
            foreach (var (own, other) in next[steps] ?? [])
            {
                ref var known = ref _steps[BitOperations.PopCount(own), BitOperations.PopCount(other)]![GetPlace(own, other)];
                if (known != Unknown || !EndsAfter(new CheckersPosition(own, other, own | other, 1, _rules), steps, moves))
                    continue;

                known = (byte)(steps + 1);
                AddEarlier(own, other, steps + 1);
            }

            next[steps] = null;
        }

        return;

        // Those that are over, and those in which something can be taken, because it is known what comes after that.
        void AddStart(ulong own, ulong other)
        {
            var position = new CheckersPosition(own, other, own | other, 1, _rules);
            var found = position.FindMoves(moves);
            if (found == 0)
                Add(0, own, other);
            for (var index = 0; index < found && moves[index].Takes != 0; index++)
                if (ReadAfter(position, moves[index]) is var known and not Unknown)
                    Add(known, own, other);
        }

        // A king can always go back the way it came, so the moves of the other side lead to the positions before this one.
        void AddEarlier(ulong own, ulong other, int steps)
        {
            var all = own | other;
            for (var left = other; left != 0; left &= left - 1)
            {
                var from = BitOperations.TrailingZeroCount(left);
                foreach (var (column, row) in Directions)
                    for (var (x, y) = ((from & 7) + column, (from >> 3) + row); x is >= 0 and < 8 && y is >= 0 and < 8; x += column, y += row)
                    {
                        var to = 1UL << (y << 3 | x);
                        if ((all & to) != 0)
                            break;

                        Add(steps, other ^ 1UL << from ^ to, own);
                        if (!_rules.HasFlag(CheckersRules.LongKings))
                            break;
                    }
            }
        }

        void Add(int steps, ulong own, ulong other)
        {
            if (steps <= MostSteps && _steps[BitOperations.PopCount(own), BitOperations.PopCount(other)]![GetPlace(own, other)] == Unknown)
                (next[steps] ??= []).Add((own, other));
        }
    }

    private static readonly (int Column, int Row)[] Directions = [(1, 1), (1, -1), (-1, 1), (-1, -1)];

    /// <summary> Whether it is decided after so many steps, if all positions that end sooner are known. </summary>
    private bool EndsAfter(CheckersPosition position, int steps, CheckersMove[] moves)
    {
        var count = position.FindMoves(moves);
        if (steps % 2 != 0)
        {
            for (var index = 0; index < count; index++)
                if (ReadAfter(position, moves[index]) is var known && known % 2 != 0 && known <= steps)
                    return true;
            return false;
        }

        // It is lost if every move lets the other side win.
        for (var index = 0; index < count; index++)
            if (ReadAfter(position, moves[index]) is var known && (known == Unknown || known % 2 != 0 || known > steps))
                return false;
        return steps > 0 || count == 0;
    }

    private byte ReadAfter(CheckersPosition position, CheckersMove move)
    {
        var next = position.Move(move);
        // Whoever has no piece left has lost.
        return next.Own == 0 ? (byte)1 : Read(next.Own, next.Other);
    }

    private static int GetPlace(ulong own, ulong other)
        => GetPlace(own) * Places[BitOperations.PopCount(other)].Length + GetPlace(other);

    private static int GetPlace(ulong pieces)
    {
        var place = 0;
        for (var count = 1; pieces != 0; pieces &= pieces - 1, count++)
            place += Ways[BitOperations.TrailingZeroCount(pieces) >> 1, count];
        return place;
    }

    private static int[,] CountWays()
    {
        var ways = new int[DarkSquares + 1, MostPieces + 1];
        for (var squares = 0; squares <= DarkSquares; squares++)
            for (var pieces = 0; pieces <= MostPieces; pieces++)
                ways[squares, pieces] = pieces == 0 ? 1 : squares == 0 ? 0 : ways[squares - 1, pieces - 1] + ways[squares - 1, pieces];
        return ways;
    }

    private static ulong[] FindPlaces(int count)
    {
        var places = new ulong[Ways[DarkSquares, count]];
        Add(0, count, 0);
        return places;

        void Add(ulong pieces, int left, int first)
        {
            if (left == 0)
            {
                places[GetPlace(pieces)] = pieces;
                return;
            }

            for (var square = first; square < DarkSquares; square++)
                // In every second row, the dark squares are one column further.
                Add(pieces | 1UL << (square * 2 + (square >> 2 & 1)), left - 1, square + 1);
        }
    }
}
