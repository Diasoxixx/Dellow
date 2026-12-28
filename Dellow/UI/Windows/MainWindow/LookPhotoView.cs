using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows the photo of a look. If there are more from around it, someone can go through them. </summary>
internal sealed class LookPhotoView(SnapshotPreviewCache cache)
{
    // New photos can come at any time.
    private const long FoldersLifetimeMs = 1_000;
    private const float ArrowWidth = 34f;
    private const float DragPerPhoto = 32f;
    // Once around takes the same time for any number of photos.
    private const long TurnMs = 6_000;

    private string? _look;
    private string[] _folders = [];
    private long _foldersReadAt;
    // Not read while drawing, because the disk can be asleep.
    private Task<string[]>? _foldersToCome;
    private int _index;
    // Stays until the next one is loaded.
    private int _loadedIndex;
    private float _dragged;
    private bool _wasDragged;
    private long _turnedAt;

    /// <summary> Whether it goes around the look by itself. </summary>
    public bool IsTurning { get; set; }

    /// <summary> The folders of the photos, starting with the one of the look itself. </summary>
    public IReadOnlyList<string> Folders
        => _folders;

    /// <summary> The folder of the photo that is shown. </summary>
    public string? Current
        => _index < _folders.Length ? _folders[_index] : null;

    /// <param name="tooltip"> What a click does, or nothing. </param>
    /// <returns> Whether someone clicked on the photo itself. </returns>
    public bool Draw(string look, Vector2 size, string emptyText, string tooltip = "")
    {
        if (_look != look)
            (_look, _index, _loadedIndex, _foldersReadAt, _folders, _foldersToCome) = (look, 0, 0, 0, [look], null);
        var now = Environment.TickCount64;
        if (_foldersToCome == null && (_foldersReadAt == 0 || now - _foldersReadAt > FoldersLifetimeMs))
            (_foldersToCome, _foldersReadAt) = (Task.Run(() => (string[])[look, .. LookSidePhotos.Find(look)]), now);
        if (_foldersToCome is { IsCompleted: true } folders)
        {
            _foldersToCome = null;
            if (folders.IsCompletedSuccessfully)
                _folders = folders.Result;
        }

        var count = _folders.Length;
        if (_index >= count)
            _index = 0;

        var topLeft = ImGui.GetCursorScreenPos();
        var isClicked = ImGui.InvisibleButton("##LookPhoto", size);
        var isHovered = ImGui.IsItemHovered();
        var place = ImGui.GetIO().MousePos.X - topLeft.X;
        var arrow = MathF.Min(ArrowWidth * ImGuiHelpers.GlobalScale, size.X / 4f);
        var direction = count < 2 || !isHovered ? 0 : place < arrow ? -1 : place > size.X - arrow ? 1 : 0;
        if (count > 1)
        {
            // Otherwise, the page would scroll as well.
            ImGuiP.SetItemUsingMouseWheel();
            if (HandleDragging())
                isClicked = false;
            if (isHovered && ImGui.GetIO().MouseWheel is var wheel and not 0f)
                Go(wheel > 0f ? -1 : 1);
            if (isClicked && direction != 0)
            {
                Go(direction);
                isClicked = false;
            }
        }

        if (isHovered && !ImGui.IsItemActive())
        {
            var text = direction != 0 ? string.Empty : count > 1 ? $"Scroll or drag to go around the look.{(tooltip.Length > 0 ? $"\n{tooltip}" : string.Empty)}" : tooltip;
            if (text.Length > 0)
                Im.Tooltip.OnHover(text);
        }

        // Not while someone turns it themselves.
        if (!IsTurning || count < 2 || ImGui.IsItemActive())
        {
            _turnedAt = now;
        }
        else if (now - _turnedAt >= TurnMs / count)
        {
            _turnedAt = now;
            Go(1);
        }

        AlbumUi.DrawPicture(GetPicture(size), topLeft, size, emptyText, true);
        if (count > 1)
            DrawControls(topLeft, size, arrow, count, isHovered, direction);
        return isClicked;
    }

    private bool HandleDragging()
    {
        if (ImGui.IsItemActivated())
            (_dragged, _wasDragged) = (0f, false);
        if (ImGui.IsItemActive())
        {
            _dragged += ImGui.GetIO().MouseDelta.X;
            var step = DragPerPhoto * ImGuiHelpers.GlobalScale;
            var steps = (int)(_dragged / step);
            if (steps != 0)
            {
                _dragged -= steps * step;
                _wasDragged = true;
                // The look turns with the mouse.
                Go(-steps);
            }
        }

        return _wasDragged;
    }

    private void Go(int steps)
        => _index = ((_index + steps) % _folders.Length + _folders.Length) % _folders.Length;

    private IDalamudTextureWrap? GetPicture(Vector2 size)
    {
        // All of them are there before someone goes to them.
        if (_folders.Length > 1)
            foreach (var folder in _folders)
                cache.Get(folder);

        var picture = cache.GetFor(_folders[_index], size, true);
        if (picture != null)
            _loadedIndex = _index;
        else if (_loadedIndex < _folders.Length)
            picture = cache.GetFor(_folders[_loadedIndex], size, true);
        return picture;
    }

    private void DrawControls(Vector2 topLeft, Vector2 size, float arrow, int count, bool isHovered, int direction)
    {
        var drawList = ImGui.GetWindowDrawList();
        var back = ImGui.GetColorU32(DellowTheme.Background with { W = 0.6f });
        var text = $"{_index + 1} / {count}";
        var textSize = ImGui.CalcTextSize(text);
        var padding = new Vector2(8f, 3f) * ImGuiHelpers.GlobalScale;
        var corner = topLeft + new Vector2((size.X - textSize.X) / 2f, size.Y - textSize.Y - padding.Y * 3f);
        drawList.AddRectFilled(corner - padding, corner + textSize + padding, back, textSize.Y);
        drawList.AddText(corner, ImGui.GetColorU32(ImGuiCol.Text), text);
        if (!isHovered)
            return;

        foreach (var side in new[] { -1, 1 })
        {
            var center = topLeft + new Vector2(side < 0 ? arrow / 2f : size.X - arrow / 2f, size.Y / 2f);
            drawList.AddCircleFilled(center, arrow * 0.42f, back);
            var half = arrow * 0.13f;
            var color = ImGui.GetColorU32(side == direction ? DellowTheme.Accent : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
            var thickness = 2f * ImGuiHelpers.GlobalScale;
            drawList.AddLine(center + new Vector2(-side * half, -half * 2f), center + new Vector2(side * half, 0f), color, thickness);
            drawList.AddLine(center + new Vector2(side * half, 0f), center + new Vector2(-side * half, half * 2f), color, thickness);
        }
    }
}
