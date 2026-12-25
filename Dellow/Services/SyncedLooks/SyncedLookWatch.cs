namespace Dellow.Services.SyncedLooks;

/// <summary> Decides when the look of one person is written down. Times are in milliseconds. </summary>
internal sealed class SyncedLookWatch
{
    // People try on several things in a row. Only what they keep on is remembered.
    internal const long MinimumWornMs = 8_000;
    // While a look is loading, its files are not all there yet.
    internal const long SearchAgainMs = 60_000;
    // Files that did not come for so long are not looked for all the time. This also keeps the date up to date.
    internal const long LongestPauseMs = 600_000;

    private string? _worn;
    private long _wornSince;
    private string? _savedContent;
    private bool _isComplete;
    private long _savedAt;
    private string? _folder;
    private long? _visibleSince;
    private int _foundCount;
    private long _pause = SearchAgainMs;

    /// <summary> What was written down last. </summary>
    public SyncedLook? LastLook { get; private set; }

    /// <param name="look"> The same for as long as the same is worn. </param>
    /// <param name="content"> Changes with everything that is known about the look. </param>
    public bool ShouldSave(string look, string content, long now)
    {
        if (_worn != look)
        {
            _worn = look;
            _wornSince = now;
            _folder = null;
            _visibleSince = null;
            return false;
        }

        if (now - _wornSince < MinimumWornMs)
            return false;

        return _savedContent != content || now - _savedAt >= (_isComplete ? LongestPauseMs : _pause);
    }

    /// <summary>
    /// Where the picture of what is worn now belongs. Null until the look has been on the character for a while, because
    /// they still wear the last one while the new one loads.
    /// </summary>
    public string? GetPictureFolder(long now)
        => _visibleSince is { } since && now - since >= MinimumWornMs ? _folder : null;

    /// <param name="folder"> Where the look was saved. </param>
    /// <param name="isComplete"> Whether all files were found. </param>
    /// <param name="isVisible"> Whether all files that can be seen were found. </param>
    public void SetSaved(SyncedLook look, string folder, string content, bool isComplete, bool isVisible, long now)
    {
        // Nothing was downloaded since the last time, so what is still missing will not come.
        var hasNothingNew = _savedContent == content && _foundCount == look.Places.Count;
        isVisible |= hasNothingNew;
        _pause = hasNothingNew ? Math.Min(_pause * 2, LongestPauseMs) : SearchAgainMs;
        _foundCount = look.Places.Count;
        LastLook = look;
        _folder = folder;
        _visibleSince = isVisible ? _visibleSince ?? now : null;
        _savedContent = content;
        _isComplete = isComplete;
        _savedAt = now;
    }

    /// <summary> The person is not near anymore. </summary>
    public void Leave()
    {
        _worn = null;
        // Written down again when they come back, for the date.
        _savedContent = null;
        _folder = null;
        _visibleSince = null;
    }
}
