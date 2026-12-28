using System.Threading;

namespace Dellow.Services.CardGames;

/// <summary>
/// Plays a hand on to its end after a move, with the bets of the later rounds. Everybody bets and folds in there by simple rules:
/// the others as often as they usually do, and the user by what their cards are worth against that.
/// </summary>
public sealed class PokerPlayout
{
    /// <summary> Bets in later rounds, as a part of the pot. </summary>
    private const double BetSize = 0.6;
    /// <summary> How much better than the others the user has to be to bet. </summary>
    private const double BetEdge = 0.15;

    private readonly PokerSpot _spot;
    /// <summary> What is open after each later round, with how good every pair is then. </summary>
    private readonly float[][] _places;
    private readonly int _ownPair;
    private readonly long[] _put;
    private readonly long[] _money;
    private readonly bool[] _isIn;

    /// <param name="cards"> All five open cards, the known ones first. </param>
    public PokerPlayout(PokerSpot spot, ReadOnlySpan<int> cards)
    {
        _spot = spot;
        _ownPair = PokerRanges.IndexOf(spot.Hand[0], spot.Hand[1]);
        var places = new List<float[]>();
        for (var count = Math.Max(3, spot.Board.Length + 1); count <= 5; count++)
            places.Add(PokerRanges.RankMade(cards[..count]));
        _places = [.. places];
        _put = new long[spot.Opponents.Length];
        _money = new long[spot.Opponents.Length];
        _isIn = new bool[spot.Opponents.Length];
    }

    /// <summary> What the user wins from now on, with one pair of cards for each of the others. </summary>
    /// <param name="staysIn"> Who goes on after the move. </param>
    /// <param name="ratings"> What the others have in the end. </param>
    /// <param name="hasLaterBets"> Whether there is more betting. Otherwise, the cards are only compared. </param>
    public double Play(PokerOption option, ReadOnlySpan<bool> staysIn, ReadOnlySpan<int> pairs, int ownRating, ReadOnlySpan<int> ratings,
        bool hasLaterBets, Random random)
    {
        var highest = Math.Max(option.To, _spot.HighestBet);
        var ownPut = _spot.Put + option.To - _spot.Bet;
        var ownMoney = _spot.Money - (option.To - _spot.Bet);
        for (var index = 0; index < _put.Length; index++)
        {
            var opponent = _spot.Opponents[index];
            var paid = staysIn[index] ? Math.Clamp(highest - opponent.Bet, 0, opponent.Money) : 0;
            (_isIn[index], _put[index], _money[index]) = (staysIn[index], opponent.Put + paid, opponent.Money - paid);
        }

        if (hasLaterBets)
            foreach (var places in _places)
                if (!PlayRound(places, pairs, ref ownPut, ref ownMoney, random))
                    // The user has folded.
                    return _spot.Put - ownPut;

        var (isBeaten, sharedWith, most) = (false, 1, 0L);
        for (var index = 0; index < _put.Length; index++)
        {
            most = Math.Max(most, _put[index]);
            if (!_isIn[index])
                continue;
            isBeaten |= ratings[index] > ownRating;
            if (ratings[index] == ownRating)
                sharedWith++;
        }

        // What nobody has matched comes back.
        ownPut = Math.Min(ownPut, Math.Max(most, _spot.Put));
        if (isBeaten)
            return _spot.Put - ownPut;
        var pot = ownPut + _spot.FoldedPut;
        foreach (var put in _put)
            pot += Math.Min(put, ownPut);
        return pot / (double)sharedWith - (ownPut - _spot.Put);
    }

    /// <returns> False if the user folds. </returns>
    private bool PlayRound(float[] places, ReadOnlySpan<int> pairs, ref long ownPut, ref long ownMoney, Random random)
    {
        var others = 0;
        var pot = ownPut + _spot.FoldedPut;
        for (var index = 0; index < _put.Length; index++)
        {
            pot += _put[index];
            if (_isIn[index])
                others++;
        }

        if (others == 0)
            return true;

        var ownPlace = places[_ownPair];
        // First those who act before the user, then the user, then the others.
        for (var turn = 0; turn < 3; turn++)
        {
            if (turn == 1)
            {
                if (ownMoney <= 0 || Math.Pow(ownPlace, others) < 1d / (others + 1) + BetEdge)
                    continue;

                var bet = Math.Min(ownMoney, (long)(BetSize * pot));
                (ownPut, ownMoney) = (ownPut + bet, ownMoney - bet);
                Answer(places, pairs, -1, bet, pot + bet, random);
                return true;
            }

            for (var index = 0; index < _put.Length; index++)
            {
                if (!_isIn[index] || _money[index] <= 0 || _spot.Opponents[index].ActsFirst != (turn == 0))
                    continue;

                var habits = _spot.Opponents[index].Habits;
                if (random.NextDouble() >= PokerRanges.Chance(new PokerAction(3, PokerActionKind.Raise, 0), habits, places[pairs[index]]))
                    continue;

                var bet = Math.Min(_money[index], (long)(BetSize * pot));
                (_put[index], _money[index]) = (_put[index] + bet, _money[index] - bet);
                if (ownMoney > 0)
                {
                    var price = Math.Min(bet, ownMoney);
                    // Somebody who bets has one of their better pairs. This is how often the user beats those.
                    var chance = Math.Clamp((ownPlace - (1 - habits.Bet)) / habits.Bet, 0.05, 0.95);
                    if (chance < price / (double)(pot + bet + price))
                        return false;
                    (ownPut, ownMoney) = (ownPut + price, ownMoney - price);
                }

                Answer(places, pairs, index, bet, pot + bet, random);
                return true;
            }
        }

        return true;
    }

    /// <summary> Everybody else pays for a bet or gives up. </summary>
    private void Answer(float[] places, ReadOnlySpan<int> pairs, int better, long bet, long pot, Random random)
    {
        for (var index = 0; index < _put.Length; index++)
        {
            if (index == better || !_isIn[index] || _money[index] <= 0)
                continue;

            var price = Math.Min(bet, _money[index]);
            if (random.NextDouble() >= PokerRanges.Stays(false, price / (double)(pot + price), _spot.Opponents[index].Habits, places[pairs[index]]))
                _isIn[index] = false;
            else
                (_put[index], _money[index]) = (_put[index] + price, _money[index] - price);
        }
    }
}
