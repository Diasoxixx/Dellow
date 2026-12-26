namespace Dellow.Services;

/// <summary> Notices when the own character has worn the same thing for a while. </summary>
public sealed class OwnLookWatch
{
    // Shorter than this is mostly someone who tries things on.
    public const long SettlingMs = 60_000;

    private string? _handled;
    private string? _pending;
    private long _pendingSince;

    /// <summary> Has to be called often. Returns what is worn once after every change that stays. </summary>
    /// <param name="worn"> What a character wears, or null if that is not known or not its own choice. </param>
    /// <param name="isReady"> Whether it can be saved right now. It is kept until then. </param>
    public string? Update(string? worn, bool isReady, long now)
    {
        if (worn == null || worn == _handled)
        {
            _pending = null;
            return null;
        }

        if (worn != _pending)
            (_pending, _pendingSince) = (worn, now);
        if (!isReady || now - _pendingSince < SettlingMs)
            return null;

        _pending = null;
        return _handled = worn;
    }
}
