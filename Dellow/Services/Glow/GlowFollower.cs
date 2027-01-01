namespace Dellow.Services.Glow;

/// <summary>
/// Follows someone without jerks. It knows how fast they move, so it does not fall behind while they run, which plain smoothing would.
/// </summary>
public sealed class GlowFollower
{
    // Larger follows more closely, and smaller is smoother.
    private const float Speed = 20f;
    // Nobody runs this far in a moment, so they were teleported.
    private const float JumpDistance = 4f;

    private Vector3? _place;
    private Vector3 _velocity;

    /// <param name="target"> Where the person is now. </param>
    /// <param name="passed"> The seconds since the last time. </param>
    public Vector3 Follow(Vector3 target, float passed)
    {
        if (_place is not { } place || Vector3.Distance(place, target) > JumpDistance)
        {
            (_place, _velocity) = (target, Vector3.Zero);
            return target;
        }

        if (passed <= 0.0001f)
            return place;

        var kept = MathF.Exp(-Speed * passed);
        place += _velocity * passed;
        var missing = target - place;
        place += missing * (1f - kept * kept);
        _velocity += missing * ((1f - kept) * (1f - kept) / passed);
        _place = place;
        return place;
    }
}
