namespace Dellow.Services.CardGames;

/// <summary> A look at a poker table, with only what everybody there can see. </summary>
/// <param name="HandNumber"> Counts the hands at this table. </param>
/// <param name="IsBetting"> Whether a round of betting is on. </param>
public sealed record PokerView(string Table, int HandNumber, bool IsBetting, int BoardCount, long HighestBet, PokerViewSeat[] Seats);

/// <param name="LastAction"> Null if it is nothing that the player decided, like the blinds. </param>
/// <param name="ActionNumber"> Changes with every action. </param>
public readonly record struct PokerViewSeat(string Name, long Bet, long Put, PokerActionKind? LastAction, int ActionNumber);

/// <summary>
/// Remembers what everybody did in this hand, and how they usually play. Nothing of it is written to the disk.
/// </summary>
public sealed class PokerMemory
{
    private const int MostPlayers = 200;
    /// <summary> As if every player had already been seen this often, playing like most people. One hand alone tells little. </summary>
    private const double UsualCount = 10;

    private PokerView? _last;
    private readonly Dictionary<string, List<PokerAction>> _actions = [];
    private readonly Dictionary<string, Counts> _counts = [];

    private sealed class Counts
    {
        public int Starts, StartRaises, StartStays;
        public int Opens, Bets;
        public int Asked, Raises, Stays;
    }

    /// <summary> Has to see the table often enough to not miss an action. </summary>
    public void Look(PokerView view)
    {
        var last = _last;
        _last = view;
        if (last == null || last.Table != view.Table || last.HandNumber != view.HandNumber || view.Seats.Length != last.Seats.Length)
        {
            // What was done before this look is not known. The players start with nothing.
            _actions.Clear();
            return;
        }

        if (!view.IsBetting && !last.IsBetting)
            return;

        // Of several actions between two looks, a raise came before the calls of the same bet.
        var highest = last.BoardCount == view.BoardCount ? last.HighestBet : 0;
        var pot = last.Seats.Sum(seat => seat.Put);
        foreach (var (before, now) in last.Seats.Zip(view.Seats).OrderBy(pair => pair.Second.Bet).ThenBy(pair => pair.Second.LastAction != PokerActionKind.Raise))
        {
            if (now.Name.Length == 0 || now.Name != before.Name || now.ActionNumber == before.ActionNumber || now.LastAction is not { } kind)
                continue;

            var betBefore = last.BoardCount == view.BoardCount ? before.Bet : 0;
            // Somebody who is all in has either called or raised.
            if (kind == PokerActionKind.Raise && now.Bet <= highest)
                kind = PokerActionKind.Call;
            var toCall = Math.Max(0, highest - betBefore);
            var price = toCall == 0 ? 0 : toCall / (double)(pot + toCall);
            Add(now.Name, new PokerAction(last.IsBetting ? last.BoardCount : view.BoardCount, kind, price));
            highest = Math.Max(highest, now.Bet);
            pot += Math.Max(0, now.Put - before.Put);
        }
    }

    /// <summary> The table is not looked at for a while. What was done in this hand is forgotten, but not how everybody plays. </summary>
    public void Pause()
        => _last = null;

    public PokerAction[] ActionsOf(string name)
        => _actions.TryGetValue(name, out var actions) ? [.. actions] : [];

    public PokerHabits HabitsOf(string name)
    {
        var usual = PokerHabits.Usual;
        if (!_counts.TryGetValue(name, out var counts))
            return usual;

        return new PokerHabits(
            Mix(counts.StartRaises, counts.Starts, usual.StartRaise),
            Mix(counts.StartStays, counts.Starts, usual.StartStay),
            Mix(counts.Bets, counts.Opens, usual.Bet),
            Mix(counts.Raises, counts.Asked, usual.Raise),
            Mix(counts.Stays, counts.Asked, usual.Stay));
    }

    private static double Mix(int times, int chances, double usual)
        => (times + usual * UsualCount) / (chances + UsualCount);

    private void Add(string name, PokerAction action)
    {
        if (!_actions.TryGetValue(name, out var actions))
            _actions[name] = actions = [];
        actions.Add(action);

        if (!_counts.TryGetValue(name, out var counts))
        {
            if (_counts.Count >= MostPlayers)
                _counts.Clear();
            _counts[name] = counts = new Counts();
        }

        var raises = action.Kind == PokerActionKind.Raise ? 1 : 0;
        var stays = action.Kind == PokerActionKind.Fold ? 0 : 1;
        if (action.Price <= 0)
        {
            // Checking the big blind tells nothing about how often somebody pays to stay in.
            if (action.BoardCount > 0)
                (counts.Opens, counts.Bets) = (counts.Opens + 1, counts.Bets + raises);
        }
        else if (action.BoardCount == 0)
        {
            (counts.Starts, counts.StartRaises, counts.StartStays) = (counts.Starts + 1, counts.StartRaises + raises, counts.StartStays + stays);
        }
        else
        {
            (counts.Asked, counts.Raises, counts.Stays) = (counts.Asked + 1, counts.Raises + raises, counts.Stays + stays);
        }
    }
}
