using System.Collections.Concurrent;
using System.Threading;

namespace Dellow.Services.CardGames;

/// <summary> One way in which the missing open cards can come, with all pairs of cards in the order of how good they are at the end. </summary>
public sealed class PokerRunout
{
    /// <summary> How finely hands are told apart in the round after this one. Every step is there three times, for the draws. </summary>
    private const int Steps = 24;
    public const int Groups = 3 * Steps;

    /// <summary> The pairs that are still possible, from the worst to the best. Places in <see cref="PokerRanges.Pairs"/>. </summary>
    public readonly int[] Pairs;
    public readonly byte[] First;
    public readonly byte[] Second;
    /// <summary> For each of them, where the pairs that are exactly as good begin and end. </summary>
    public readonly int[] TieStart;
    public readonly int[] TieEnd;
    /// <summary> For each of them, which hands look the same to somebody in the next round. Null if there is no next round. </summary>
    public readonly byte[]? NextGroups;
    /// <summary> For each of them, how good it is in the next round, from 0 to 1. </summary>
    public readonly float[]? NextPlaces;

    private PokerRunout(ReadOnlySpan<int> cards, int nextCount)
    {
        var final = PokerRanges.RankMade(cards);
        var mask = 0ul;
        foreach (var card in cards)
            mask |= 1ul << card;
        Pairs = new int[(CardTable.DeckSize - 5) * (CardTable.DeckSize - 6) / 2];
        var keys = new float[Pairs.Length];
        var count = 0;
        for (var pair = 0; pair < PokerRanges.Pairs.Length; pair++)
        {
            var (first, second) = PokerRanges.Pairs[pair];
            if ((mask & ((1ul << first) | (1ul << second))) == 0)
                (Pairs[count], keys[count++]) = (pair, final[pair]);
        }

        Array.Sort(keys, Pairs);
        First = Array.ConvertAll(Pairs, pair => (byte)PokerRanges.Pairs[pair].First);
        Second = Array.ConvertAll(Pairs, pair => (byte)PokerRanges.Pairs[pair].Second);
        TieStart = new int[count];
        TieEnd = new int[count];
        for (var start = 0; start < count;)
        {
            var end = start + 1;
            while (end < count && keys[end] == keys[start])
                end++;
            TieStart.AsSpan(start, end - start).Fill(start);
            TieEnd.AsSpan(start, end - start).Fill(end);
            start = end;
        }

        if (nextCount == 0)
            return;

        var next = cards[..nextCount];
        var places = nextCount == 5 ? final : PokerRanges.RankMade(next);
        NextPlaces = Array.ConvertAll(Pairs, pair => places[pair]);
        NextGroups = new byte[count];
        for (var index = 0; index < count; index++)
            NextGroups[index] = (byte)(Steps * (nextCount == 5 ? 0 : DrawOf(next, First[index], Second[index]))
                                       + Math.Min(Steps - 1, (int)(NextPlaces[index] * Steps)));
    }

    /// <returns> 0 for nothing, 1 if some cards still make a straight, and 2 if one more card makes a flush. </returns>
    private static int DrawOf(ReadOnlySpan<int> board, int first, int second)
    {
        Span<int> suits = stackalloc int[4];
        suits.Clear();
        var ranks = 0;
        foreach (var card in board)
        {
            suits[CardTable.SuitOf(card)]++;
            ranks |= PokerHand.BitOf(card);
        }

        suits[CardTable.SuitOf(first)]++;
        suits[CardTable.SuitOf(second)]++;
        if (suits[CardTable.SuitOf(first)] == 4 || suits[CardTable.SuitOf(second)] == 4)
            return 2;

        var own = ranks | PokerHand.BitOf(first) | PokerHand.BitOf(second);
        if (PokerHand.StraightOf(own) > 0)
            return 0;
        var outs = 0;
        for (var bit = 1; bit < 1 << 13; bit <<= 1)
            if (PokerHand.StraightOf(own | bit) > PokerHand.StraightOf(ranks | bit))
                outs++;
        return outs >= 2 ? 1 : 0;
    }

    private static readonly ConcurrentDictionary<(ulong Board, int Number), PokerRunout> Known = new();
    /// <summary> About 20 KB each. </summary>
    private const int MostKnown = 6_000;

    /// <summary> The same number always gives the same cards. With all cards open, there is only number 0. </summary>
    public static PokerRunout Get(ReadOnlySpan<int> board, int number)
    {
        var mask = 0ul;
        foreach (var card in board)
            mask |= 1ul << card;
        // With one card missing, every card gets its turn, and then the same again.
        if (board.Length == 4)
            number %= CardTable.DeckSize - 4;
        if (Known.TryGetValue((mask, number), out var known))
            return known;

        if (Known.Count >= MostKnown)
            Known.Clear();
        Span<int> cards = stackalloc int[5];
        board.CopyTo(cards);
        if (board.Length < 5)
        {
            // The next card goes through all cards in turn, in a mixed order. Luck then matters less than with random cards.
            var free = new int[CardTable.DeckSize - board.Length];
            var count = 0;
            for (var card = 0; card < CardTable.DeckSize; card++)
                if ((mask & (1ul << card)) == 0)
                    free[count++] = card;
            new Random(number / count).Shuffle(free);
            var next = number % count;
            cards[board.Length] = free[next];
            var random = new Random(number);
            for (var index = board.Length + 1; index < 5; index++)
            {
                (free[next], free[count - 1]) = (free[count - 1], free[next]);
                next = random.Next(--count);
                cards[index] = free[next];
            }
        }

        return Known[(mask, number)] = new PokerRunout(cards, board.Length == 5 ? 0 : board.Length + 1);
    }
}
