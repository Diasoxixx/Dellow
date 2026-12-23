namespace Dellow.Services;

/// <summary> Something that takes a while, for the loading circles. Can be read and reported to from any thread. </summary>
public sealed class RunningTask(string label)
{
    // Shorter work would only make the circle flicker.
    private const long MinimumVisibleMs = 250;

    private readonly long _startTick = Environment.TickCount64;
    private volatile float _progress = -1f;

    public string Label { get; } = label;

    /// <summary> Between 0 and 1, or null while it is unknown how much work is left. </summary>
    public float? Progress
        => _progress < 0f ? null : _progress;

    public bool IsVisible
        => Environment.TickCount64 - _startTick >= MinimumVisibleMs;

    /// <summary> The percentage, if known, and the elapsed time. </summary>
    public string Status
    {
        get
        {
            var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - _startTick);
            var time = elapsed.TotalMinutes >= 1
                ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s"
                : $"{elapsed.Seconds}s";
            return Progress is { } progress ? $"{(int)(progress * 100f)}% ({time})" : $"({time})";
        }
    }

    public void Report(float progress)
        => _progress = Math.Clamp(progress, 0f, 1f);
}
