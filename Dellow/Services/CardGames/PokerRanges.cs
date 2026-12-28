using System.Collections.Concurrent;
using System.Threading;

namespace Dellow.Services.CardGames;

/// <summary> Guesses which two cards somebody has from what they did. </summary>
public static class PokerRanges
{
    /// <summary> All pairs of two cards. </summary>
    public static readonly (int First, int Second)[] Pairs =
        [.. from second in Enumerable.Range(1, CardTable.DeckSize - 1) from first in Enumerable.Range(0, second) select (first, second)];

    /// <summary> The usual price that the habits are about. </summary>
    private const double UsualPrice = 0.3;
    /// <summary> How much less often people pay for a bet that is larger than the pot. </summary>
    private const double SizeFear = 0.2;
    private const double MostSize = 15;
    private const double Blur = 0.16;

    private static float[]? _start;
    private static readonly ConcurrentDictionary<(ulong Board, int Tries), float[]> Known = new();
    private const int MostKnown = 100;

    /// <summary>
    /// How good each pair is with these open cards, from 0 for the worst to 1 for the best of all.
    /// Draws count as well, because the open cards that are missing are tried out.
    /// </summary>
    /// <param name="tries"> How often the missing cards are tried out. </param>
    public static float[] Rank(ReadOnlySpan<int> board, int tries, CancellationToken token)
    {
        if (board.Length == 0)
            return _start ??= RankFresh(board, 500, token);

        var key = (0ul, tries);
        foreach (var card in board)
            key.Item1 |= 1ul << card;
        if (Known.TryGetValue(key, out var known))
            return known;

        if (Known.Count >= MostKnown)
            Known.Clear();
        return Known[key] = RankFresh(board, tries, token);
    }

    /// <summary> The place of two cards in <see cref="Pairs"/>. </summary>
    public static int IndexOf(int one, int other)
    {
        var (first, second) = (Math.Min(one, other), Math.Max(one, other));
        return second * (second - 1) / 2 + first;
    }

    /// <summary> How good each pair is with exactly these open cards. What can still come is left out, which makes it fast. </summary>
    public static float[] RankMade(ReadOnlySpan<int> board)
    {
        Span<int> cards = stackalloc int[2 + board.Length];
        board.CopyTo(cards[2..]);
        var used = 0ul;
        foreach (var card in board)
            used |= 1ul << card;
        var ratings = new int[Pairs.Length];
        var order = new int[Pairs.Length];
        var count = 0;
        for (var pair = 0; pair < Pairs.Length; pair++)
        {
            (cards[0], cards[1]) = Pairs[pair];
            if ((used & ((1ul << cards[0]) | (1ul << cards[1]))) != 0)
                continue;

            ratings[count] = PokerHand.Rate(cards);
            order[count++] = pair;
        }

        Array.Sort(ratings, order, 0, count);
        var places = new float[Pairs.Length];
        for (var start = 0; start < count;)
        {
            var end = start + 1;
            while (end < count && ratings[end] == ratings[start])
                end++;
            var place = (start + end) / (2f * count);
            for (; start < end; start++)
                places[order[start]] = place;
        }

        return places;
    }

    private static float[] RankFresh(ReadOnlySpan<int> board, int tries, CancellationToken token)
    {
        var random = new Random(1);
        var missing = 5 - board.Length;
        var free = new List<int>();
        for (var card = 0; card < CardTable.DeckSize; card++)
            if (!board.Contains(card))
                free.Add(card);
        var deck = free.ToArray();

        Span<int> cards = stackalloc int[7];
        board.CopyTo(cards[2..]);
        var sums = new double[Pairs.Length];
        var counts = new int[Pairs.Length];
        var ratings = new int[Pairs.Length];
        var order = new int[Pairs.Length];
        for (var attempt = missing == 0 ? tries - 1 : 0; attempt < tries; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var used = 0ul;
            for (var index = 0; index < missing; index++)
            {
                var pick = random.Next(index, deck.Length);
                (deck[index], deck[pick]) = (deck[pick], deck[index]);
                cards[2 + board.Length + index] = deck[index];
            }

            foreach (var card in cards[2..])
                used |= 1ul << card;
            var count = 0;
            for (var pair = 0; pair < Pairs.Length; pair++)
            {
                (cards[0], cards[1]) = Pairs[pair];
                if ((used & ((1ul << cards[0]) | (1ul << cards[1]))) != 0)
                    continue;

                ratings[count] = PokerHand.Rate(cards);
                order[count++] = pair;
            }

            AddPlaces(ratings, order, count, sums, counts);
        }

        var averages = new double[Pairs.Length];
        for (var pair = 0; pair < Pairs.Length; pair++)
            averages[pair] = counts[pair] == 0 ? -1 : sums[pair] / counts[pair];
        if (board.Length == 0)
            EvenOutSuits(averages);

        // The averages lie close together. What counts is how many pairs are worse.
        var total = 0;
        for (var pair = 0; pair < Pairs.Length; pair++)
            if (averages[pair] >= 0)
                (order[total++], averages[total - 1]) = (pair, averages[pair]);
        var places = new double[Pairs.Length];
        var one = new int[Pairs.Length];
        AddPlaces(averages, order, total, places, one);
        return Array.ConvertAll(places, place => (float)place);
    }

    /// <summary> Adds the place of each entry among all of them, from 0 to 1. The same value shares a place. </summary>
    private static void AddPlaces<T>(T[] values, int[] owners, int count, double[] sums, int[] counts) where T : IEquatable<T>
    {
        Array.Sort(values, owners, 0, count);
        for (var start = 0; start < count;)
        {
            var end = start + 1;
            while (end < count && values[end].Equals(values[start]))
                end++;
            var place = (start + end) / (2d * count);
            for (; start < end; start++)
            {
                sums[owners[start]] += place;
                counts[owners[start]]++;
            }
        }
    }

    /// <summary> Before there are open cards, it only matters whether both cards have the same suit. </summary>
    private static void EvenOutSuits(double[] averages)
    {
        foreach (var group in Enumerable.Range(0, Pairs.Length).GroupBy(pair =>
                 {
                     var (first, second) = Pairs[pair];
                     var (one, other) = (CardTable.RankOf(first), CardTable.RankOf(second));
                     return (Math.Min(one, other), Math.Max(one, other), CardTable.SuitOf(first) == CardTable.SuitOf(second));
                 }).ToArray())
        {
            var average = group.Average(pair => averages[pair]);
            foreach (var pair in group)
                averages[pair] = average;
        }
    }

    /// <summary> How likely somebody with a pair of this place does this. </summary>
    public static double Chance(PokerAction action, PokerHabits habits, double place)
    {
        var isStart = action.BoardCount == 0;
        if (action.Price <= 0)
        {
            var bets = Raises(isStart ? habits.StartRaise : habits.Bet, place);
            return action.Kind == PokerActionKind.Raise ? bets : 1 - bets;
        }

        var stays = Stays(isStart, action.Price, habits, place);
        var raises = Math.Min(stays, Raises(isStart ? habits.StartRaise : habits.Raise, place));
        return action.Kind switch
        {
            PokerActionKind.Raise => raises,
            PokerActionKind.Fold => 1 - stays,
            _ => Math.Max(0.02, stays - raises)
        };
    }

    /// <summary> How likely somebody pays this price to stay in. </summary>
    public static double Stays(bool isStart, double price, PokerHabits habits, double place)
    {
        // The price is never above a half, however large the bet is. Compared to the pot before it, it shows how much is at risk.
        var size = price < 0.5 ? Math.Min(MostSize, price / (1 - 2 * price)) : MostSize;
        var often = Math.Pow(isStart ? habits.StartStay : habits.Stay, price / UsualPrice * (1 + SizeFear * Math.Max(0, size - 1)));
        return 0.03 + 0.96 * Above(place, 1 - often);
    }

    private static double Raises(double often, double place)
        => 0.03 + 0.85 * Above(place, 1 - often);

    /// <summary> Goes from 0 to 1 around the limit, because nobody plays exactly by such a rule. </summary>
    private static double Above(double place, double limit)
        => 1 / (1 + Math.Exp((limit - place) / (Blur / 2)));
}
