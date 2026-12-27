using System.Globalization;

namespace Dellow.Services.World;

/// <summary> The clock of the game world, in its own seconds since the start of its calendar. </summary>
public readonly record struct WorldTime(double Seconds)
{
    public const int MinutesPerDay = 24 * 60;
    /// <summary> A month, in which the moon goes through all of its phases once. </summary>
    public const int DaysPerMonth = 32;

    /// <summary> How much faster than the real one it runs: 70 minutes for a day. </summary>
    public const double NormalSpeed = 144d / 7d;

    private const int SecondsPerMinute = 60;
    private const int SecondsPerDay = MinutesPerDay * SecondsPerMinute;

    public int MinuteOfDay
        => (int)(PositiveSeconds % SecondsPerDay) / SecondsPerMinute;

    /// <summary> The first one is 1. </summary>
    public int DayOfMonth
        => (int)(Math.Floor(PositiveSeconds / SecondsPerDay) % DaysPerMonth) + 1;

    private double PositiveSeconds
        => Math.Max(Seconds, 0d);

    /// <summary> The same day at another time. </summary>
    public WorldTime WithMinute(int minute)
        => new(Math.Floor(PositiveSeconds / SecondsPerDay) * SecondsPerDay + Math.Clamp(minute, 0, MinutesPerDay - 1) * (double)SecondsPerMinute);

    /// <summary> The same time on another day of the month. </summary>
    public WorldTime WithDay(int day)
        => new(PositiveSeconds + (Math.Clamp(day, 1, DaysPerMonth) - DayOfMonth) * (double)SecondsPerDay);

    /// <param name="speed"> One is as fast as in the game, and zero stands still. </param>
    public WorldTime After(double realSeconds, double speed)
        => new(Seconds + realSeconds * speed * NormalSpeed);

    public override string ToString()
        => Format(MinuteOfDay);

    public static string Format(int minute)
        => string.Create(CultureInfo.InvariantCulture, $"{minute / 60:00}:{minute % 60:00}");

    /// <summary> Reads 18, 18:30 or 6:30pm. </summary>
    /// <returns> The minute of the day, or null if it is something else. </returns>
    public static int? Parse(string text)
    {
        text = text.Trim().ToLowerInvariant();
        var isAfternoon = text.EndsWith("pm", StringComparison.Ordinal);
        var hasHalf = isAfternoon || text.EndsWith("am", StringComparison.Ordinal);
        if (hasHalf)
            text = text[..^2].TrimEnd();

        var parts = text.Split(':');
        var minute = 0;
        if (parts.Length > 2 || !TryRead(parts[0], out var hour) || (parts.Length == 2 && !TryRead(parts[1], out minute)) || minute > 59)
            return null;

        if (hasHalf)
        {
            if (hour is < 1 or > 12)
                return null;

            hour = hour % 12 + (isAfternoon ? 12 : 0);
        }

        // Midnight is also called 24:00.
        return hour < 24 ? hour * 60 + minute : hour == 24 && minute == 0 ? 0 : null;

        static bool TryRead(string number, out int value)
            => int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
