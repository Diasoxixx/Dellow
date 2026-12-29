namespace Dellow.Services.BoardGames;

/// <summary>
/// What a piece is worth on each square, in hundredths of a man. Learned from tens of thousands of games that Dellow played against itself,
/// because the three kinds of checkers are very different in this.
/// </summary>
/// <remarks>
/// Each table has four parts with the 32 dark squares, from the own first row to the last one: men and kings while the board is full,
/// and then men and kings when only a few pieces are left.
/// </remarks>
internal static class CheckersValues
{
    public const int KingPart = 32;
    public const int LatePart = 64;

    private static readonly short[] American =
    [
        93, 132, 147, 141, 112, 117, 112, 108, 118, 98, 116, 102, 95, 99, 99, 110,
        108, 88, 77, 84, 68, 74, 72, 97, 73, 120, 131, 123, 90, 90, 90, 90,
        133, 132, 124, 134, 147, 155, 142, 119, 137, 217, 188, 148, 176, 207, 192, 127,
        162, 177, 198, 168, 164, 193, 201, 165, 105, 154, 197, 191, 91, 158, 180, 137,
        104, 127, 141, 127, 103, 107, 106, 116, 104, 109, 105, 108, 114, 112, 108, 115,
        102, 120, 120, 112, 121, 136, 127, 121, 106, 128, 127, 126, 90, 90, 90, 90,
        111, 111, 119, 173, 104, 95, 129, 166, 117, 93, 102, 128, 101, 102, 113, 125,
        111, 119, 110, 112, 123, 122, 110, 100, 162, 133, 113, 104, 158, 134, 120, 120,
    ];

    private static readonly short[] LongKings =
    [
        106, 158, 164, 180, 100, 120, 129, 108, 88, 96, 111, 99, 74, 105, 98, 93,
        79, 93, 85, 83, 85, 83, 110, 113, 84, 106, 125, 133, 46, 46, 46, 46,
        138, 134, 184, 138, 136, 141, 150, 138, 133, 152, 134, 148, 147, 152, 148, 188,
        189, 146, 151, 144, 147, 147, 174, 150, 157, 150, 152, 146, 207, 242, 188, 181,
        43, 44, 44, 60, 23, 36, 42, 42, 43, 59, 41, 33, 37, 44, 50, 43,
        49, 56, 54, 41, 78, 79, 79, 45, 66, 122, 130, 115, 46, 46, 46, 46,
        134, 124, 92, 114, 134, 111, 115, 132, 121, 116, 119, 106, 107, 132, 127, 94,
        90, 119, 130, 110, 110, 120, 125, 129, 115, 114, 110, 134, 122, 95, 134, 134,
    ];

    private static readonly short[] Russian =
    [
        113, 131, 139, 132, 109, 115, 118, 106, 100, 105, 118, 108, 90, 105, 109, 107,
        101, 94, 75, 87, 75, 68, 81, 126, 120, 87, 76, 120, 44, 44, 44, 44,
        144, 125, 157, 126, 129, 139, 136, 136, 128, 146, 129, 133, 138, 140, 136, 169,
        176, 126, 139, 130, 136, 131, 148, 140, 157, 137, 136, 144, 205, 201, 173, 195,
        36, 47, 52, 43, 36, 37, 36, 25, 35, 40, 40, 25, 34, 50, 44, 22,
        23, 51, 50, 38, 58, 63, 73, 43, 45, 89, 86, 97, 44, 44, 44, 44,
        102, 101, 65, 95, 101, 80, 81, 95, 96, 88, 94, 78, 76, 99, 93, 66,
        60, 88, 95, 80, 69, 88, 89, 103, 92, 78, 79, 104, 91, 66, 96, 107,
    ];

    public static ReadOnlySpan<short> For(CheckersRules rules)
        => rules.HasFlag(CheckersRules.MenTakeBackwards) ? Russian : rules.HasFlag(CheckersRules.LongKings) ? LongKings : American;
}
