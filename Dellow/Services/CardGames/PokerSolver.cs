using System.Threading;

namespace Dellow.Services.CardGames;

/// <param name="Share"> How much of the pot the user wins on average if everybody stays in until the end. </param>
/// <param name="Current"> What the user has now. </param>
/// <param name="Kinds"> How likely the user ends up with each kind of hand. </param>
public sealed record PokerChances(double Share, PokerHandKind Current, double[] Kinds);

public enum PokerMove
{
    Fold,
    Check,
    Call,
    Raise
}

/// <param name="RaiseTo"> The bet to raise to. 0 if it is another move. </param>
/// <param name="NeededShare"> With a smaller share, paying to stay in loses money. 0 if it costs nothing. </param>
public sealed record PokerAdvice(PokerMove Move, long RaiseTo, double NeededShare);

/// <summary>
/// Plays the hand to its end many times with random cards for everything the user can't see. Others who have raised
/// get the better one of two random hands, because they rarely raise with nothing.
/// </summary>
public static class PokerSolver
{
    private const int Games = 120_000;

    /// <exception cref="OperationCanceledException" />
    public static PokerChances Solve(PokerSpot spot, CancellationToken token)
    {
        var random = new Random(1);
        var deck = Enumerable.Range(0, CardTable.DeckSize).Except(spot.Hand).Except(spot.Board).ToArray();
        var missing = 5 - spot.Board.Length;
        var handsNeeded = spot.Opponents + spot.Raisers;
        Span<int> own = stackalloc int[7];
        Span<int> other = stackalloc int[7];
        spot.Hand.CopyTo(own);
        spot.Board.CopyTo(own[2..]);
        spot.Board.CopyTo(other[2..]);
        var known = 2 + spot.Board.Length;
        var kinds = new double[Enum.GetValues<PokerHandKind>().Length];
        var share = 0d;
        for (var game = 0; game < Games; game++)
        {
            if (game % 4096 == 0)
                token.ThrowIfCancellationRequested();

            for (var index = 0; index < 2 * handsNeeded + missing; index++)
            {
                var pick = random.Next(index, deck.Length);
                (deck[index], deck[pick]) = (deck[pick], deck[index]);
            }

            for (var index = 0; index < missing; index++)
                own[known + index] = other[known + index] = deck[2 * handsNeeded + index];
            var rating = PokerHand.Rate(own);
            kinds[(int)PokerHand.KindOf(rating)]++;

            var (isBeaten, sharedWith) = (false, 1);
            for (var opponent = 0; opponent < spot.Opponents && !isBeaten; opponent++)
            {
                var first = 2 * opponent;
                if (opponent < spot.Raisers)
                {
                    var second = 2 * (spot.Opponents + opponent);
                    if (RateStart(deck[second], deck[second + 1], other[..known]) > RateStart(deck[first], deck[first + 1], other[..known]))
                        first = second;
                }

                (other[0], other[1]) = (deck[first], deck[first + 1]);
                var otherRating = PokerHand.Rate(other);
                isBeaten = otherRating > rating;
                if (otherRating == rating)
                    sharedWith++;
            }

            if (!isBeaten)
                share += 1d / sharedWith;
        }

        for (var kind = 0; kind < kinds.Length; kind++)
            kinds[kind] /= Games;
        return new PokerChances(share / Games, PokerHand.KindOf(PokerHand.Rate(own[..known])), kinds);
    }

    public static PokerAdvice Advise(PokerSpot spot, double share)
    {
        var needed = spot.ToCall > 0 ? spot.ToCall / (double)(spot.Pot + spot.ToCall) : 0;
        var fairShare = 1d / (spot.Opponents + 1);
        // Well above what everybody would win with equal cards.
        var isStrong = share >= fairShare + (1 - fairShare) / 4;
        if (isStrong && spot.CanRaise && share > needed)
        {
            // Two thirds of the pot, which makes it expensive for others to wait for a better card.
            var raise = spot.HighestBet + (spot.Pot + spot.ToCall) * 2 / 3;
            // All in is the only bet that does not have to be a multiple of the step.
            var steps = Math.Max(raise / spot.Step, (spot.LeastRaise + spot.Step - 1) / spot.Step);
            return new PokerAdvice(PokerMove.Raise, Math.Min(steps * spot.Step, spot.MostRaise), needed);
        }

        return new PokerAdvice(spot.ToCall == 0 ? PokerMove.Check : share >= needed ? PokerMove.Call : PokerMove.Fold, 0, needed);
    }

    /// <summary> How good two cards look before the rest is there. </summary>
    private static int RateStart(int first, int second, Span<int> cards)
    {
        if (cards.Length > 2)
        {
            (cards[0], cards[1]) = (first, second);
            return PokerHand.Rate(cards);
        }

        var (high, low) = (HeightOf(first), HeightOf(second));
        if (high < low)
            (high, low) = (low, high);
        if (high == low)
            return 40 + 4 * high;
        return 2 * high + low + (CardTable.SuitOf(first) == CardTable.SuitOf(second) ? 4 : 0) + Math.Max(0, 5 - (high - low));
    }

    private static int HeightOf(int card)
        => CardTable.RankOf(card) is 0 ? 14 : CardTable.RankOf(card) + 1;
}
