using System.Threading;

namespace Dellow.Services.CardGames;

public enum BlackjackMove
{
    Stand,
    Hit,
    Double,
    Split,
    Surrender
}

/// <param name="Moves"> What each move wins or loses on average, as a part of the bet. The best one is first. </param>
/// <param name="DealerBust"> How likely the dealer goes over 21. </param>
/// <param name="HitBust"> How likely one more card brings the user over 21. </param>
public sealed record BlackjackAdvice(IReadOnlyList<(BlackjackMove Move, double Value)> Moves, double DealerBust, double HitBust);

/// <summary>
/// Finds the best move in blackjack. The deck is new in every round, so all cards that are not open are equally likely to come next.
/// The dealer stands on every 17 and has already made sure that there is no blackjack.
/// </summary>
public sealed class BlackjackSolver
{
    private const int Values = 10;
    private const int Ten = 9;
    /// <summary> The results of the dealer: 17 to 21, and over. </summary>
    private const int Results = 6;
    private const int Bust = 5;

    /// <summary> How many cards of each value nobody has seen. 0 is the ace, 9 is everything that counts as ten. </summary>
    private readonly int[] _unseen = new int[Values];
    private int _unseenCount;
    private readonly int _dealerValue;
    /// <summary> The value that the hidden card can't have, because the dealer would have a blackjack. -1 if it can be any. </summary>
    private readonly int _excluded;
    private readonly int _charlieCards;
    private readonly CancellationToken _token;

    /// <summary> The key is the cards that were drawn since the start. </summary>
    private readonly Dictionary<ulong, double[]> _dealer = [];
    private readonly Dictionary<(ulong Drawn, int Total, bool IsSoft, int Count, bool CanDouble), double> _hands = [];
    private ulong _drawn;

    private BlackjackSolver(BlackjackSpot spot, CancellationToken token)
    {
        Array.Fill(_unseen, 4);
        _unseen[Ten] = 16;
        foreach (var card in spot.Seen)
            _unseen[ValueOf(card)]--;
        _unseenCount = _unseen.Sum();
        _dealerValue = ValueOf(spot.DealerCard);
        _excluded = _dealerValue switch { 0 => Ten, Ten => 0, _ => -1 };
        _charlieCards = spot.CharlieCards;
        _token = token;
    }

    /// <exception cref="OperationCanceledException" />
    public static BlackjackAdvice Solve(BlackjackSpot spot, CancellationToken token)
        => new BlackjackSolver(spot, token).Solve(spot);

    /// <summary>
    /// What a bet of 1 wins on average with these rules before the cards are dealt, if every move is the best one.
    /// Worked out with this solver over all first cards. It is the same in every round, because the deck is always new.
    /// </summary>
    public static double EdgeOf(BlackjackRules rules)
        => (rules.Split == BlackjackSplit.Never, rules.CharlieCards) switch
        {
            (false, 5) => 0.0132,
            (false, 6) => 0.0024,
            (false, _) => 0.0016,
            (true, 5) => 0.0093,
            (true, 6) => -0.0024,
            (true, _) => -0.0033
        };

    /// <summary> What a hand counts, and whether an ace in it counts as eleven. </summary>
    public static (int Total, bool IsSoft) Count(IEnumerable<int> cards)
    {
        var hand = (Total: 0, IsSoft: false);
        foreach (var card in cards)
            hand = Add(hand.Total, hand.IsSoft, ValueOf(card));
        return hand;
    }

    private static int ValueOf(int card)
        => Math.Min(CardTable.RankOf(card), Ten);

    private static (int Total, bool IsSoft) Add(int total, bool isSoft, int value)
    {
        total += value + 1;
        if (value == 0 && total + 10 <= 21)
            return (total + 10, true);
        return isSoft && total > 21 ? (total - 10, false) : (total, isSoft);
    }

    private BlackjackAdvice Solve(BlackjackSpot spot)
    {
        var (total, isSoft) = Count(spot.Hand);
        var moves = new List<(BlackjackMove Move, double Value)>
        {
            (BlackjackMove.Stand, Stand(total)),
            (BlackjackMove.Hit, Hit(total, isSoft, spot.Hand.Length))
        };
        if (spot.CanDouble)
            moves.Add((BlackjackMove.Double, Double(total, isSoft, spot.Hand.Length)));
        if (spot.CanSplit)
            moves.Add((BlackjackMove.Split, Split(ValueOf(spot.Hand[0]), spot.CanDoubleAfterSplit)));
        if (spot.CanSurrender)
            moves.Add((BlackjackMove.Surrender, -0.5));
        return new BlackjackAdvice(moves.OrderByDescending(move => move.Value).ToArray(), PlayDealer()[Bust],
            Average(value => Add(total, isSoft, value).Total > 21 ? 1 : 0));
    }

    /// <summary> What a hand is worth when it has just got a card. </summary>
    private double Play(int total, bool isSoft, int count, bool canDouble)
    {
        if (total > 21)
            return -1;
        if (IsCharlie(count))
            return 1;
        if (total == 21)
            return Stand(total);

        var key = (_drawn, total, isSoft, count, canDouble);
        if (_hands.TryGetValue(key, out var value))
            return value;

        value = Math.Max(Stand(total), Hit(total, isSoft, count));
        if (canDouble)
            value = Math.Max(value, Double(total, isSoft, count));
        return _hands[key] = value;
    }

    private double Stand(int total)
    {
        var dealer = PlayDealer();
        var value = dealer[Bust];
        for (var result = 0; result < Bust; result++)
            value += dealer[result] * Math.Sign(total - (17 + result));
        return value;
    }

    private double Hit(int total, bool isSoft, int count)
        => Average(value =>
        {
            var next = Add(total, isSoft, value);
            return Play(next.Total, next.IsSoft, count + 1, false);
        });

    private double Double(int total, bool isSoft, int count)
        => 2 * Average(value =>
        {
            var next = Add(total, isSoft, value);
            return next.Total > 21 ? -1 : IsCharlie(count + 1) ? 1 : Stand(next.Total);
        });

    /// <summary> Both hands are worth the same. Each gets a card at once, so that of the other hand is known as well. </summary>
    private double Split(int own, bool canDouble)
        => 2 * Average(_ => Average(value =>
        {
            var first = Add(0, false, own);
            var next = Add(first.Total, first.IsSoft, value);
            // Aces get only one more card each.
            return own == 0 ? Stand(next.Total) : Play(next.Total, next.IsSoft, 2, canDouble);
        }));

    private bool IsCharlie(int count)
        => _charlieCards > 0 && count >= _charlieCards;

    /// <summary> The average over the next card for the player. </summary>
    private double Average(Func<int, double> getValue)
    {
        _token.ThrowIfCancellationRequested();
        var sum = 0d;
        // One of the unseen cards lies in front of the dealer, and it is not of the excluded value. The others are a bit more likely to have it.
        var possibleHidden = _unseenCount - (_excluded >= 0 ? _unseen[_excluded] : 0);
        for (var value = 0; value < Values; value++)
        {
            if (_unseen[value] == 0)
                continue;

            var chance = value == _excluded
                ? _unseen[value] / (double)(_unseenCount - 1)
                : _unseen[value] * (possibleHidden - 1d) / possibleHidden / (_unseenCount - 1);
            if (chance <= 0)
                continue;

            Draw(value);
            _drawn += 1ul << (5 * value);
            sum += chance * getValue(value);
            _drawn -= 1ul << (5 * value);
            PutBack(value);
        }

        return sum;
    }

    /// <summary> How likely each result of the dealer is with the cards that are left. </summary>
    private double[] PlayDealer()
    {
        if (_dealer.TryGetValue(_drawn, out var results))
            return results;

        results = new double[Results];
        var (total, isSoft) = Add(0, false, _dealerValue);
        DrawForDealer(total, isSoft, 1, _excluded, results);
        return _dealer[_drawn] = results;
    }

    private void DrawForDealer(int total, bool isSoft, double chance, int excluded, double[] results)
    {
        if (total >= 17)
        {
            results[Math.Min(total - 17, Bust)] += chance;
            return;
        }

        var possible = _unseenCount - (excluded >= 0 ? _unseen[excluded] : 0);
        for (var value = 0; value < Values; value++)
        {
            if (value == excluded || _unseen[value] == 0)
                continue;

            var nextChance = chance * _unseen[value] / possible;
            var next = Add(total, isSoft, value);
            Draw(value);
            DrawForDealer(next.Total, next.IsSoft, nextChance, -1, results);
            PutBack(value);
        }
    }

    private void Draw(int value)
    {
        _unseen[value]--;
        _unseenCount--;
    }

    private void PutBack(int value)
    {
        _unseen[value]++;
        _unseenCount++;
    }
}
