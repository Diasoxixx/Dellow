namespace Dellow.Services.CardGames;

public enum CardTableState
{
    /// <summary> The user does not sit at a table for blackjack or poker. </summary>
    NoTable,
    /// <summary> The user deals. There is nothing to decide for the dealer. </summary>
    Dealer,
    /// <summary> No round is on, or the user is not in it (any more). </summary>
    Waiting,
    /// <summary> Bets for the next round of blackjack can be made. </summary>
    BlackjackBets,
    /// <summary> The dealer shows an ace, and asks whether anybody wants to bet that it becomes a blackjack. </summary>
    BlackjackInsurance,
    Blackjack,
    Poker
}

/// <summary>
/// What the user can see at a card table. A card is a number from 0 to 51. The suits come one after the other, each from ace to king.
/// </summary>
public sealed record CardTable(CardTableState State, bool IsOwnTurn = false, BlackjackSpot? Blackjack = null, PokerSpot? Poker = null,
    BlackjackRules Rules = default, InsuranceSpot? Insurance = null)
{
    private static readonly string[] Ranks = ["A", "2", "3", "4", "5", "6", "7", "8", "9", "10", "J", "Q", "K"];
    private static readonly string[] Suits = ["spades", "hearts", "diamonds", "clubs"];

    public const int DeckSize = 52;

    /// <summary> 0 is the ace, 12 the king. </summary>
    public static int RankOf(int card)
        => card % 13;

    public static int SuitOf(int card)
        => card / 13;

    public static string NameOf(int card)
        => $"{Ranks[RankOf(card)]} of {Suits[SuitOf(card)]}";
}

public enum BlackjackSplit
{
    /// <summary> Two cards that count the same, like a king and a ten. </summary>
    SameValue,
    SameRank,
    Never
}

/// <param name="CharlieCards"> A hand with this many cards wins if it is not over 21. 0 if there is no such rule. </param>
public readonly record struct BlackjackRules(BlackjackSplit Split, int CharlieCards);

/// <param name="Seen"> All open cards on the table. </param>
public sealed record InsuranceSpot(int[] Seen)
{
    /// <summary> How likely the hidden card of the dealer counts as ten. The deck is new in every round, so it is just as likely as any other. </summary>
    public double Chance
        => (16 - Seen.Count(card => CardTable.RankOf(card) >= 9)) / (double)(CardTable.DeckSize - Seen.Length);

    /// <summary> It pays twice the bet. </summary>
    public bool IsGood
        => Chance > 1 / 3d;
}

/// <param name="Hand"> The hand of the user that is played now. </param>
/// <param name="DealerCard"> The open card of the dealer. </param>
/// <param name="Seen"> All open cards on the table, with these. </param>
/// <param name="CharlieCards"> A hand with this many cards wins if it is not over 21. 0 if there is no such rule. </param>
/// <param name="CanDoubleAfterSplit"> Whether the money is enough to split and then double one of the hands. </param>
/// <param name="CanSurrender"> Whether the user can give up the hand and get half the bet back. </param>
public sealed record BlackjackSpot(int[] Hand, int DealerCard, int[] Seen, int CharlieCards, bool CanDouble, bool CanSplit, bool CanDoubleAfterSplit,
    bool CanSurrender = false)
{
    /// <summary> The same for the same cards and choices. </summary>
    public string Key
        => $"{string.Join(',', Hand)}|{DealerCard}|{string.Join(',', Seen)}|{CharlieCards}|{CanDouble}|{CanSplit}|{CanDoubleAfterSplit}|{CanSurrender}";
}

/// <param name="Board"> The open cards in the middle. </param>
/// <param name="Opponents"> The others who are still in this hand. </param>
/// <param name="FoldedPut"> What everybody has paid who is not in it any more, as far as the user can win it. </param>
/// <param name="Money"> What the user still has in front of them. </param>
/// <param name="Bet"> What the user has bet in this round of betting. </param>
/// <param name="Put"> What the user has bet in this hand. </param>
/// <param name="HighestBet"> The highest bet in this round of betting. </param>
/// <param name="LeastRaise"> The bet that a raise goes to at least. </param>
/// <param name="Step"> Bets are a multiple of this. </param>
public sealed record PokerSpot(int[] Hand, int[] Board, PokerOpponent[] Opponents, long FoldedPut, long Money, long Bet, long Put,
    long HighestBet, bool CanRaise, long LeastRaise, long Step)
{
    /// <summary> Everything that was bet in this hand, also what the user can't win because they have less. </summary>
    public required long TablePot { get; init; }

    /// <summary> What the user did in this hand so far. The others can guess the cards of the user from that, too. </summary>
    public PokerAction[] OwnActions { get; init; } = [];
    public PokerHabits OwnHabits { get; init; } = PokerHabits.Usual;

    /// <summary> What the user has to pay to stay in. </summary>
    public long ToCall
        => Math.Clamp(HighestBet - Bet, 0, Money);

    /// <summary> With this bet the user is all in. </summary>
    public long MostRaise
        => Bet + Money;

    /// <summary> What the user can win if they stay in. From each of the others, that is only as much as they put in themselves. </summary>
    public long Pot
        => Put + FoldedPut + Opponents.Sum(opponent => Math.Min(opponent.Put, Put + ToCall));

    /// <summary> The same for the same cards, bets and guesses about the others. </summary>
    public string Key
        => $"{string.Join(',', Hand)}|{string.Join(',', Board)}|{FoldedPut}|{Money}|{Bet}|{Put}|{HighestBet}|{CanRaise}|{LeastRaise}|{OwnActions.Length}|{string.Join(';', Opponents.Select(opponent => opponent.Key))}";
}

/// <summary> Somebody else who is still in the hand. </summary>
/// <param name="Actions"> What they did in this hand so far. </param>
/// <param name="ActsFirst"> Whether they have to decide before the user in the later rounds. </param>
public sealed record PokerOpponent(long Money, long Bet, long Put, PokerAction[] Actions, PokerHabits Habits, bool ActsFirst)
{
    public string Key
        => $"{Money},{Bet},{Put},{Actions.Length},{Habits},{ActsFirst}";
}

public enum PokerActionKind
{
    Fold,
    Check,
    Call,
    Raise
}

/// <param name="BoardCount"> How many cards were open then. </param>
/// <param name="Price"> What it cost to stay in, as a part of the pot after that. 0 if nothing had to be paid. </param>
public readonly record struct PokerAction(int BoardCount, PokerActionKind Kind, double Price, int Players = 2);

/// <summary> How often a player does something when they can. </summary>
/// <param name="StartRaise"> Raises before the first cards are open. </param>
/// <param name="StartStay"> Pays to stay in before the first cards are open. </param>
/// <param name="Bet"> Bets when nobody has done so. </param>
/// <param name="Raise"> Raises the bet of somebody else. </param>
/// <param name="Stay"> Does not fold when somebody has bet. </param>
/// <param name="Bluff"> How many bluffs they make, compared to professionals. 1 is as many. </param>
public readonly record struct PokerHabits(double StartRaise, double StartStay, double Bet, double Raise, double Stay, double Bluff = PokerHabits.UsualBluff)
{
    /// <summary> Who plays for fun bluffs less than a professional. </summary>
    public const double UsualBluff = 0.6;

    /// <summary> For a player nobody knows yet. </summary>
    public static readonly PokerHabits Usual = new(0.15, 0.55, 0.35, 0.12, 0.5);
}
