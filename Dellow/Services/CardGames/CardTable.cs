namespace Dellow.Services.CardGames;

public enum CardTableState
{
    /// <summary> The user does not sit at a table for blackjack or poker. </summary>
    NoTable,
    /// <summary> The user deals. There is nothing to decide for the dealer. </summary>
    Dealer,
    /// <summary> No round is on, or the user is not in it (any more). </summary>
    Waiting,
    Blackjack,
    Poker
}

/// <summary>
/// What the user can see at a card table. A card is a number from 0 to 51. The suits come one after the other, each from ace to king.
/// </summary>
public sealed record CardTable(CardTableState State, bool IsOwnTurn = false, BlackjackSpot? Blackjack = null, PokerSpot? Poker = null)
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

/// <param name="Hand"> The hand of the user that is played now. </param>
/// <param name="DealerCard"> The open card of the dealer. </param>
/// <param name="Seen"> All open cards on the table, with these. </param>
/// <param name="CharlieCards"> A hand with this many cards wins if it is not over 21. 0 if there is no such rule. </param>
/// <param name="CanDoubleAfterSplit"> Whether the money is enough to split and then double one of the hands. </param>
public sealed record BlackjackSpot(int[] Hand, int DealerCard, int[] Seen, int CharlieCards, bool CanDouble, bool CanSplit, bool CanDoubleAfterSplit)
{
    /// <summary> The same for the same cards and choices. </summary>
    public string Key
        => $"{string.Join(',', Hand)}|{DealerCard}|{string.Join(',', Seen)}|{CharlieCards}|{CanDouble}|{CanSplit}|{CanDoubleAfterSplit}";
}

/// <param name="Board"> The open cards in the middle. </param>
/// <param name="Opponents"> How many others are still in this hand. </param>
/// <param name="Raisers"> How many of them have raised in this round of betting. </param>
/// <param name="Pot"> What the user can win now, without what they still have to pay. </param>
/// <param name="ToCall"> What the user has to pay to stay in. </param>
/// <param name="LeastRaise"> The bet that a raise goes to at least. </param>
/// <param name="MostRaise"> With this the user is all in. </param>
/// <param name="Step"> Bets are a multiple of this. </param>
public sealed record PokerSpot(int[] Hand, int[] Board, int Opponents, int Raisers, long Pot, long ToCall, long HighestBet, bool CanRaise,
    long LeastRaise, long MostRaise, long Step)
{
    /// <summary> The same as long as the chances are the same. </summary>
    public string Key
        => $"{string.Join(',', Hand)}|{string.Join(',', Board)}|{Opponents}|{Raisers}";
}
