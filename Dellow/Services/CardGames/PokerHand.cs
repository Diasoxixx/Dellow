using System.Numerics;

namespace Dellow.Services.CardGames;

public enum PokerHandKind
{
    HighCard,
    Pair,
    TwoPair,
    ThreeOfAKind,
    Straight,
    Flush,
    FullHouse,
    FourOfAKind,
    StraightFlush
}

/// <summary> Finds out how strong a hand is in poker. </summary>
public static class PokerHand
{
    private const int KindShift = 20;

    /// <summary> The best five of up to seven cards. A higher number wins, and the same number shares. </summary>
    public static int Rate(ReadOnlySpan<int> cards)
    {
        // One bit for each rank, from the two to the ace. The first is for ranks that are there once or more, and so on.
        int once = 0, twice = 0, three = 0, four = 0;
        Span<int> suits = stackalloc int[4];
        suits.Clear();
        foreach (var card in cards)
        {
            var bit = BitOf(card);
            four |= three & bit;
            three |= twice & bit;
            twice |= once & bit;
            once |= bit;
            suits[CardTable.SuitOf(card)] |= bit;
        }

        var flush = 0;
        foreach (var suit in suits)
            if (BitOperations.PopCount((uint)suit) >= 5)
                flush = suit;

        if (flush != 0 && StraightOf(flush) is > 0 and var straightFlush)
            return Of(PokerHandKind.StraightFlush, straightFlush);
        if (four != 0)
            return Of(PokerHandKind.FourOfAKind, Highest(four), Highest(once & ~TopBit(four)));

        var topThree = TopBit(three);
        // The pair can also come from a second three of a kind.
        if (topThree != 0 && (twice & ~topThree) is not 0 and var pairs)
            return Of(PokerHandKind.FullHouse, Highest(three), Highest(pairs));
        if (flush != 0)
            return Of(PokerHandKind.Flush, Top(flush, 5));
        if (StraightOf(once) is > 0 and var straight)
            return Of(PokerHandKind.Straight, straight);
        if (topThree != 0)
            return Of(PokerHandKind.ThreeOfAKind, Highest(three), Top(once & ~topThree, 2));
        if (twice == 0)
            return Of(PokerHandKind.HighCard, Top(once, 5));

        var firstPair = TopBit(twice);
        if ((twice & ~firstPair) is 0)
            return Of(PokerHandKind.Pair, Highest(twice), Top(once & ~firstPair, 3));

        var both = firstPair | TopBit(twice & ~firstPair);
        // The two pairs in their order, then the card beside them.
        return ((int)PokerHandKind.TwoPair << KindShift) | (Highest(both) << 8) | (Highest(both & ~firstPair) << 4) | Highest(once & ~both);
    }

    public static PokerHandKind KindOf(int rating)
        => (PokerHandKind)(rating >> KindShift);

    public static string NameOf(PokerHandKind kind)
        => kind switch
        {
            PokerHandKind.HighCard => "High card",
            PokerHandKind.Pair => "Pair",
            PokerHandKind.TwoPair => "Two pair",
            PokerHandKind.ThreeOfAKind => "Three of a kind",
            PokerHandKind.Straight => "Straight",
            PokerHandKind.Flush => "Flush",
            PokerHandKind.FullHouse => "Full house",
            PokerHandKind.FourOfAKind => "Four of a kind",
            _ => "Straight flush"
        };

    /// <summary> One bit for each rank, from the two to the ace. </summary>
    internal static int BitOf(int card)
    {
        var rank = CardTable.RankOf(card);
        return 1 << (rank == 0 ? 12 : rank - 1);
    }

    private static int Of(PokerHandKind kind, int others)
        => ((int)kind << KindShift) | others;

    private static int Of(PokerHandKind kind, int rank, int others)
        => ((int)kind << KindShift) | (rank << 13) | others;

    private static int Highest(int ranks)
        => ranks == 0 ? 0 : BitOperations.Log2((uint)ranks);

    private static int TopBit(int ranks)
        => ranks == 0 ? 0 : 1 << Highest(ranks);

    /// <summary> Only the highest of them. As bits, these compare like the cards one after the other. </summary>
    private static int Top(int ranks, int count)
    {
        while (BitOperations.PopCount((uint)ranks) > count)
            ranks &= ranks - 1;
        return ranks;
    }

    /// <summary> The highest card of a straight, counted from 1. 0 if there is none. </summary>
    internal static int StraightOf(int ranks)
    {
        // The ace also comes before the two.
        var row = (ranks << 1) | (ranks >> 12);
        row &= row << 1;
        row &= row << 2;
        row &= (ranks << 1 | ranks >> 12) << 4;
        return row == 0 ? 0 : BitOperations.Log2((uint)row);
    }
}
