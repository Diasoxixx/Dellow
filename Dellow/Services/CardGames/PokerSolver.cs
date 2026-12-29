using System.Threading;

namespace Dellow.Services.CardGames;

public enum PokerMove
{
    Fold,
    Check,
    Call,
    Raise
}

/// <summary> The raises that can be chosen with one click in the plugin Slappy and Grabby. </summary>
public enum PokerRaiseSize
{
    None,
    Least,
    HalfPot,
    Pot,
    AllIn
}

/// <param name="To"> The bet that a raise goes to. </param>
/// <param name="Value"> What it wins on average from now on. Folding is 0, because what is in the pot is already gone. </param>
public readonly record struct PokerOption(PokerMove Move, long To, double Value, PokerRaiseSize Size = PokerRaiseSize.None);

/// <param name="Options"> Everything the user can do. The best one is first. </param>
/// <param name="Share"> How much of the pot the user wins on average if everybody stays in until the end. </param>
/// <param name="Current"> What the user has now. </param>
/// <param name="Kinds"> How likely the user ends up with each kind of hand. </param>
public sealed record PokerAdvice(IReadOnlyList<PokerOption> Options, double Share, PokerHandKind Current, double[] Kinds);

/// <summary>
/// Plays the hand to its end many times. The others get cards that fit to what they did, and they fold to a raise as often
/// as they usually do. The bets of later rounds are added from a smaller number of games, because those take longer.
/// </summary>
public static class PokerSolver
{
    private const int UsualGames = 40_000;
    private const int UsualBoards = 600;
    private const int HandsPerBoard = 40;
    private const int RankTries = 120;
    /// <summary> How often somebody just follows their habits. With less, too little is won from those who always call. </summary>
    private const double HabitPart = 0.97;
    /// <summary> All in is only an option for a larger bet than this when all cards are open. </summary>
    private const double MostEarlySize = 2;
    /// <summary> A raise has to be better by this part of the pot, because the others can raise again. </summary>
    private const double RaiseMargin = 0.15;

    /// <exception cref="OperationCanceledException" />
    public static PokerAdvice Solve(PokerSpot spot, CancellationToken token, int games = UsualGames, int boards = UsualBoards)
    {
        var opponents = spot.Opponents;
        var known = 2 + spot.Board.Length;
        var places = Enumerable.Range(0, 6).Select(count => count is 0 or >= 3 && count <= spot.Board.Length
            ? PokerRanges.Rank(spot.Board.AsSpan(0, count), RankTries, token)
            : null).ToArray();
        var nowPlaces = places[spot.Board.Length]!;
        var ranges = opponents.Select(opponent => new Range(spot, opponent.Actions, opponent.Habits, places, true)).ToArray();

        var options = FindOptions(spot);
        var values = new double[options.Count];
        // How likely each of the others stays in after each option, for some places from 0 to 1.
        var stays = options.Select(option => opponents.Select(opponent => FindStays(spot, opponent, option)).ToArray()).ToArray();

        var random = new Random(1);
        var used = new bool[CardTable.DeckSize];
        Span<int> own = stackalloc int[7];
        Span<int> other = stackalloc int[7];
        spot.Hand.CopyTo(own);
        spot.Board.CopyTo(own[2..]);
        spot.Board.CopyTo(other[2..]);
        var ratings = new int[opponents.Length];
        var pairs = new int[opponents.Length];
        var luck = new double[opponents.Length];
        var kinds = new double[Enum.GetValues<PokerHandKind>().Length];
        var share = 0d;
        for (var game = 0; game < games; game++)
        {
            if (game % 1024 == 0)
                token.ThrowIfCancellationRequested();

            Array.Clear(used);
            foreach (var card in own[..known])
                used[card] = true;
            for (var index = 0; index < opponents.Length; index++)
            {
                pairs[index] = ranges[index].Pick(random, used);
                var (first, second) = PokerRanges.Pairs[pairs[index]];
                used[first] = used[second] = true;
                luck[index] = random.NextDouble();
            }

            for (var index = known; index < 7; index++)
            {
                int card;
                do
                    card = random.Next(CardTable.DeckSize);
                while (used[card]);
                used[card] = true;
                own[index] = other[index] = card;
            }

            var rating = PokerHand.Rate(own);
            kinds[(int)PokerHand.KindOf(rating)]++;
            var (isBeaten, sharedWith) = (false, 1);
            for (var index = 0; index < opponents.Length; index++)
            {
                (other[0], other[1]) = PokerRanges.Pairs[pairs[index]];
                ratings[index] = PokerHand.Rate(other);
                isBeaten |= ratings[index] > rating;
                if (ratings[index] == rating)
                    sharedWith++;
            }

            if (!isBeaten)
                share += 1d / sharedWith;
            for (var option = 0; option < options.Count; option++)
                values[option] += Finish(spot, options[option], stays[option], rating, ratings, pairs, nowPlaces, luck);
        }

        for (var kind = 0; kind < kinds.Length; kind++)
            kinds[kind] /= games;
        if (opponents.Length == 1 && spot.Board.Length >= 3 && boards > 0)
            return new PokerAdvice(PlayDuel(spot, options, places, token), share / games, PokerHand.KindOf(PokerHand.Rate(own[..known])), kinds);

        var later = CountLaterBets(spot, options, stays, ranges, nowPlaces, boards, token);
        var margin = RaiseMargin * spot.Pot;
        var rated = options.Select((option, index) => option with { Value = values[index] / games + later[index] })
            .OrderByDescending(option => option.Value - (option.Move == PokerMove.Raise ? margin : 0)).ToArray();
        return new PokerAdvice(rated, share / games, PokerHand.KindOf(PokerHand.Rate(own[..known])), kinds);
    }

    private const int DuelRounds = 600;

    /// <summary> Against only one other player, the best way to play can be worked out much more exactly. </summary>
    private static PokerOption[] PlayDuel(PokerSpot spot, List<PokerOption> options, float[]?[] places, CancellationToken token)
    {
        var own = new Range(spot, spot.OwnActions, spot.OwnHabits, places, false);
        var other = new Range(spot, spot.Opponents[0].Actions, spot.Opponents[0].Habits, places, false);
        var duel = new PokerDuel(spot, options, own.Chances, other.Chances, places[spot.Board.Length]!, HabitPart);
        var values = duel.Solve(PokerRanges.IndexOf(spot.Hand[0], spot.Hand[1]), DuelRounds,
            Math.Clamp(Environment.ProcessorCount / 2, 1, 4), token);
        return [.. options.Select((option, index) => option with { Value = values[index] }).OrderByDescending(option => option.Value)];
    }

    /// <summary> How much more each option wins with the bets of the later rounds than without them. </summary>
    private static double[] CountLaterBets(PokerSpot spot, List<PokerOption> options, double[]?[][] stays, Range[] ranges, float[] nowPlaces,
        int boards, CancellationToken token)
    {
        var sums = new double[options.Count];
        if (spot.Board.Length == 5 || boards == 0)
            return sums;

        var free = Enumerable.Range(0, CardTable.DeckSize).Except(spot.Hand).Except(spot.Board).ToArray();
        Parallel.For(0, boards, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, board =>
        {
            var random = new Random(board);
            var cards = new int[5];
            var used = new bool[CardTable.DeckSize];
            spot.Board.CopyTo(cards, 0);
            var count = spot.Board.Length;
            while (count < 5)
            {
                var card = free[random.Next(free.Length)];
                if (!cards.AsSpan(0, count).Contains(card))
                    cards[count++] = card;
            }

            var playout = new PokerPlayout(spot, cards);
            Span<int> seven = stackalloc int[7];
            cards.CopyTo(seven[2..]);
            (seven[0], seven[1]) = (spot.Hand[0], spot.Hand[1]);
            var ownRating = PokerHand.Rate(seven);
            var others = ranges.Length;
            Span<int> pairs = stackalloc int[others];
            Span<int> ratings = stackalloc int[others];
            Span<double> luck = stackalloc double[others];
            Span<bool> staysIn = stackalloc bool[others];
            var own = new double[options.Count];
            for (var hand = 0; hand < HandsPerBoard; hand++)
            {
                Array.Clear(used);
                foreach (var card in cards)
                    used[card] = true;
                used[spot.Hand[0]] = used[spot.Hand[1]] = true;
                for (var index = 0; index < others; index++)
                {
                    pairs[index] = ranges[index].Pick(random, used);
                    var (first, second) = PokerRanges.Pairs[pairs[index]];
                    used[first] = used[second] = true;
                    (seven[0], seven[1]) = (first, second);
                    ratings[index] = PokerHand.Rate(seven);
                    luck[index] = random.NextDouble();
                }

                var seed = random.Next();
                for (var option = 0; option < options.Count; option++)
                {
                    if (options[option].Move == PokerMove.Fold)
                        continue;
                    for (var index = 0; index < others; index++)
                        staysIn[index] = stays[option][index] is not { } chances
                                         || luck[index] < chances[Math.Min(Places - 1, (int)(nowPlaces[pairs[index]] * Places))];
                    // The same luck for every option, so that only the option makes a difference.
                    own[option] += playout.Play(options[option], staysIn, pairs, ownRating, ratings, true, new Random(seed))
                                   - playout.Play(options[option], staysIn, pairs, ownRating, ratings, false, random);
                }
            }

            lock (sums)
                for (var option = 0; option < sums.Length; option++)
                    sums[option] += own[option];
        });
        return Array.ConvertAll(sums, sum => sum / ((double)boards * HandsPerBoard));
    }

    private static List<PokerOption> FindOptions(PokerSpot spot)
    {
        var options = new List<PokerOption>();
        if (spot.ToCall > 0)
            options.Add(new PokerOption(PokerMove.Fold, 0, 0));
        options.Add(new PokerOption(spot.ToCall > 0 ? PokerMove.Call : PokerMove.Check, spot.Bet + spot.ToCall, 0));
        if (!spot.CanRaise)
            return options;

        // All in is the only bet that does not have to be a multiple of the step.
        var least = Math.Min((spot.LeastRaise + spot.Step - 1) / spot.Step * spot.Step, spot.MostRaise);
        var pot = spot.TablePot + spot.ToCall;
        var raises = new List<(long To, PokerRaiseSize Size)>
        {
            (least, PokerRaiseSize.Least),
            ((spot.HighestBet + pot / 2) / spot.Step * spot.Step, PokerRaiseSize.HalfPot),
            ((spot.HighestBet + pot) / spot.Step * spot.Step, PokerRaiseSize.Pot)
        };
        raises.RemoveAll(raise => raise.To < least || raise.To >= spot.MostRaise);
        // What a smaller bet can still win in later rounds is not counted. Without this limit, all in would look too good early on.
        if (spot.Board.Length == 5 || spot.MostRaise <= spot.HighestBet + MostEarlySize * (spot.Pot + spot.ToCall))
            raises.Add((spot.MostRaise, PokerRaiseSize.AllIn));
        options.AddRange(raises.DistinctBy(raise => raise.To).Select(raise => new PokerOption(PokerMove.Raise, raise.To, 0, raise.Size)));
        return options;
    }

    private const int Places = 64;

    /// <summary> Null if this player has nothing to decide after that. </summary>
    private static double[]? FindStays(PokerSpot spot, PokerOpponent opponent, PokerOption option)
    {
        var highest = Math.Max(option.To, spot.HighestBet);
        var toCall = Math.Min(highest - opponent.Bet, opponent.Money);
        if (toCall <= 0 || option.Move == PokerMove.Fold)
            return null;

        var pot = spot.Put + spot.FoldedPut + spot.Opponents.Sum(other => other.Put) + (option.To - spot.Bet);
        var price = toCall / (double)(pot + toCall);
        return Enumerable.Range(0, Places)
            .Select(place => PokerRanges.Stays(spot.Board.Length == 0, price, spot.Opponents.Length + 1, opponent.Habits, (place + 0.5) / Places)).ToArray();
    }

    /// <summary> What the user wins from now on, if it goes on like this. </summary>
    private static double Finish(PokerSpot spot, PokerOption option, double[]?[] stays, int rating, int[] ratings, int[] pairs, float[] places, double[] luck)
    {
        if (option.Move == PokerMove.Fold)
            return 0;

        var cost = option.To - spot.Bet;
        var put = spot.Put + cost;
        var highest = Math.Max(option.To, spot.HighestBet);
        var pot = (double)(spot.Put + spot.FoldedPut);
        var (isBeaten, sharedWith, paid) = (false, 1, 0L);
        for (var index = 0; index < ratings.Length; index++)
        {
            var opponent = spot.Opponents[index];
            var theirs = opponent.Put;
            var isIn = stays[index] is not { } chances || luck[index] < chances[Math.Min(Places - 1, (int)(places[pairs[index]] * Places))];
            if (isIn)
            {
                theirs += Math.Clamp(highest - opponent.Bet, 0, opponent.Money);
                isBeaten |= ratings[index] > rating;
                if (ratings[index] == rating)
                    sharedWith++;
                paid = Math.Max(paid, theirs);
            }

            pot += Math.Min(theirs, put);
        }

        // What nobody has matched comes back.
        var spent = Math.Clamp(paid - spot.Put, 0, cost);
        return (isBeaten ? 0 : (pot + spent) / sharedWith) - spent;
    }

    /// <summary> The pairs that somebody can have, and how likely each is. </summary>
    private sealed class Range
    {
        private readonly double[] _sums = new double[PokerRanges.Pairs.Length];

        public readonly float[] Chances = new float[PokerRanges.Pairs.Length];

        /// <param name="knowsHand"> Whether the cards of the user are left out. </param>
        public Range(PokerSpot spot, PokerAction[] actions, PokerHabits habits, float[]?[] places, bool knowsHand)
        {
            var sum = 0d;
            for (var pair = 0; pair < _sums.Length; pair++)
            {
                var (first, second) = PokerRanges.Pairs[pair];
                if (!(knowsHand && (spot.Hand.Contains(first) || spot.Hand.Contains(second))) && !spot.Board.Contains(first) && !spot.Board.Contains(second))
                {
                    var chance = 1d;
                    foreach (var action in actions)
                        if (action.BoardCount < places.Length && places[action.BoardCount] is { } then)
                            chance *= PokerRanges.Chance(action, habits, then[pair]);
                    sum += chance;
                    Chances[pair] = (float)chance;
                }

                _sums[pair] = sum;
            }
        }

        public int Pick(Random random, bool[] used)
        {
            while (true)
            {
                var pair = Array.BinarySearch(_sums, random.NextDouble() * _sums[^1]);
                pair = pair < 0 ? ~pair : pair + 1;
                if (pair >= _sums.Length)
                    continue;

                var (first, second) = PokerRanges.Pairs[pair];
                if (!used[first] && !used[second])
                    return pair;
            }
        }
    }
}
