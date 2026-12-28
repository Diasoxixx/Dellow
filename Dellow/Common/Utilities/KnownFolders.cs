using System.Collections.Concurrent;

namespace Dellow.Common.Utilities;

/// <summary>
/// Whether folders are there, for windows that ask in every frame. A hard disk that sleeps or a drive in the network can take
/// seconds to answer, and the game would stand still until then. So it is asked in the background.
/// </summary>
public static class KnownFolders
{
    private const long LifetimeMs = 2_000;
    // Only a few are asked for at a time, and the rest are from earlier.
    private const int MaximumKept = 500;

    private readonly record struct Answer(bool Exists, long ReadAt, bool IsReading);

    private static readonly ConcurrentDictionary<string, Answer> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Never waits. The answer can be a few seconds old. </summary>
    /// <param name="untilKnown"> The answer for a folder that nobody asked for yet. </param>
    public static bool Exists(string path, bool untilKnown = true)
    {
        var isKnown = Known.TryGetValue(path, out var known);
        if (!isKnown)
            known = new Answer(untilKnown, 0, false);
        if (known.IsReading || (isKnown && Environment.TickCount64 - known.ReadAt < LifetimeMs))
            return known.Exists;

        if (Known.Count >= MaximumKept)
            Known.Clear();
        Known[path] = known with { IsReading = true };
        Task.Run(() => Read(path));
        return known.Exists;
    }

    /// <summary> Asks the disk right now. Not for the main thread. </summary>
    public static void Read(string path)
        => Known[path] = new Answer(Directory.Exists(path), Environment.TickCount64, false);
}
