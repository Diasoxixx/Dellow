using System.Threading;

namespace Dellow.Services.CardGames;

/// <summary>
/// Works out how to play against one other player who knows how to play as well. Both start with some way to play all their possible cards.
/// Each then changes it again and again to what would have won more against the other, until nobody can win much more.
/// This is called counterfactual regret minimization. It also finds out when to bluff, and how often to pay for a possible bluff.
/// The other player can also be somebody who often plays by their habits.
/// </summary>
public sealed class PokerDuel
{
    private enum Kind
    {
        Decision,
        Fold,
        Compare,
        NextRound
    }

    private sealed class Node
    {
        public Kind Kind;
        /// <summary> Who decides, or who has folded. 0 is the user. </summary>
        public int Player;
        public bool IsLater;
        public Node[] Children = [];
        public PokerOption[] Options = [];
        /// <summary> What the other player usually does here, for some places from 0 to 1. One row for each option. </summary>
        public float[][]? Habits;
        /// <summary> How much more each option would have won so far. One row for each option. </summary>
        public float[][] Regrets = [];
        /// <summary> What each player wins when it ends here: the pot, and what they have paid for it since the start. </summary>
        public float Pot;
        public float Paid0;
        public float Paid1;
        /// <summary> The number of this node, for the memory that is needed while it is looked at. </summary>
        public int Depth;
    }

    private readonly record struct State(long Pot, long Paid0, long Paid1, long Bet0, long Bet1, long Money0, long Money1, long Least, int Player, int Raises, bool HasActed, bool IsLater);

    private const int HabitPlaces = 32;
    /// <summary> A bet that leaves less than this part of the money is all in. </summary>
    private const double AlmostAll = 0.35;

    private readonly PokerSpot _spot;
    private readonly PokerHabits _habits;
    private readonly float[] _ownRange;
    private readonly float[] _otherRange;
    private readonly float[] _places;
    private readonly float _habitPart;
    private readonly Node _root;
    private readonly bool _isUserFirstLater;
    private int _deepest;

    /// <param name="ownRange"> How likely the user has each pair, as it looks to the other player. </param>
    /// <param name="otherRange"> How likely the other player has each pair. </param>
    /// <param name="places"> How good each pair is with the cards that are open now. </param>
    /// <param name="habitPart"> How often the other player just follows their habits, from 0 to 1. </param>
    public PokerDuel(PokerSpot spot, IReadOnlyList<PokerOption> options, float[] ownRange, float[] otherRange, float[] places, double habitPart)
    {
        _spot = spot;
        (_ownRange, _otherRange, _places, _habitPart) = (Scale(ownRange), Scale(otherRange), places, (float)habitPart);
        var opponent = spot.Opponents[0];
        _habits = opponent.Habits;
        _isUserFirstLater = !opponent.ActsFirst;
        // Nobody can win more than the other one has.
        var money = Math.Min(spot.Put + spot.Money, opponent.Put + opponent.Money);
        var start = new State(spot.FoldedPut + Math.Min(spot.Put, money) + Math.Min(opponent.Put, money), 0, 0, spot.Bet, opponent.Bet,
            Math.Max(0, money - spot.Put), Math.Max(0, money - opponent.Put), Math.Max(1, spot.LeastRaise - spot.HighestBet), 0, 0, opponent.ActsFirst, false);
        _root = new Node { Kind = Kind.Decision, Player = 0, Options = [.. options] };
        _root.Children = [.. options.Select(option => Follow(start, option))];
        Prepare(_root, 1);
    }

    private static float[] Scale(float[] range)
    {
        var sum = range.Sum();
        return Array.ConvertAll(range, chance => chance / sum);
    }

    private Node Follow(State state, PokerOption option)
    {
        var isUser = state.Player == 0;
        var (bet, money) = isUser ? (state.Bet0, state.Money0) : (state.Bet1, state.Money1);
        var otherBet = isUser ? state.Bet1 : state.Bet0;
        if (option.Move == PokerMove.Fold)
            return new Node { Kind = Kind.Fold, Player = state.Player, Pot = state.Pot, Paid0 = state.Paid0, Paid1 = state.Paid1 };

        var to = option.Move == PokerMove.Raise ? Math.Min(option.To, bet + money) : Math.Min(Math.Max(bet, otherBet), bet + money);
        var paid = to - bet;
        var next = state with
        {
            Pot = state.Pot + paid,
            Paid0 = state.Paid0 + (isUser ? paid : 0),
            Paid1 = state.Paid1 + (isUser ? 0 : paid),
            Bet0 = isUser ? to : state.Bet0,
            Bet1 = isUser ? state.Bet1 : to,
            Money0 = state.Money0 - (isUser ? paid : 0),
            Money1 = state.Money1 - (isUser ? 0 : paid),
            Player = 1 - state.Player,
            HasActed = true
        };
        if (to > otherBet)
            return Decide(next with { Raises = state.Raises + 1, Least = Math.Max(state.Least, to - otherBet) });
        if (!state.HasActed && option.Move == PokerMove.Check)
            return Decide(next);

        // This round is over.
        if (state.IsLater || _spot.Board.Length == 5 || next.Money0 <= 0 || next.Money1 <= 0)
            return new Node { Kind = Kind.Compare, Pot = next.Pot, Paid0 = next.Paid0, Paid1 = next.Paid1 };
        var child = Decide(next with
        {
            Bet0 = 0, Bet1 = 0, Raises = 0, HasActed = false, IsLater = true, Least = _spot.Step, Player = _isUserFirstLater ? 0 : 1
        });
        return new Node { Kind = Kind.NextRound, Children = [child] };
    }

    private Node Decide(State state)
    {
        var isUser = state.Player == 0;
        var (bet, money, otherBet, otherMoney) = isUser
            ? (state.Bet0, state.Money0, state.Bet1, state.Money1)
            : (state.Bet1, state.Money1, state.Bet0, state.Money0);
        var toCall = Math.Min(otherBet - bet, money);
        var options = new List<PokerOption>();
        if (toCall > 0)
            options.Add(new PokerOption(PokerMove.Fold, 0, 0));
        options.Add(new PokerOption(toCall > 0 ? PokerMove.Call : PokerMove.Check, bet + toCall, 0));
        var most = bet + money;
        if (most > otherBet && otherMoney > 0 && state.Raises < (state.IsLater ? 2 : 3))
        {
            var pot = state.Pot + toCall;
            double[] sizes = state.IsLater || state.Raises > 0 ? [0.75] : [0.5, 1];
            foreach (var size in sizes)
            {
                var to = otherBet + Math.Max(state.Least, (long)(size * pot));
                if (most - to < AlmostAll * money)
                    to = most;
                if (options[^1].To < to || options[^1].Move != PokerMove.Raise)
                    options.Add(new PokerOption(PokerMove.Raise, to, 0));
            }

            // At the end, a very large bet can be right as well.
            if (_spot.Board.Length == 5 && options[^1].To < most)
                options.Add(new PokerOption(PokerMove.Raise, most, 0));
        }

        var node = new Node { Kind = Kind.Decision, Player = state.Player, IsLater = state.IsLater, Options = [.. options] };
        if (!isUser && _habitPart > 0)
            node.Habits = FindHabits(state, options, toCall);
        node.Children = [.. options.Select(option => Follow(state, option))];
        return node;
    }

    private float[][] FindHabits(State state, List<PokerOption> options, long toCall)
    {
        var boardCount = state.IsLater ? _spot.Board.Length + 1 : _spot.Board.Length;
        var price = toCall <= 0 ? 0 : toCall / (double)(state.Pot + toCall);
        var raises = options.Count(option => option.Move == PokerMove.Raise);
        return [.. options.Select(option => Enumerable.Range(0, HabitPlaces).Select(index =>
        {
            var place = (index + 0.5) / HabitPlaces;
            var raise = PokerRanges.Chance(new PokerAction(boardCount, PokerActionKind.Raise, price), _habits, place);
            var stays = price <= 0 ? 1 : Math.Max(raise, PokerRanges.Stays(false, price, 2, _habits, place));
            return (float)(option.Move switch
            {
                PokerMove.Fold => 1 - stays,
                PokerMove.Raise => raise / raises,
                _ => raises == 0 ? stays : stays - raise
            });
        }).ToArray())];
    }

    private void Prepare(Node node, int depth)
    {
        node.Depth = depth;
        _deepest = Math.Max(_deepest, depth);
        if (node.Kind == Kind.Decision)
            node.Regrets = [.. node.Options.Select(_ => new float[node.IsLater ? PokerRunout.Groups : PokerRanges.Pairs.Length])];
        foreach (var child in node.Children)
            Prepare(child, depth + 1);
    }

    /// <summary> The memory for one thread, so that nothing new is needed while it runs. </summary>
    private sealed class Workspace(int depths, int most)
    {
        private readonly float[]?[] _rows = new float[]?[depths * RowsPerDepth];
        private const int RowsPerDepth = 24;
        public readonly double[] CardSums = new double[CardTable.DeckSize];

        public float[] Row(int depth, int number)
            => _rows[depth * RowsPerDepth + number] ??= new float[most];
    }

    /// <param name="hand"> The pair of the user. </param>
    /// <returns> What each option wins on average from now on. </returns>
    public double[] Solve(int hand, int rounds, int threads, CancellationToken token)
    {
        var count = _root.Options.Length;
        var values = new double[count];
        var weight = 0d;
        var isEnd = _spot.Board.Length == 5;
        var size = PokerRunout.Get(_spot.Board, 0).Pairs.Length;
        var next = 0;
        void Work()
        {
            var space = new Workspace(_deepest + 1, size);
            var own = new float[size];
            var other = new float[size];
            var results = new float[count][];
            while (true)
            {
                var round = Interlocked.Increment(ref next) - 1;
                if (round >= rounds)
                    return;

                token.ThrowIfCancellationRequested();
                var runout = PokerRunout.Get(_spot.Board, isEnd ? 0 : round);
                for (var index = 0; index < size; index++)
                    (own[index], other[index]) = (_ownRange[runout.Pairs[index]], _otherRange[runout.Pairs[index]]);
                Walk(_root, 1, own, own, other, runout, space, null);
                Walk(_root, 0, other, own, other, runout, space, results);

                var place = Array.IndexOf(runout.Pairs, hand);
                if (place < 0)
                    continue;

                // Later rounds count more, because everybody plays better by then.
                var factor = (double)(round + 1) * (round + 1);
                var reach = CountPossible(other, runout, hand);
                lock (values)
                {
                    weight += factor * reach;
                    for (var option = 0; option < count; option++)
                        values[option] += factor * results[option][place];
                }
            }
        }

        if (threads <= 1)
            Work();
        else
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, _ => Work());
        return Array.ConvertAll(values, value => value / Math.Max(1e-30, weight));
    }

    private static double CountPossible(float[] range, PokerRunout runout, int hand)
    {
        var (first, second) = PokerRanges.Pairs[hand];
        var sum = 0d;
        for (var index = 0; index < range.Length; index++)
            if (runout.First[index] != first && runout.First[index] != second && runout.Second[index] != first && runout.Second[index] != second)
                sum += range[index];
        return sum;
    }

    /// <summary> What each pair of one player wins from here on, multiplied with how likely the other player gets here with their pairs. </summary>
    /// <param name="player"> Who learns something in this walk. </param>
    /// <param name="reach"> How likely the other player gets here, for each pair. </param>
    /// <param name="ownStart"> How likely the user has each pair at the start. </param>
    /// <param name="otherStart"> The same for the other player. </param>
    /// <param name="results"> Gets the values of each option of this node. </param>
    private float[] Walk(Node node, int player, float[] reach, float[] ownStart, float[] otherStart, PokerRunout runout, Workspace space, float[][]? results)
    {
        var size = reach.Length;
        var values = space.Row(node.Depth, 23);
        switch (node.Kind)
        {
            case Kind.Fold:
                CountFold(node, player, reach, runout, space, values);
                return values;
            case Kind.Compare:
                CountEnd(node, player, reach, runout, space, values);
                return values;
            case Kind.NextRound:
                return Walk(node.Children[0], player, reach, ownStart, otherStart, runout, space, null);
        }

        var options = node.Children.Length;
        FindStrategy(node, runout, space, size);
        Array.Clear(values, 0, size);
        if (node.Player != player)
        {
            for (var option = 0; option < options; option++)
            {
                var chance = space.Row(node.Depth, option);
                var nextReach = space.Row(node.Depth, 8 + option);
                Multiply(nextReach, reach, chance);
                var child = Walk(node.Children[option], player, nextReach, ownStart, otherStart, runout, space, null);
                Add(values, child);
            }

            return values;
        }

        for (var option = 0; option < options; option++)
        {
            var child = Walk(node.Children[option], player, reach, ownStart, otherStart, runout, space, null);
            var kept = space.Row(node.Depth, 8 + option);
            Array.Copy(child, kept, size);
            if (results != null)
                results[option] = kept;
            var chance = space.Row(node.Depth, option);
            AddProduct(values, chance, kept);
        }

        // Without this, the walk would teach nothing.
        var start = player == 0 ? ownStart : otherStart;
        for (var option = 0; option < options; option++)
        {
            var kept = space.Row(node.Depth, 8 + option);
            var regrets = node.Regrets[option];
            if (node.IsLater)
            {
                var groups = runout.NextGroups!;
                for (var index = 0; index < size; index++)
                    regrets[groups[index]] += start[index] * (kept[index] - values[index]);
            }
            else
            {
                var pairs = runout.Pairs;
                for (var index = 0; index < size; index++)
                    regrets[pairs[index]] += kept[index] - values[index];
            }

            RemoveNegative(regrets);
        }

        return values;
    }

    /// <summary> Every option as often as it would have won more until now. </summary>
    private void FindStrategy(Node node, PokerRunout runout, Workspace space, int size)
    {
        var options = node.Children.Length;
        var sums = space.Row(node.Depth, 22);
        Array.Clear(sums, 0, size);
        var isLater = node.IsLater;
        var pairs = runout.Pairs;
        var groups = runout.NextGroups;
        for (var option = 0; option < options; option++)
        {
            var regrets = node.Regrets[option];
            var chance = space.Row(node.Depth, option);
            // Another thread may be about to change these numbers, so there can be some below zero for a moment.
            if (isLater)
                for (var index = 0; index < size; index++)
                    sums[index] += chance[index] = Math.Max(0, regrets[groups![index]]);
            else
                for (var index = 0; index < size; index++)
                    sums[index] += chance[index] = Math.Max(0, regrets[pairs[index]]);
        }

        var equal = 1f / options;
        for (var option = 0; option < options; option++)
        {
            var chance = space.Row(node.Depth, option);
            for (var index = 0; index < size; index++)
                chance[index] = sums[index] > 0 ? chance[index] / sums[index] : equal;
            if (node.Habits is not { } habits)
                continue;

            var usual = habits[option];
            for (var index = 0; index < size; index++)
            {
                var place = isLater ? runout.NextPlaces![index] : _places[pairs[index]];
                chance[index] += _habitPart * (usual[Math.Min(HabitPlaces - 1, (int)(place * HabitPlaces))] - chance[index]);
            }
        }
    }

    // These do several numbers at once, because nearly all the time goes into them.

    private static void Multiply(float[] result, float[] first, float[] second)
    {
        var index = 0;
        for (; index <= result.Length - Vector<float>.Count; index += Vector<float>.Count)
            (new Vector<float>(first, index) * new Vector<float>(second, index)).CopyTo(result, index);
        for (; index < result.Length; index++)
            result[index] = first[index] * second[index];
    }

    private static void Add(float[] result, float[] other)
    {
        var index = 0;
        for (; index <= result.Length - Vector<float>.Count; index += Vector<float>.Count)
            (new Vector<float>(result, index) + new Vector<float>(other, index)).CopyTo(result, index);
        for (; index < result.Length; index++)
            result[index] += other[index];
    }

    private static void AddProduct(float[] result, float[] first, float[] second)
    {
        var index = 0;
        for (; index <= result.Length - Vector<float>.Count; index += Vector<float>.Count)
            (new Vector<float>(result, index) + new Vector<float>(first, index) * new Vector<float>(second, index)).CopyTo(result, index);
        for (; index < result.Length; index++)
            result[index] += first[index] * second[index];
    }

    private static void RemoveNegative(float[] numbers)
    {
        var index = 0;
        for (; index <= numbers.Length - Vector<float>.Count; index += Vector<float>.Count)
            Vector.Max(new Vector<float>(numbers, index), Vector<float>.Zero).CopyTo(numbers, index);
        for (; index < numbers.Length; index++)
            numbers[index] = Math.Max(0, numbers[index]);
    }

    private static void CountFold(Node node, int player, float[] reach, PokerRunout runout, Workspace space, float[] values)
    {
        var amount = node.Player == player ? -(player == 0 ? node.Paid0 : node.Paid1) : node.Pot - (player == 0 ? node.Paid0 : node.Paid1);
        var sums = space.CardSums;
        Array.Clear(sums);
        var total = 0d;
        var (first, second) = (runout.First, runout.Second);
        for (var index = 0; index < reach.Length; index++)
        {
            var chance = reach[index];
            total += chance;
            sums[first[index]] += chance;
            sums[second[index]] += chance;
        }

        // The other player can't have the same cards. Their own pair was taken away twice.
        for (var index = 0; index < reach.Length; index++)
            values[index] = amount * (float)(total - sums[first[index]] - sums[second[index]] + reach[index]);
    }

    private static void CountEnd(Node node, int player, float[] reach, PokerRunout runout, Workspace space, float[] values)
    {
        var paid = player == 0 ? node.Paid0 : node.Paid1;
        var (win, lose) = (node.Pot - paid, -paid);
        var tie = node.Pot / 2 - paid;
        var size = reach.Length;
        var sums = space.CardSums;
        var (first, second, tieEnd) = (runout.First, runout.Second, runout.TieEnd);
        // From the worst pair to the best: how often the other player has something worse.
        Array.Clear(sums);
        var total = 0d;
        for (var start = 0; start < size; start = tieEnd[start])
        {
            var end = tieEnd[start];
            for (var index = start; index < end; index++)
                values[index] = (win - tie) * (float)(total - sums[first[index]] - sums[second[index]]);
            for (var index = start; index < end; index++)
            {
                var chance = reach[index];
                total += chance;
                sums[first[index]] += chance;
                sums[second[index]] += chance;
            }
        }

        // Everything counts as a tie at first.
        for (var index = 0; index < size; index++)
            values[index] += tie * (float)(total - sums[first[index]] - sums[second[index]] + reach[index]);

        Array.Clear(sums);
        total = 0;
        var tieStart = runout.TieStart;
        for (var last = size - 1; last >= 0; last = tieStart[last] - 1)
        {
            var start = tieStart[last];
            for (var index = start; index <= last; index++)
                values[index] += (lose - tie) * (float)(total - sums[first[index]] - sums[second[index]]);
            for (var index = start; index <= last; index++)
            {
                var chance = reach[index];
                total += chance;
                sums[first[index]] += chance;
                sums[second[index]] += chance;
            }
        }
    }
}
