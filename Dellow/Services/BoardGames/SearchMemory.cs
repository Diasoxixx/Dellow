namespace Dellow.Services.BoardGames;

/// <summary> What a score in <see cref="SearchMemory"/> says about the real one. </summary>
internal enum ScoreBound : byte
{
    None,
    Exact,
    AtLeast,
    AtMost
}

/// <summary> What was found out about positions. It is large, so one is used again for the next search, but never for two at once. </summary>
public sealed class SearchMemory
{
    private const int Bits = 20;

    /// <param name="Move"> The best move, written as a number by the game that is played. </param>
    internal record struct Entry(ulong Key, ushort Move, short Score, sbyte Depth, ScoreBound Bound);

    private readonly Entry[] _entries = new Entry[1 << Bits];

    internal ref Entry this[ulong key]
        => ref _entries[key >> 64 - Bits];

    public void Clear()
        => Array.Clear(_entries);
}

/// <summary> A win is worth almost the same however far away it is, so that the shortest one is chosen. </summary>
internal static class WinScore
{
    public const int Win = 30_000;
    public const int Limit = Win - 500;
    public const int Infinite = 32_000;

    /// <summary> In how many own moves the side that is on wins, or below zero, in how many it loses. Null if that is open. </summary>
    public static int? GetMoves(int score)
        => score > Limit ? (Win - score + 1) / 2
            : score < -Limit ? -((Win + score + 1) / 2)
            : null;

    /// <summary> In the memory, a win is counted from its position, and not from the start of the search. </summary>
    public static int ToMemory(int score, int ply)
        => score > Limit ? score + ply : score < -Limit ? score - ply : score;

    public static int FromMemory(int score, int ply)
        => score > Limit ? score - ply : score < -Limit ? score + ply : score;
}

internal sealed class OutOfTimeException : Exception;
