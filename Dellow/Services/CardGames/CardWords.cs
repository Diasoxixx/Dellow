using System.Globalization;

namespace Dellow.Services.CardGames;

/// <summary> Says what to do in the words of the plugin Slappy and Grabby, and why, for somebody who does not know the game. </summary>
public static class CardWords
{
    public const string BlackjackRules =
        "You play only against the dealer. Get closer to 21 than they do, but never over it.\n"
        + "Number cards count what they say. Jack, queen and king count 10. An ace counts 1 or 11, whatever is better.\n\n"
        + "Hit: take one more card.\n"
        + "Stand: stop, and keep what you have.\n"
        + "Double: bet the same again, and take exactly one more card.\n"
        + "Split: make two hands out of two equal cards. The second one gets its own bet.\n"
        + "Surrender: give up, and get half your bet back. Not every table has this.\n"
        + "Insurance: a side bet that the dealer has a blackjack. Not every table has this.";

    public const string PokerRules =
        "You have two cards, and up to five more open cards are for everybody. The best five of these seven count.\n"
        + "You win what everybody has bet (the pot) with the best hand at the end, or if all others give up.\n\n"
        + "Fold: give up this hand. You lose only what you have already bet.\n"
        + "Check: go on without paying anything.\n"
        + "Call: pay as much as the others did, to stay in.\n"
        + "Bet or raise: put in more. The others have to pay that too, or give up.\n"
        + "All in: bet everything you have in front of you.\n\n"
        + "The question mark at the top of the table shows which hands there are, with the best first.";

    /// <summary> The amount as the plugin writes it: 950, 12.5K, 1.25M. </summary>
    public static string Short(long amount)
        => amount switch
        {
            < 10_000 => amount.ToString("#,0", CultureInfo.InvariantCulture),
            < 1_000_000 => Cut(amount, 1_000) + "K",
            < 1_000_000_000 => Cut(amount, 1_000_000) + "M",
            _ => Cut(amount, 1_000_000_000) + "B"
        };

    private static string Cut(long amount, long unit)
    {
        // Never more than it is.
        var decimals = amount / unit >= 100 ? 10m : 100m;
        return (Math.Floor(amount * decimals / unit) / decimals).ToString("0.##", CultureInfo.InvariantCulture);
    }

    public static string ButtonOf(BlackjackMove move)
        => move.ToString();

    /// <summary> What is written on the button. </summary>
    public static string ButtonOf(PokerSpot spot, PokerOption option)
        => option.Move switch
        {
            PokerMove.Call when spot.ToCall >= spot.Money => $"All in {Short(spot.ToCall)}",
            PokerMove.Call => $"Call {Short(spot.ToCall)}",
            PokerMove.Raise when option.Size == PokerRaiseSize.AllIn => $"All in {Short(option.To)}",
            PokerMove.Raise => $"{(spot.HighestBet > 0 ? "Raise to" : "Bet")} {Short(option.To)}",
            var move => move.ToString()
        };

    public static string WhyOf(BlackjackSpot spot, BlackjackAdvice advice)
    {
        var (total, isSoft) = BlackjackSolver.Count(spot.Hand);
        return advice.Moves[0].Move switch
        {
            BlackjackMove.Hit when advice.HitBust <= 0 => "One more card can't bring you over 21, so take it.",
            BlackjackMove.Hit => $"{total} is probably not enough to win. One more card brings you over 21 in {OfHundred(advice.HitBust)}, but stopping here is worse.",
            BlackjackMove.Double => "This is a good moment to bet more. You get exactly one more card, and then the dealer plays.",
            BlackjackMove.Split => "Two hands with one of these cards each are better than this one. You bet the same again for the second hand.",
            BlackjackMove.Surrender => "This hand loses more than half of your bet on average. Give it up, and you get half of it back.",
            _ when total >= 19 => $"{total} is a strong hand. Keep it.",
            _ when total >= 17 => $"{total} can win, and one more card would only make it worse most of the time. Keep it.",
            _ when !isSoft && advice.HitBust >= 0.5 => $"One more card would bring you over 21 in {OfHundred(advice.HitBust)}. Stop here, and hope that the dealer goes over. That happens in {OfHundred(advice.DealerBust)}.",
            _ => $"You don't need to risk anything. The dealer goes over 21 in {OfHundred(advice.DealerBust)}, and then you win."
        };
    }

    /// <summary> How much to bet before the cards are dealt. </summary>
    /// <param name="edge"> What the user wins on average for a bet of 100. </param>
    public static string BetOf(double edge)
        => edge switch
        {
            // Larger bets than this would lose everything too often before the small advantage pays off.
            > 0.5 => "The rules of this table are a little better for you than for the dealer. Bet about 1 of every 100 you have, the same each round. More than that is too risky.",
            > 0 => "The rules of this table are fair. Nobody has a real advantage, so a small bet is the safest. Bet only what you can lose.",
            _ => "The rules of this table are a little better for the dealer. The smallest bet loses the least. Bet only what you can lose."
        };

    /// <summary> So that nobody is surprised when the best move loses. </summary>
    public static string OutlookOf(BlackjackAdvice advice)
        => advice.Moves[0].Value switch
        {
            > 0.15 => "You are in a good spot.",
            > -0.1 => "It can go either way.",
            > -0.3 => "The dealer is a bit ahead. This loses the least.",
            _ => "This is a bad spot, and you will often lose. Every other move loses even more."
        };

    public static string WhyOf(PokerSpot spot, PokerAdvice advice)
    {
        var best = advice.Options[0];
        var needed = spot.ToCall / (double)Math.Max(1, spot.Pot + spot.ToCall);
        var isAhead = advice.Share > 1.1 / (spot.Opponents.Length + 1);
        return best.Move switch
        {
            PokerMove.Fold when advice.Share < needed => $"Staying in costs {Short(spot.ToCall)}. For that price you would have to win {OfHundred(needed)}, and you win about {OfHundred(advice.Share)}.",
            PokerMove.Fold => $"Staying in costs {Short(spot.ToCall)}. That is more than your cards bring in on average, so save your money.",
            PokerMove.Check when isAhead => "Your cards are good, but a bet would not win more here. It would mostly make worse hands give up.",
            PokerMove.Check => "It costs nothing to go on, and your cards are not good enough to bet more.",
            PokerMove.Call when isAhead => "Your cards are good enough to stay in, but not to bet more.",
            PokerMove.Call when advice.Share < needed => "You are probably behind, but with a good card you can still win a lot in the next rounds.",
            PokerMove.Call => $"You are probably behind, but the price is low for what you can win. It is worth it if you win {OfHundred(needed)} or more.",
            _ when isAhead => "You probably have the best cards. Let the others pay for it.",
            _ => "Your cards alone are not that strong, but the others will often give up when you bet. Then you win at once."
        };
    }

    private static string OfHundred(double chance)
        => $"{Math.Round(100 * chance):0} of 100 times";

    /// <summary> What is special about how somebody plays. Empty as long as nothing is. </summary>
    public static string StyleOf(PokerHabits habits)
    {
        var parts = new List<string>();
        if (habits.Stay > 0.62)
            parts.Add("They pay for most bets, so a bluff seldom works.");
        else if (habits.Stay < 0.38)
            parts.Add("They give up easily, so a bet often wins.");
        if (habits.Bluff > 0.85)
            parts.Add("They bluff a lot.");
        else if (habits.Bluff < 0.42)
            parts.Add("They seldom bluff.");
        return string.Join(' ', parts);
    }
}
