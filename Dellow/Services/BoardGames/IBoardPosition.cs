namespace Dellow.Services.BoardGames;

/// <summary> A position in chess or checkers. The squares count from 0 (a1) over 7 (h1) to 63 (h8). </summary>
public interface IBoardPosition
{
    /// <summary> The piece on a square. Those of the side that began are above zero, those of the other one below it. </summary>
    int this[int square] { get; }

    /// <summary> Whose turn it is: 1 for the side that began, and -1 for the other one. </summary>
    int Side { get; }

    /// <summary> The same for the same position. </summary>
    ulong Key { get; }
}
