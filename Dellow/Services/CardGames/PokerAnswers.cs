namespace Dellow.Services.CardGames;

/// <summary>
/// What a move of the user is worth if somebody else can still bet or raise in this round. The user then pays or folds, whatever wins more
/// against all the cards that such a player can have.
/// </summary>
public sealed class PokerAnswers
{
    private const int Places = 64;
    /// <summary> Bets and raises of the others, as a part of the pot. </summary>
    private const double AnswerSize = 0.6;

    private readonly PokerSpot _spot;
    private readonly PokerOption _option;
    private readonly float[] _places;
    private readonly long _cost;
    /// <summary> How likely each of the others stays in, null if there is nothing to decide. </summary>
    private readonly double[]?[] _stays;
    /// <summary> How likely each of the others bets or raises, null if they can't. </summary>
    private readonly double[]?[] _raises;
    /// <summary> What each of the others would bet. </summary>
    private readonly long[] _bets;
    /// <summary> How likely each of the others stays in after a raise by somebody else. </summary>
    private readonly double[]?[][] _staysAfter;
    /// <summary> Those who act next come first. </summary>
    private readonly int[] _order;
    /// <summary> What paying wins against a raise by each of the others. </summary>
    private readonly double[] _paying;
    private readonly int[] _raiseCounts;
    private double _calm;
    private int _games;

    /// <param name="places"> How good every pair is now. </param>
    public PokerAnswers(PokerSpot spot, PokerOption option, float[] places)
    {
        (_spot, _option, _places) = (spot, option, places);
        _cost = option.To - spot.Bet;
        var others = spot.Opponents;
        _bets = new long[others.Length];
        _paying = new double[others.Length];
        _raiseCounts = new int[others.Length];
        _raises = new double[others.Length][];
        _staysAfter = new double[others.Length][][];
        _order = [.. Enumerable.Range(0, others.Length).OrderBy(index => others[index].ActsFirst)];

        var highest = Math.Max(option.To, spot.HighestBet);
        var pot = spot.Put + spot.FoldedPut + others.Sum(other => other.Put) + _cost;
        _stays = [.. others.Select(other => FindStays(other, highest, pot))];
        if (option.Move == PokerMove.Fold || spot.Money <= _cost)
            return;

        for (var index = 0; index < others.Length; index++)
        {
            var other = others[index];
            var toCall = Math.Max(0, highest - other.Bet);
            var canBet = option.Move == PokerMove.Check ? spot.Board.Length > 0 && !other.ActsFirst : toCall > 0;
            if (!canBet || other.Money <= toCall)
                continue;

            var raise = Math.Max(spot.Step, (long)(AnswerSize * (pot + toCall)));
            if (option.Move == PokerMove.Raise)
                raise = Math.Max(raise, option.To - spot.HighestBet);
            _bets[index] = Math.Min(highest + raise, other.Bet + other.Money);
            var action = new PokerAction(spot.Board.Length, PokerActionKind.Raise, toCall / (double)(pot + toCall), others.Length + 1);
            _raises[index] = [.. Enumerable.Range(0, Places).Select(place => PokerRanges.Chance(action, other.Habits, (place + 0.5) / Places))];
            var potAfter = pot + _bets[index] - other.Bet;
            _staysAfter[index] = [.. others.Select(another => FindStays(another, _bets[index], potAfter))];
        }
    }

    /// <summary> How often nobody bets or raises after the move. </summary>
    public double CalmPart
        => _games == 0 ? 1 : 1 - _raiseCounts.Sum() / (double)_games;

    /// <summary> Whether one of the others stays in after the move, if nobody else raises. </summary>
    public bool StaysIn(int index, int pair, double luck)
        => _stays[index] is not { } chances || luck < chances[PlaceOf(pair)];

    /// <summary> What the move wins on average. </summary>
    public double Value
    {
        get
        {
            if (_option.Move == PokerMove.Fold || _games == 0)
                return 0;

            var sum = _calm;
            for (var index = 0; index < _paying.Length; index++)
                sum += Math.Max(_paying[index], -(double)_cost * _raiseCounts[index]);
            return sum / _games;
        }
    }

    /// <summary> Null if this player has nothing to decide. </summary>
    private double[]? FindStays(PokerOpponent other, long highest, long pot)
    {
        var toCall = Math.Min(highest - other.Bet, other.Money);
        if (toCall <= 0 || _option.Move == PokerMove.Fold)
            return null;

        var price = toCall / (double)(pot + toCall);
        return [.. Enumerable.Range(0, Places).Select(place
            => PokerRanges.Stays(_spot.Board.Length == 0, price, _spot.Opponents.Length + 1, other.Habits, (place + 0.5) / Places))];
    }

    /// <summary> Adds one game, with one pair of cards for each of the others. </summary>
    /// <param name="ratings"> What the others have in the end. </param>
    /// <param name="luck"> Decides what the others do, from 0 to 1. </param>
    public void Add(int rating, int[] ratings, int[] pairs, double[] luck)
    {
        if (_option.Move == PokerMove.Fold)
            return;

        _games++;
        var highest = Math.Max(_option.To, _spot.HighestBet);
        foreach (var index in _order)
        {
            if (_raises[index] is not { } raises || luck[index] >= raises[PlaceOf(pairs[index])])
                continue;

            _raiseCounts[index]++;
            _paying[index] += Finish(_staysAfter[index], index, _bets[index], Math.Min(_bets[index] - _spot.Bet, _spot.Money), rating, ratings, pairs, luck);
            return;
        }

        _calm += Finish(_stays, -1, highest, _cost, rating, ratings, pairs, luck);
    }

    private int PlaceOf(int pair)
        => Math.Clamp((int)(_places[pair] * Places), 0, Places - 1);

    /// <summary> What the user wins from now on, if it goes on like this. </summary>
    private double Finish(double[]?[] stays, int raiser, long highest, long cost, int rating, int[] ratings, int[] pairs, double[] luck)
    {
        var put = _spot.Put + cost;
        var pot = (double)(_spot.Put + _spot.FoldedPut);
        var (isBeaten, sharedWith, paid) = (false, 1, 0L);
        for (var index = 0; index < ratings.Length; index++)
        {
            var other = _spot.Opponents[index];
            var theirs = other.Put;
            if (index == raiser || stays[index] is not { } chances || luck[index] < chances[PlaceOf(pairs[index])])
            {
                theirs += Math.Clamp(highest - other.Bet, 0, other.Money);
                isBeaten |= ratings[index] > rating;
                if (ratings[index] == rating)
                    sharedWith++;
                paid = Math.Max(paid, theirs);
            }

            pot += Math.Min(theirs, put);
        }

        // What nobody has matched comes back.
        var spent = Math.Clamp(paid - _spot.Put, 0, cost);
        return (isBeaten ? 0 : (pot + spent) / sharedWith) - spent;
    }
}
