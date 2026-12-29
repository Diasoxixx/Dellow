namespace Dellow.Services.GameView;

/// <param name="Number"> Counts the updates of the game. </param>
/// <param name="Camera"> What the game was asked to show in that update. </param>
internal readonly record struct GameViewShot(int Number, GameViewCamera Camera, GameViewLens Lens);

/// <summary>
/// The game shows a picture some frames after it was asked to. This finds out how many, and whether the pictures that all
/// windows with a character share are the ones of this character, from how wide and high their view is.
/// </summary>
internal sealed class GameViewLensProbe
{
    // The same as in the shader. Two lenses after each other are always further apart.
    private const float Tolerance = 0.012f;
    private const int MaximumDelay = 4;
    private const int DefaultDelay = 1;
    private const int MinimumHits = 3;
    private const int MaximumMisses = 90;

    private readonly bool[] _isPossible = [.. Enumerable.Repeat(true, MaximumDelay + 1)];
    private int _hits;
    private int _misses;

    /// <summary> How many updates the picture of the game is behind. </summary>
    public int Delay { get; private set; } = DefaultDelay;

    /// <summary> Whether the lens of a picture can really be seen from it. </summary>
    public bool IsReliable
        => _hits >= MinimumHits;

    /// <summary> Whether another window has been drawing its character there for a while. </summary>
    public bool IsDisturbed { get; private set; }

    /// <param name="slope"> What was read from the picture that was there after the shot with this number. </param>
    /// <param name="shots"> The last shots, with the newest one at the end. </param>
    public void Add(Vector2 slope, int number, IReadOnlyList<GameViewShot> shots)
    {
        Span<bool> matches = stackalloc bool[MaximumDelay + 1];
        var (known, matching) = (0, 0);
        foreach (var shot in shots)
        {
            if (number - shot.Number is not (>= 0 and <= MaximumDelay) || !(shot.Lens.Slope is { X: > 0f, Y: > 0f }))
                continue;

            ++known;
            if (!Matches(slope, shot.Lens.Slope))
                continue;
            ++matching;
            matches[number - shot.Number] = true;
        }

        // Nothing can be said right after the start.
        if (known <= MaximumDelay)
            return;
        if (matching == 0)
        {
            if (++_misses < MaximumMisses)
                return;
            IsDisturbed |= IsReliable;
            _hits = 0;
            return;
        }

        _misses = 0;
        if (++_hits >= MinimumHits)
            IsDisturbed = false;
        if (matching == known)
            return;

        // The lens has just changed, so that the shots can be told from each other.
        var isAnyLeft = false;
        for (var i = 0; i <= MaximumDelay; ++i)
            isAnyLeft |= _isPossible[i] && matches[i];
        for (var i = 0; i <= MaximumDelay; ++i)
            _isPossible[i] = matches[i] && (_isPossible[i] || !isAnyLeft);
        if (!_isPossible[Delay])
            Delay = Array.IndexOf(_isPossible, true);
    }

    public static bool Matches(Vector2 slope, Vector2 known)
    {
        var difference = Vector2.Abs(slope / known - Vector2.One);
        return difference.X < Tolerance && difference.Y < Tolerance;
    }
}
