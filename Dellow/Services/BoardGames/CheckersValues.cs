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
        109, 117, 123, 124, 107, 115, 115, 107, 103, 106, 109, 108, 100, 106, 107, 105,
        100, 103, 104, 103, 116, 113, 117, 111, 121, 153, 157, 162, 100, 100, 100, 100,
        371, 348, 418, 284, 324, 294, 290, 346, 300, 339, 263, 287, 272, 321, 278, 373,
        364, 262, 306, 290, 293, 274, 327, 377, 283, 278, 290, 329, 327, 338, 341, 340,
        100, 116, 118, 116, 94, 105, 109, 100, 92, 100, 99, 89, 92, 102, 101, 91,
        91, 99, 100, 91, 107, 110, 108, 97, 104, 127, 125, 128, 100, 100, 100, 100,
        153, 132, 147, 178, 158, 153, 163, 139, 153, 163, 161, 159, 160, 164, 155, 148,
        153, 167, 164, 153, 162, 163, 165, 131, 176, 166, 157, 160, 164, 158, 137, 153,
    ];

    private static readonly short[] Russian =
    [
        106, 107, 107, 114, 106, 105, 104, 108, 104, 103, 102, 105, 102, 102, 102, 105,
        106, 102, 96, 102, 106, 100, 103, 111, 123, 124, 117, 136, 100, 100, 100, 100,
        362, 307, 375, 333, 323, 266, 284, 302, 331, 310, 276, 272, 262, 313, 275, 352,
        340, 259, 306, 257, 262, 244, 306, 349, 314, 281, 260, 328, 322, 298, 304, 373,
        89, 97, 102, 106, 91, 98, 97, 95, 90, 98, 98, 89, 90, 101, 98, 86,
        90, 96, 98, 90, 99, 100, 102, 95, 103, 108, 103, 109, 100, 100, 100, 100,
        98, 88, 91, 100, 101, 98, 98, 104, 89, 104, 95, 99, 99, 101, 99, 91,
        91, 99, 103, 98, 99, 103, 102, 84, 103, 102, 99, 98, 108, 100, 92, 91,
    ];

    public static ReadOnlySpan<short> For(CheckersRules rules)
        => rules.HasFlag(CheckersRules.MenTakeBackwards) ? Russian : rules.HasFlag(CheckersRules.LongKings) ? LongKings : American;
}
