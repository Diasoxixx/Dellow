using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services;
using Luna;

namespace Dellow.UI;

public static class UiHelpers
{
    public static float GetLabeledIconButtonHeight(float extraPadding = 0f)
    {
        // Labeled-button height: content + frame pad + 8px bulk.
        var iconHeight = FontAwesomeIcon.BoxOpen.CalculateSize().Y;
        var textHeight = Im.Font.CalculateSize("Ag").Y;
        var contentHeight = Math.Max(iconHeight, textHeight);
        return contentHeight
               + ImGui.GetStyle().FramePadding.Y * 2
               + 8f * ImGuiHelpers.GlobalScale
               + extraPadding;
    }

    public static bool DrawStretchedIconButtonWithText(
        FontAwesomeIcon icon,
        string text,
        string tooltip,
        bool disabled = false,
        float? fixedWidth = null,
        float? fixedHeight = null
    )
    {
        var buttonWidth = fixedWidth ?? ImGui.GetContentRegionAvail().X;
        var buttonHeight = fixedHeight ?? GetLabeledIconButtonHeight();
        var config = new ImEx.ButtonConfiguration
        {
            Size = new Vector2(buttonWidth, buttonHeight),
            Disabled = disabled,
        };

        return ImEx.Icon.LabeledButton(icon.Icon(), text, tooltip, in config);
    }

    private static (string Id, int Frame) _lastRename;

    public static void DrawInlineRename(string id, ref string text, Action onCommit, Action onCancel)
    {
        var iconButtonSize = ImGui.GetFrameHeight();
        var buttonsWidth = iconButtonSize * 2 + ImGui.GetStyle().ItemSpacing.X;
        var inputWidth = ImGui.GetContentRegionAvail().X - buttonsWidth - ImGui.GetStyle().ItemSpacing.X;

        // Ready to type as soon as it opens.
        var frame = ImGui.GetFrameCount();
        if (_lastRename.Id != id || _lastRename.Frame < frame - 1)
            ImGui.SetKeyboardFocusHere();
        _lastRename = (id, frame);
        ImGui.SetNextItemWidth(inputWidth);
        using (var color = ImRaii.PushColor(ImGuiCol.Border, new Vector4(1, 1, 0, 0.5f)))
        {
            if (Im.Input.Text(
                    "##" + id,
                    ref text,
                    flags: InputTextFlags.EnterReturnsTrue | InputTextFlags.AutoSelectAll
                ))
                onCommit();
        }

        ImGui.SameLine();
        if (IconButton(FontAwesomeIcon.Check, "Confirm")) onCommit();

        ImGui.SameLine();
        if (IconButton(FontAwesomeIcon.Times, "Cancel")) onCancel();
    }

    public static bool ButtonEx(string label, string tooltip, Vector2 size, bool disabled = false)
    {
        using var _ = ImRaii.Disabled(disabled);
        var ret = Im.Button(label, size);
        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, tooltip);
        return ret && !disabled;
    }

    /// <summary>
    /// Square icon button that stays inside its frame (uses ImEx padding so FA glyphs don't overflow).
    /// </summary>
    public static bool IconButton(FontAwesomeIcon icon, string tooltip = "", Vector2 size = default,
        bool disabled = false)
    {
        var frame = ImGui.GetFrameHeight();
        var actualSize = size == default ? new Vector2(frame, frame) : size;
        var config = new ImEx.ButtonConfiguration
        {
            Size = actualSize,
            Disabled = disabled,
        };

        return ImEx.Icon.Button(icon.Icon(), tooltip, in config);
    }

    public static (TMode Mode, FontAwesomeIcon Icon, string Label) GetActiveSortMode<TMode>(
        (TMode Mode, FontAwesomeIcon Icon, string Label)[] modes, TMode current)
        where TMode : struct, Enum
    {
        var active = Array.Find(modes, m => EqualityComparer<TMode>.Default.Equals(m.Mode, current));
        return active.Label == null ? modes[0] : active;
    }

    public static bool DrawSortButton<TMode>(string popupId, string tooltipTitle,
        (TMode Mode, FontAwesomeIcon Icon, string Label)[] modes, TMode current, out TMode newMode)
        where TMode : struct, Enum
    {
        var active = GetActiveSortMode(modes, current);
        if (IconButton(active.Icon, $"{tooltipTitle}\nCurrent: {active.Label}"))
            ImGui.OpenPopup(popupId);

        return DrawSortPopup(popupId, modes, current, out newMode);
    }

    public static bool DrawSortTabButton<TMode>(string popupId, string tooltipTitle,
        (TMode Mode, FontAwesomeIcon Icon, string Label)[] modes, TMode current, out TMode newMode)
        where TMode : struct, Enum
    {
        var active = GetActiveSortMode(modes, current);
        bool clicked;
        using (AwesomeIcon.Font.Push())
        {
            clicked = Im.TabBar.Button($"{active.Icon.Icon().Span}##{popupId}", TabItemFlags.Trailing);
        }

        Im.Tooltip.OnHover($"{tooltipTitle}\nCurrent: {active.Label}");
        if (clicked)
            ImGui.OpenPopup(popupId);

        return DrawSortPopup(popupId, modes, current, out newMode);
    }

    public static bool DrawSortPopup<TMode>(string popupId,
        (TMode Mode, FontAwesomeIcon Icon, string Label)[] modes, TMode current, out TMode newMode)
        where TMode : struct, Enum
    {
        newMode = current;
        using var popup = ImRaii.Popup(popupId);
        if (!popup)
            return false;

        var changed = false;
        foreach (var (mode, icon, label) in modes)
        {
            var isCurrent = EqualityComparer<TMode>.Default.Equals(mode, current);
            ImEx.Icon.Draw(icon.Icon());
            ImGui.SameLine();
            if (ImGui.Selectable(label, isCurrent) && !isCurrent)
            {
                newMode = mode;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary> Draws an image centered in the given area, keeping its aspect ratio. </summary>
    public static void DrawImageFitted(IDalamudTextureWrap texture, Vector2 topLeft, Vector2 area)
    {
        var size = texture.Size * Math.Min(area.X / texture.Width, area.Y / texture.Height);
        var start = topLeft + (area - size) / 2f;
        ImGui.GetWindowDrawList().AddImage(texture.Handle, start, start + size);
    }

    public static void DrawImageTooltip(IDalamudTextureWrap texture, string text = "")
    {
        var maximum = 320f * ImGuiHelpers.GlobalScale;
        using var tooltip = ImRaii.Tooltip();
        ImGui.Image(texture.Handle, texture.Size * (maximum / Math.Max(texture.Width, texture.Height)));
        if (text.Length > 0)
            Im.Text(text);
    }

    /// <summary> Draws a circle that fills up with the progress, or that spins while the progress is unknown. </summary>
    public static void DrawLoadingCircle(Vector2 topLeft, float size, float? progress)
    {
        const float fullTurn = MathF.PI * 2f;
        const float spinningArc = fullTurn * 0.3f;
        const float turnsPerSecond = 0.9f;

        var thickness = Math.Max(2f, size * 0.14f);
        var radius = (size - thickness) / 2f;
        var center = topLeft + new Vector2(size / 2f);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircle(center, radius, ImGui.GetColorU32(ImGuiCol.Text, 0.2f), 32, thickness);

        var start = -MathF.PI / 2f;
        if (progress == null)
            start += (float)(ImGui.GetTime() * turnsPerSecond % 1d) * fullTurn;
        var length = progress is { } value ? value * fullTurn : spinningArc;
        if (length <= 0f)
            return;

        drawList.PathArcTo(center, radius, start, start + length, 32);
        drawList.PathStroke(ImGui.GetColorU32(ImGuiCol.CheckMark), ImDrawFlags.None, thickness);
    }

    /// <summary> Draws a loading circle with a text next to it, aligned to buttons and inputs on the same line. </summary>
    public static void DrawLoadingText(string text, float? progress = null)
    {
        var size = ImGui.GetTextLineHeight();
        DrawLoadingCircle(ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetStyle().FramePadding.Y), size, progress);
        ImGui.Dummy(new Vector2(size, ImGui.GetFrameHeight()));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Im.Text(text);
    }

    public static void DrawRunningTask(RunningTask task)
        => DrawLoadingText($"{task.Label} {task.Status}", task.Progress);

    public static void DrawStatusIcon(FontAwesomeIcon icon, Vector4 color)
    {
        using var _ = ImRaii.PushColor(ImGuiCol.Text, color);
        // DrawAligned keeps FA icons on the same baseline as adjacent text.
        ImEx.Icon.DrawAligned(icon.Icon());
    }
}
