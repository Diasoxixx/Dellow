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
    /// <param name="memory"> Gets to see what the others do at a poker table. </param>
    public static CardTable Read(object plugin, PokerMemory memory)
    {
        var tables = Get<object>(Get<object>(plugin, "games"), "Cards");
        var key = Get<string>(tables, "cardMine");
        if (key.Length == 0 || Get<IDictionary>(tables, "cardLives")[key] is not { } table || Find(table, "Heard") is not { } heard)
            return new CardTable(CardTableState.NoTable);

        var game = Get<object>(heard, "Game");
        var kind = Get<object>(game, "Kind").ToString();
        if (kind is not ("Blackjack" or "Poker"))
            return new CardTable(CardTableState.NoTable);
        var seats = Get<Array>(game, "Seats").Cast<object>().ToArray();
        if (kind == "Poker")
            memory.Look(ReadView(key, game, seats));
        if (Get<bool>(tables, "cardIsDealer"))
            return new CardTable(CardTableState.Dealer);

        var ownName = Get<string>(tables, "CardMe");
        var ownSeat = ownName.Length == 0 ? -1 : Array.FindIndex(seats, seat => Get<string>(seat, "Who") == ownName);
        if (ownSeat < 0)
            return new CardTable(CardTableState.NoTable);
        // The lowest two bits say what can be split, and the others how many cards win.
        var house = Get<int>(game, "House");
        var rules = new BlackjackRules((BlackjackSplit)(house & 3), house >> 2);
        if (kind == "Blackjack" && Get<object>(game, "Stage").ToString() == "Bets")
            return new CardTable(CardTableState.BlackjackBets, Rules: rules);
        if (!Get<bool>(seats[ownSeat], "In"))
            return new CardTable(CardTableState.Waiting);

        var isOwnTurn = Get<int>(game, "Turn") == ownSeat;
        return kind == "Blackjack" ? ReadBlackjack(game, seats, ownSeat, isOwnTurn, rules) : ReadPoker(tables, heard, game, seats, ownSeat, isOwnTurn, memory);
    }

    /// <summary> Where the buttons are now. Null if the user can't press any, also because they just did. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyControls? ReadControls(object plugin)
    {
        var tables = PartOf(Get<object>(Get<object>(plugin, "games"), "Cards"), "Moves");
        // They are faded in and out.
        if (Get<float>(tables, "cardBar") < 0.6f)
            return null;

        var (min, max) = Get<(Vector2, Vector2)>(tables, "cardActsBox");
        return min == max ? null : new SlappyControls(min, max, Get<long>(tables, "cardTo"));
    }

    private static CardTable ReadBlackjack(object game, object[] seats, int ownSeat, bool isOwnTurn, BlackjackRules rules)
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
        var canSplit = which == 0 && hand.Length == 2 && hands[1].Count == 0 && rules.Split switch
        {
            BlackjackSplit.SameValue => BlackjackSolver.Count(hand[..1]).Total == BlackjackSolver.Count(hand[1..]).Total,
            BlackjackSplit.SameRank => CardTable.RankOf(hand[0]) == CardTable.RankOf(hand[1]),
            _ => false
        };
        return new CardTable(CardTableState.Blackjack, true, new BlackjackSpot(hand, dealer[0], seen, rules.CharlieCards,
            hand.Length == 2 && CanAdd(1), canSplit && CanAdd(1), CanAdd(2)));

        // The dealer has to be able to pay everybody.
        bool CanAdd(int bets)
            => money >= bets * bet && allBets * 3 / 2 + bets * bet * 3 / 2 <= bank;
    }

    private static CardTable ReadPoker(object tables, object heard, object game, object[] seats, int ownSeat, bool isOwnTurn, PokerMemory memory)
    {
        var own = seats[ownSeat];
        if (Get<bool>(own, "Folded") || !IsBetting(game) || ReadOwnCards(tables, heard) is not { } hand)
            return new CardTable(CardTableState.Waiting);

        var others = seats.Where((_, index) => index != ownSeat).ToLookup(seat => Get<bool>(seat, "Plays"));
        var board = OpenCards(Get<IEnumerable<int>>(game, "Table"));
        if (!others[true].Any() || board.Length is not (0 or 3 or 4 or 5))
            return new CardTable(CardTableState.Waiting);

        var (money, bet, put) = (Get<long>(own, "Money"), Get<long>(own, "Bet"), Get<long>(own, "Put"));
        var highest = Get<long>(game, "High");
        var most = bet + money;
        var canRaise = !Get<bool>(own, "Acted") && most > highest && others[true].Any(seat => Get<long>(seat, "Money") > 0);
        var staysIn = Math.Min(put + money, put + Math.Max(0, highest - bet));
        // After the first round, it starts beside the dealer button and goes around from there.
        var start = Get<int>(game, "Button") + 1;
        var ownPosition = PositionOf(ownSeat);
        var opponents = others[true].Select(seat =>
        {
            var name = Get<string>(seat, "Who");
            return new PokerOpponent(Get<long>(seat, "Money"), Get<long>(seat, "Bet"), Get<long>(seat, "Put"), memory.ActionsOf(name), memory.HabitsOf(name),
                PositionOf(Array.IndexOf(seats, seat)) < ownPosition);
        }).ToArray();
        return new CardTable(CardTableState.Poker, isOwnTurn, Poker: new PokerSpot(hand, board, opponents,
            others[false].Sum(seat => Math.Min(Get<long>(seat, "Put"), staysIn)), money, bet, put, highest, canRaise,
            Math.Min(highest + Get<long>(game, "Raise"), most), Math.Max(1, Get<long>(game, "Small")))
        {
            TablePot = seats.Sum(seat => Get<long>(seat, "Put")),
            OwnActions = memory.ActionsOf(Get<string>(own, "Who")),
            OwnHabits = memory.HabitsOf(Get<string>(own, "Who"))
        });

        int PositionOf(int seat)
            => (seat - start + seats.Length) % seats.Length;
    }

    /// <summary> What everybody at the table sees. </summary>
    private static PokerView ReadView(string table, object game, object[] seats)
        => new(table, Get<int>(game, "Round"), IsBetting(game), OpenCards(Get<IEnumerable<int>>(game, "Table")), Get<long>(game, "High"),
            [.. seats.Select(seat => new PokerViewSeat(Get<string>(seat, "Who"), Get<long>(seat, "Bet"), Get<long>(seat, "Put"),
                Get<object>(seat, "Did").ToString() switch
                {
                    "Fold" => PokerActionKind.Fold,
                    "Check" => PokerActionKind.Check,
                    "Call" => PokerActionKind.Call,
                    "Raise" or "AllIn" => PokerActionKind.Raise,
                    _ => null
                }, Get<int>(seat, "DidNo"), Get<bool>(seat, "Plays"), IsBetting(game) ? null : ReadShownCards(seat)))]);

    /// <summary> The cards that a player has turned over for everybody at the end of a hand. </summary>
    private static int[]? ReadShownCards(object seat)
        => OpenCards(Get<List<int>[]>(seat, "Hands")[0]) is { Length: 2 } cards ? cards : null;

    private static bool IsBetting(object game)
        => Get<object>(game, "Stage").ToString() is "First" or "Flop" or "Turn" or "River";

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
