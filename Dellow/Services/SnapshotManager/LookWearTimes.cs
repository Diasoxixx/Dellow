using System.Collections.Concurrent;
using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Remembers when each look was put on the last time. That is in the folder of the look, so it stays when the look gets another name.
/// </summary>
public static class LookWearTimes
{
    // What was put on since the album was read.
    private static readonly ConcurrentDictionary<string, DateTime> Recent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Never throws, since wearing the look worked. </summary>
    public static void Remember(string snapshotPath, DateTime nowUtc)
    {
        Recent[snapshotPath] = nowUtc;
        try
        {
            File.WriteAllText(SnapshotPaths.From(snapshotPath).WornFile, nowUtc.ToString("o", CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not remember when '{snapshotPath}' was worn: {ex.Message}");
        }
    }

    /// <summary> The earliest time of all if it is not known. </summary>
    public static DateTime Read(string snapshotPath)
    {
        // Another look can have this name by now.
        Recent.TryRemove(snapshotPath, out _);
        try
        {
            var file = SnapshotPaths.From(snapshotPath).WornFile;
            return File.Exists(file)
                   && DateTime.TryParse(File.ReadAllText(file), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                ? time.ToUniversalTime()
                : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"Could not read when '{snapshotPath}' was worn: {ex.Message}");
            return DateTime.MinValue;
        }
    }

    public static DateTime Get(Snapshot look)
        => Recent.TryGetValue(look.FullName, out var recent) && recent > look.WornUtc ? recent : look.WornUtc;

    /// <summary> One of those that were not worn for the longest time, so that the same ones do not come again and again. </summary>
    /// <param name="looks"> At least one. </param>
    public static Snapshot PickRandom(IReadOnlyList<Snapshot> looks, Random random)
    {
        var order = looks.ToArray();
        // Many can have the same time, such as those that were never worn.
        random.Shuffle(order);
        return order.OrderBy(Get).ElementAt(random.Next((order.Length + 1) / 2));
    }

    /// <summary> Such as "worn yesterday". Empty if it is not known. </summary>
    public static string Describe(DateTime wornUtc, DateTime nowUtc)
    {
        if (wornUtc == DateTime.MinValue)
            return string.Empty;

        var worn = wornUtc.ToLocalTime().Date;
        return (nowUtc.ToLocalTime().Date - worn).Days switch
        {
            <= 0 => "worn today",
            1 => "worn yesterday",
            < 14 and var days => $"worn {days} days ago",
            _ => $"worn {worn:d}"
        };
    }
}
