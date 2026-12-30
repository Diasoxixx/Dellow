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
        112, 124, 127, 130, 111, 118, 116, 110, 105, 108, 110, 110, 101, 109, 107, 106,
        105, 106, 105, 105, 118, 115, 118, 114, 125, 155, 159, 166, 100, 100, 100, 100,
        365, 339, 414, 366, 312, 287, 301, 359, 297, 333, 279, 294, 270, 331, 287, 366,
        362, 287, 332, 280, 304, 288, 322, 373, 349, 297, 281, 325, 352, 339, 338, 343,
        102, 119, 120, 122, 96, 108, 110, 102, 94, 101, 99, 91, 94, 105, 103, 93,
        94, 101, 103, 93, 109, 111, 111, 97, 105, 130, 128, 130, 100, 100, 100, 100,
        159, 138, 149, 156, 164, 158, 161, 143, 159, 168, 159, 161, 165, 165, 158, 151,
        154, 162, 163, 161, 160, 164, 171, 136, 156, 163, 166, 165, 163, 162, 142, 158,
    ];

    private static readonly short[] Russian =
    [
        111, 113, 112, 117, 107, 107, 106, 110, 106, 104, 104, 106, 103, 103, 103, 108,
        107, 104, 98, 105, 109, 101, 104, 113, 125, 126, 114, 137, 100, 100, 100, 100,
        346, 297, 364, 341, 300, 262, 279, 333, 324, 307, 277, 272, 264, 317, 279, 336,
        337, 271, 309, 242, 274, 260, 294, 341, 362, 294, 251, 315, 360, 298, 300, 373,
        91, 101, 105, 108, 93, 101, 101, 97, 93, 100, 101, 91, 91, 102, 100, 89,
        91, 99, 100, 91, 101, 101, 103, 96, 104, 108, 105, 111, 100, 100, 100, 100,
        104, 92, 93, 101, 106, 102, 102, 103, 92, 108, 99, 102, 102, 103, 102, 94,
        92, 100, 107, 103, 100, 103, 107, 88, 95, 102, 103, 103, 101, 102, 96, 94,
    ];

    public static ReadOnlySpan<short> For(CheckersRules rules)
        => rules.HasFlag(CheckersRules.MenTakeBackwards) ? Russian : rules.HasFlag(CheckersRules.LongKings) ? LongKings : American;
}
