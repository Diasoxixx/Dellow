using System.Collections;
using static Dellow.Services.BoardGames.SlappyBoardReader;

namespace Dellow.Services.CardGames;

/// <summary>
/// Looks at the card tables of the plugin Slappy and Grabby. This only reads what the plugin shows the user: the open cards
/// and their own. It must never look at anything else there, also if this computer runs the table and so knows more.
/// </summary>
public static class SlappyCardReader
{
    /// <summary> Has to be called while windows are drawn, because the plugin changes its tables then. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static CardTable Read(object plugin)
    {
        var tables = Get<object>(Get<object>(plugin, "games"), "Cards");
        var key = Get<string>(tables, "cardMine");
        if (key.Length == 0 || Get<IDictionary>(tables, "cardLives")[key] is not { } table || Find(table, "Heard") is not { } heard)
            return new CardTable(CardTableState.NoTable);

        var game = Get<object>(heard, "Game");
        var kind = Get<object>(game, "Kind").ToString();
        if (kind is not ("Blackjack" or "Poker"))
            return new CardTable(CardTableState.NoTable);
        if (Get<bool>(tables, "cardIsDealer"))
            return new CardTable(CardTableState.Dealer);

        var ownName = Get<string>(tables, "CardMe");
        var seats = Get<Array>(game, "Seats").Cast<object>().ToArray();
        var ownSeat = ownName.Length == 0 ? -1 : Array.FindIndex(seats, seat => Get<string>(seat, "Who") == ownName);
        if (ownSeat < 0)
            return new CardTable(CardTableState.NoTable);
        if (!Get<bool>(seats[ownSeat], "In"))
            return new CardTable(CardTableState.Waiting);

        var isOwnTurn = Get<int>(game, "Turn") == ownSeat;
        return kind == "Blackjack" ? ReadBlackjack(game, seats, ownSeat, isOwnTurn) : ReadPoker(tables, heard, game, seats, ownSeat, isOwnTurn);
    }

    private static CardTable ReadBlackjack(object game, object[] seats, int ownSeat, bool isOwnTurn)
    {
        var own = seats[ownSeat];
        var dealer = OpenCards(Get<IEnumerable<int>>(game, "Table"));
        if (!isOwnTurn || Get<object>(game, "Stage").ToString() != "Play" || dealer.Length != 1)
            return new CardTable(CardTableState.Waiting);

        var which = Get<int>(game, "Which");
        var hands = Get<List<int>[]>(own, "Hands");
        var hand = hands[which].ToArray();
        if (hand.Length < 2 || OpenCards(hand).Length != hand.Length)
            return new CardTable(CardTableState.Waiting);

        var seen = seats.SelectMany(seat => Get<List<int>[]>(seat, "Hands")).SelectMany(OpenCards).Concat(dealer).ToArray();
        var bet = Get<long[]>(own, "Bets")[which];
        var money = Get<long>(own, "Money");
        var allBets = seats.Sum(seat => Get<long[]>(seat, "Bets").Sum());
        var bank = Get<long>(game, "Bank");
        // The lowest two bits say what can be split, and the others how many cards win.
        var house = Get<int>(game, "House");
        var canSplit = which == 0 && hand.Length == 2 && hands[1].Count == 0 && (house & 3) switch
        {
            0 => BlackjackSolver.Count(hand[..1]).Total == BlackjackSolver.Count(hand[1..]).Total,
            1 => CardTable.RankOf(hand[0]) == CardTable.RankOf(hand[1]),
            _ => false
        };
        return new CardTable(CardTableState.Blackjack, true, new BlackjackSpot(hand, dealer[0], seen, house >> 2,
            hand.Length == 2 && CanAdd(1), canSplit && CanAdd(1), CanAdd(2)));

        // The dealer has to be able to pay everybody.
        bool CanAdd(int bets)
            => money >= bets * bet && allBets * 3 / 2 + bets * bet * 3 / 2 <= bank;
    }

    private static CardTable ReadPoker(object tables, object heard, object game, object[] seats, int ownSeat, bool isOwnTurn)
    {
        var own = seats[ownSeat];
        if (Get<bool>(own, "Folded") || Get<object>(game, "Stage").ToString() is not ("First" or "Flop" or "Turn" or "River")
            || ReadOwnCards(tables, heard) is not { } hand)
            return new CardTable(CardTableState.Waiting);

        var others = seats.Where((seat, index) => index != ownSeat && Get<bool>(seat, "Plays")).ToArray();
        var board = OpenCards(Get<IEnumerable<int>>(game, "Table"));
        if (others.Length == 0 || board.Length is not (0 or 3 or 4 or 5))
            return new CardTable(CardTableState.Waiting);

        var (money, bet, put) = (Get<long>(own, "Money"), Get<long>(own, "Bet"), Get<long>(own, "Put"));
        var highest = Get<long>(game, "High");
        var toCall = Math.Clamp(highest - bet, 0, money);
        // From each of the others the user can win only as much as they put in themselves.
        var pot = put + seats.Where((_, index) => index != ownSeat).Sum(seat => Math.Min(Get<long>(seat, "Put"), put + toCall));
        var most = bet + money;
        var least = Math.Min(highest + Get<long>(game, "Raise"), most);
        var canRaise = !Get<bool>(own, "Acted") && most > highest && others.Any(seat => Get<long>(seat, "Money") > 0);
        // The blinds have to be paid with any cards.
        var forced = board.Length == 0 ? Get<long>(game, "Big") : 0;
        var raisers = others.Count(seat => Get<long>(seat, "Bet") > forced);
        return new CardTable(CardTableState.Poker, isOwnTurn, Poker: new PokerSpot(hand, board, others.Length, raisers, pot, toCall, highest,
            canRaise, least, most, Math.Max(1, Get<long>(game, "Small"))));
    }

    /// <summary> The two cards of the user, in the way in which the plugin gets them to show them. Null as long as they are not dealt. </summary>
    private static int[]? ReadOwnCards(object tables, object heard)
    {
        if (Find(tables, "cardMe") is not { } player)
            return null;

        var getCards = player.GetType().GetMethod("Cards", Members, [heard.GetType()])
                       ?? throw new InvalidDataException("The plugin has no Cards.");
        return getCards.Invoke(player, [heard]) is int[] { Length: 2 } cards && OpenCards(cards).Length == 2 ? [.. cards] : null;
    }

    private static int[] OpenCards(IEnumerable<int> cards)
        => cards.Where(card => card is >= 0 and < CardTable.DeckSize).ToArray();
}
