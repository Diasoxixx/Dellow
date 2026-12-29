using System.Collections.Concurrent;
using System.Threading;

namespace Dellow.Services.CardGames;

/// <summary> Guesses which two cards somebody has from what they did. </summary>
public static class PokerRanges
{
    /// <summary> All pairs of two cards. </summary>
    public static readonly (int First, int Second)[] Pairs =
        [.. from second in Enumerable.Range(1, CardTable.DeckSize - 1) from first in Enumerable.Range(0, second) select (first, second)];

    // These numbers fit to thousands of hands that people played online for small stakes. In many of them, the cards of a player are known,
    // because they had to be shown at the end. The hands are in the PHH dataset of the University of Toronto.
    /// <summary> The usual price that the habits are about. </summary>
    private const double UsualPrice = 0.21;
    private const double UsualStartPrice = 0.24;
    /// <summary> Almost everybody pays such a small price. </summary>
    private const double SmallPrice = 0.045;
    private const double SmallStartPrice = 0.09;
    private const double Blur = 0.23;
    private const double StartBlur = 0.18;
    private const double RaiseStartBlur = 0.11;
    private const double BetBlur = 0.09;
    private const double RaiseBlur = 0.06;
    private const double SimpleBlur = 0.08;
    private const double SimplePrice = 0.3;
    /// <summary> How likely somebody bets with a good pair, besides the bets that they make with any pair. </summary>
    private const double GoodBets = 0.5;
    /// <summary> The more people are still in, the better a pair has to be. Each one after the second does this much. </summary>
    private const double StayFear = 1.57;
    private const double StartStayFear = 1.75;
    private const double BetFear = 0.72;
    private const double RaiseFear = 0.45;
    private const int MostCounted = 2;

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
            var bets = isStart ? RaisesAtStart(habits.StartRaise, place) : Bets(action, habits, place);
            return action.Kind == PokerActionKind.Raise ? bets : 1 - bets;
        }

        var stays = Stays(isStart, action.Price, action.Players, habits, place);
        var raises = Math.Min(stays, isStart ? RaisesAtStart(habits.StartRaise, place) : RaisesBet(action, habits, place));
        return action.Kind switch
        {
            PokerActionKind.Raise => raises,
            PokerActionKind.Fold => 1 - stays,
            _ => Math.Max(0.02, stays - raises)
        };
    }

    /// <summary> How likely somebody pays this price to stay in. </summary>
    /// <param name="players"> How many are still in, with this one. </param>
    public static double Stays(bool isStart, double price, int players, PokerHabits habits, double place)
    {
        var (usual, small) = isStart ? (UsualStartPrice, SmallStartPrice) : (UsualPrice, SmallPrice);
        var often = Math.Pow(isStart ? habits.StartStay : habits.Stay,
            Math.Max(0.05, (price - small) / (usual - small)) * Math.Pow(isStart ? StartStayFear : StayFear, CountOthers(players)));
        return Math.Clamp(1.04 * Above(place, 1 - often, isStart ? StartBlur : Blur), 0.002, 0.99);
    }

    /// <summary> How many there are besides one other player. </summary>
    private static int CountOthers(int players)
        => Math.Clamp(players - 2, 0, MostCounted);

    private static double RaisesAtStart(double often, double place)
        => 0.003 + 0.6 * Above(place, 1 - often, RaiseStartBlur);

    /// <summary> Raising the bet of somebody else is mostly done with the best pairs, and seldom if the bet was large. </summary>
    private static double RaisesBet(PokerAction action, PokerHabits habits, double place)
    {
        var often = habits.Raise * Math.Pow(RaiseFear, CountOthers(action.Players)) * Math.Exp(-5.5 * (action.Price - 0.25));
        return Math.Max(0.002, 0.26 * often + 0.8 * Above(place, 1 - 0.15 * often, RaiseBlur));
    }

    /// <summary> A part of the bets is made with any pair, and the more so once all cards are open. The others are made with a good one. </summary>
    private static double Bets(PokerAction action, PokerHabits habits, double place)
    {
        var often = habits.Bet * Math.Pow(BetFear, CountOthers(action.Players));
        var any = Math.Min(0.95, (action.BoardCount < 5 ? 0.3 : 0.65) * habits.Bluff / PokerHabits.UsualBluff);
        return Math.Min(0.97, 0.01 + any * often + GoodBets * Above(place, 1 - (1 - any) * often / GoodBets, BetBlur));
    }

    /// <summary>
    /// The same as <see cref="Bets"/> without bluffs, for a quick game to the end in which the user does not play well enough to find
    /// out about them. With bluffs, the user would lose much more in it than in a real game.
    /// </summary>
    public static double BetsSimply(PokerHabits habits, double place)
        => 0.03 + 0.85 * Above(place, 1 - habits.Bet, SimpleBlur);

    /// <summary> The same as <see cref="Stays"/> for that quick game. </summary>
    public static double StaysSimply(double price, PokerHabits habits, double place)
        => 0.03 + 0.96 * Above(place, 1 - Math.Pow(habits.Stay, price / SimplePrice), SimpleBlur);

    /// <summary> Goes from 0 to 1 around the limit, because nobody plays exactly by such a rule. </summary>
    private static double Above(double place, double limit, double blur)
        => 1 / (1 + Math.Exp((limit - place) / blur));
}
