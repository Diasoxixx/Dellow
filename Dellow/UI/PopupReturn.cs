namespace Dellow.UI;

/// <summary>
/// Windows for files and folders close the popup that they were opened from. This opens it again afterwards, so that nothing that
/// was chosen there is lost.
/// </summary>
internal sealed class PopupReturn
{
    private const long LongestWait = 1000;

    private long? _wanted;

    public void Ask()
        => _wanted = Environment.TickCount64;

    /// <summary> Has to be called in each frame, before the popup is drawn. </summary>
    public void Open(string popupId)
    {
        // Not when the user only comes back to the page much later.
        if (_wanted is { } time && Environment.TickCount64 - time < LongestWait)
            ImGui.OpenPopup(popupId);
        _wanted = null;
    }
}
