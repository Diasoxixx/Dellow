namespace Dellow.Services;

/// <summary> Notices when the own character changes its job, once the game is done with that. </summary>
public sealed class JobWatch
{
    // Gear sets change the gear after the job, which would be in the way of a look.
    public const long SettlingMs = 1_500;

    private string? _handled;
    private string? _pending;
    private long _pendingSince;

    /// <summary> Handles the current job again, as if it had just been changed. </summary>
    public void Forget()
        => _handled = null;

    /// <summary> Has to be called often. Returns the job once after every change, also after logging in. </summary>
    /// <param name="job"> A character and its job, or null if there is none. </param>
    /// <param name="isReady"> Whether a look can be put on right now. The change is kept until then. </param>
    public string? Update(string? job, bool isReady, long now)
    {
        if (job == null || job == _handled)
        {
            _pending = null;
            // Someone who logs in again gets the look again.
            if (job == null)
                _handled = null;
            return null;
        }

        if (job != _pending)
            (_pending, _pendingSince) = (job, now);
        if (!isReady || now - _pendingSince < SettlingMs)
            return null;

        _pending = null;
        return _handled = job;
    }
}
