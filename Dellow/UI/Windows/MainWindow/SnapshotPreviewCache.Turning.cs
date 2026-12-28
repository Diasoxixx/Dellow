using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary>
/// Small photos show the look from all sides one after the other while the mouse rests on them. The wheel and dragging
/// belong to the list that they are in.
/// </summary>
internal sealed partial class SnapshotPreviewCache
{
    // Nothing should move when the mouse only passes by.
    private const long RestMs = 600;
    private const long SideMs = 700;
    private const float TooltipSize = 320f;

    private string? _turned;
    private string[] _sides = [];
    private Task<string[]>? _sidesToCome;
    private long _turnedAt;
    private int _turnedFrame;
    private int _loadedSide;

    /// <summary> The photo of a look, or the side that it is turned to while the mouse is on it. </summary>
    public IDalamudTextureWrap? GetTurning(string snapshotPath)
    {
        var front = Get(snapshotPath);
        if (_turned != snapshotPath || _turnedFrame < ImGui.GetFrameCount() - 1 || _sides.Length == 0)
            return front;

        // All of them are there before it turns to them.
        var pictures = Array.ConvertAll(_sides, Get);
        var rested = Environment.TickCount64 - _turnedAt - RestMs;
        var side = rested < 0 ? 0 : (int)((rested / SideMs + 1) % _sides.Length);
        if (pictures[side] != null)
            _loadedSide = side;
        return pictures[_loadedSide] ?? front;
    }

    /// <summary> Has to be called right after the item that shows the photo. </summary>
    public void TurnWhileHovered(string snapshotPath)
    {
        if (!ImGui.IsItemHovered())
            return;

        var frame = ImGui.GetFrameCount();
        if (_turned != snapshotPath || _turnedFrame < frame - 1)
        {
            (_turned, _turnedAt, _loadedSide) = (snapshotPath, Environment.TickCount64, 0);
            _sides = [];
            // Not here, because the disk can be asleep.
            _sidesToCome = Task.Run(() => LookSidePhotos.Find(snapshotPath));
        }

        if (_sidesToCome is { IsCompleted: true } sides)
        {
            _sidesToCome = null;
            if (sides.IsCompletedSuccessfully && sides.Result is { Length: > 0 } others)
                _sides = [snapshotPath, .. others];
        }

        _turnedFrame = frame;
    }

    /// <summary> Shows the photo larger while the mouse is on the item before this, or only the text if there is no photo. </summary>
    public void DrawTooltip(string? snapshotPath, string text = "")
    {
        if (!ImGui.IsItemHovered())
            return;

        if (snapshotPath != null)
            TurnWhileHovered(snapshotPath);
        if (snapshotPath == null || Get(snapshotPath) is not { } front)
        {
            if (text.Length > 0)
                Im.Tooltip.OnHover(text);
            return;
        }

        // All sides get the same place, so that nothing jumps.
        var size = front.Size * (TooltipSize * ImGuiHelpers.GlobalScale / Math.Max(front.Width, front.Height));
        using var tooltip = ImRaii.Tooltip();
        AlbumUi.DrawPicture(GetTurning(snapshotPath), ImGui.GetCursorScreenPos(), size, showsAll: true);
        ImGui.Dummy(size);
        if (text.Length > 0)
            Im.Text(text);
    }
}
