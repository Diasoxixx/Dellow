using Dalamud.Interface.Textures.TextureWraps;
using Luna;

namespace Dellow.UI;

internal enum AlbumButton
{
    Normal,
    Primary,
    Plain
}

/// <summary> The buttons, photos and pages that the album is made of. </summary>
internal static class AlbumUi
{
    private const float PhotoPadding = 7f;
    private const float PhotoArrowSize = 26f;
    private const float PhotoRounding = 4f;
    private static readonly Vector2 PagePadding = new(16f, 14f);

    /// <param name="label"> The text, and after "##" what makes the button unique. </param>
    /// <param name="size"> As wide as the text and as high as other controls where it is 0. </param>
    public static bool Button(string label, FontAwesomeIcon? icon, string tooltip = "", Vector2 size = default,
        AlbumButton kind = AlbumButton.Normal, bool disabled = false)
    {
        var text = label.Split("##")[0];
        if (size.X <= 0f)
            size.X = GetButtonWidth(text, icon);
        if (size.Y <= 0f)
            size.Y = ImGui.GetFrameHeight();

        using var _ = ImRaii.Disabled(disabled);
        bool clicked;
        using (var colors = ImRaii.PushColor(ImGuiCol.Button, DellowTheme.Accent, kind == AlbumButton.Primary))
        {
            colors.Push(ImGuiCol.ButtonHovered, DellowTheme.AccentHovered, kind == AlbumButton.Primary);
            colors.Push(ImGuiCol.Button, Vector4.Zero, kind == AlbumButton.Plain);
            using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, size.Y / 2f);
            clicked = ImGui.Button($"##{label}", size);
        }

        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.AccentText, kind == AlbumButton.Primary))
            DrawLabel(text, icon, ImGui.GetItemRectMin(), size);
        if (tooltip.Length > 0)
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, tooltip);
        return clicked && !disabled;
    }

    /// <summary> A round button that only has an icon. </summary>
    public static bool IconButton(FontAwesomeIcon icon, string tooltip, AlbumButton kind = AlbumButton.Normal,
        bool disabled = false, float size = 0f)
        => Button($"##{icon}{tooltip}", icon, tooltip, new Vector2(size > 0f ? size : ImGui.GetFrameHeight()), kind, disabled);

    public static float GetButtonWidth(string text, FontAwesomeIcon? icon)
        => GetLabelWidth(text, icon) + 28f * ImGuiHelpers.GlobalScale;

    private static float GetLabelWidth(string text, FontAwesomeIcon? icon)
    {
        var width = text.Length > 0 ? ImGui.CalcTextSize(text).X : 0f;
        if (icon is { } symbol)
            width += symbol.Icon().CalculateSize().X + (text.Length > 0 ? 7f * ImGuiHelpers.GlobalScale : 0f);
        return width;
    }

    private static void DrawLabel(string text, FontAwesomeIcon? icon, Vector2 topLeft, Vector2 size)
    {
        // Without room for both, the icon still says what the button does.
        if (icon != null && GetLabelWidth(text, icon) > size.X)
            text = string.Empty;

        var drawList = ImGui.GetWindowDrawList();
        var color = ImGui.GetColorU32(ImGuiCol.Text);
        var x = topLeft.X + MathF.Max(0f, (size.X - GetLabelWidth(text, icon)) / 2f);
        ImGui.PushClipRect(topLeft, topLeft + size, true);
        if (icon is { } symbol)
        {
            var glyph = symbol.Icon();
            var iconSize = glyph.CalculateSize();
            using (AwesomeIcon.Font.Push())
                drawList.AddText(Round(new Vector2(x, topLeft.Y + (size.Y - iconSize.Y) / 2f)), color, symbol.ToIconString());
            x += iconSize.X + 7f * ImGuiHelpers.GlobalScale;
        }

        if (text.Length > 0)
            drawList.AddText(Round(new Vector2(x, topLeft.Y + (size.Y - ImGui.GetTextLineHeight()) / 2f)), color, text);
        ImGui.PopClipRect();
    }

    /// <summary> Letters between two pixels are blurry. </summary>
    private static Vector2 Round(Vector2 position)
        => new(MathF.Round(position.X), MathF.Round(position.Y));

    /// <summary> Fills an area with a picture, and cuts off what does not fit. </summary>
    public static void DrawPicture(IDalamudTextureWrap? texture, Vector2 topLeft, Vector2 size, string emptyText = "",
        bool showsAll = false)
    {
        var drawList = ImGui.GetWindowDrawList();
        var rounding = PhotoRounding * ImGuiHelpers.GlobalScale;
        if (texture == null)
        {
            drawList.AddRectFilled(topLeft, topLeft + size, ImGui.GetColorU32(DellowTheme.Control), rounding);
            using var _ = ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText);
            var lineHeight = emptyText.Length > 0 ? ImGui.GetTextLineHeight() : 0f;
            DrawLabel(string.Empty, FontAwesomeIcon.Camera, topLeft, size with { Y = size.Y - lineHeight });
            if (emptyText.Length > 0 && ImGui.CalcTextSize(emptyText).X < size.X)
                DrawLabel(emptyText, null, topLeft + new Vector2(0f, lineHeight * 1.2f), size);
            return;
        }

        if (showsAll)
        {
            drawList.AddRectFilled(topLeft, topLeft + size, ImGui.GetColorU32(DellowTheme.Background), rounding);
            var fit = texture.Size * MathF.Min(size.X / texture.Width, size.Y / texture.Height);
            topLeft += (size - fit) / 2f;
            drawList.AddImageRounded(texture.Handle, topLeft, topLeft + fit, Vector2.Zero, Vector2.One, uint.MaxValue, rounding);
            return;
        }

        var shown = size / MathF.Max(size.X / texture.Width, size.Y / texture.Height) / texture.Size;
        // Faces are closer to the top than to the bottom.
        var start = (Vector2.One - shown) * new Vector2(0.5f, 0.3f);
        drawList.AddImageRounded(texture.Handle, topLeft, topLeft + size, start, start + shown, uint.MaxValue, rounding);
    }

    /// <summary> A photo with an edge around it and its name below, like in a real album. </summary>
    public static bool Photo(string id, string name, IDalamudTextureWrap? texture, Vector2 size, bool isSelected,
        bool isFavorite = false, string note = "")
    {
        var scale = ImGuiHelpers.GlobalScale;
        var topLeft = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);
        if (!ImGui.IsItemVisible())
            return clicked;

        var drawList = ImGui.GetWindowDrawList();
        var isHovered = ImGui.IsItemHovered();
        var padding = PhotoPadding * scale;
        var lineHeight = ImGui.GetTextLineHeight();
        var labelHeight = GetPhotoLabelHeight(note.Length > 0);
        drawList.AddRectFilled(topLeft, topLeft + size,
            ImGui.GetColorU32(isHovered ? DellowTheme.Control : DellowTheme.Background), 6f * scale);
        drawList.AddRect(topLeft, topLeft + size, ImGui.GetColorU32(isSelected ? DellowTheme.Accent : DellowTheme.Line),
            6f * scale, ImDrawFlags.None, (isSelected ? 2f : 1f) * scale);
        DrawPicture(texture, topLeft + new Vector2(padding), size - new Vector2(padding * 2f, padding + labelHeight));

        var heart = isFavorite ? FontAwesomeIcon.Heart.Icon().CalculateSize().X + 5f * scale : 0f;
        var width = size.X - padding * 2f;
        var shownName = Shorten(name, width - heart);
        var nameWidth = ImGui.CalcTextSize(shownName).X;
        var position = Round(topLeft + new Vector2((size.X - nameWidth - heart) / 2f, size.Y - labelHeight + padding * 0.8f));
        drawList.AddText(position, ImGui.GetColorU32(ImGuiCol.Text), shownName);
        if (isFavorite)
            using (AwesomeIcon.Font.Push())
                drawList.AddText(Round(position + new Vector2(nameWidth + 5f * scale, 0f)), ImGui.GetColorU32(DellowTheme.Accent),
                    FontAwesomeIcon.Heart.ToIconString());
        if (note.Length > 0)
        {
            var shownNote = Shorten(note, width);
            drawList.AddText(Round(new Vector2(topLeft.X + (size.X - ImGui.CalcTextSize(shownNote).X) / 2f, position.Y + lineHeight)),
                ImGui.GetColorU32(DellowTheme.MutedText), shownNote);
        }

        if (isHovered && (shownName != name || (note.Length > 0 && Shorten(note, width) != note)))
            Im.Tooltip.OnHover(note.Length > 0 ? $"{name}\n{note}" : name);
        return clicked;
    }

    private static float GetPhotoLabelHeight(bool hasNote)
        => ImGui.GetTextLineHeight() * (hasNote ? 2f : 1f) + PhotoPadding * 1.6f * ImGuiHelpers.GlobalScale;

    /// <summary>
    /// Draws arrows and a number onto the photo that was drawn last, which stands for several ones. The arrows are a part of
    /// the photo, so a click on one of them is also a click on the photo.
    /// </summary>
    /// <returns> One while the mouse is on the arrow to the next one, minus one for the other arrow, and otherwise zero. </returns>
    public static int DrawPhotoSwitch(int index, int count, bool hasNote)
    {
        if (!ImGui.IsItemVisible())
            return 0;

        var scale = ImGuiHelpers.GlobalScale;
        var padding = new Vector2(PhotoPadding * scale);
        var topLeft = ImGui.GetItemRectMin() + padding;
        var bottomRight = ImGui.GetItemRectMax() - padding with { Y = GetPhotoLabelHeight(hasNote) };
        var isPhotoHovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();

        var text = $"{index + 1} / {count}";
        var badge = ImGui.CalcTextSize(text) + new Vector2(12f, 4f) * scale;
        var badgeStart = new Vector2(bottomRight.X - badge.X - 4f * scale, topLeft.Y + 4f * scale);
        drawList.AddRectFilled(badgeStart, badgeStart + badge, ImGui.GetColorU32(DellowTheme.Background with { W = 0.85f }), badge.Y / 2f);
        drawList.AddText(Round(badgeStart + new Vector2(6f, 2f) * scale), ImGui.GetColorU32(ImGuiCol.Text), text);

        var size = new Vector2(PhotoArrowSize * scale);
        var y = (topLeft.Y + bottomRight.Y - size.Y) / 2f;
        var hovered = 0;
        foreach (var (step, icon, x) in new[]
                 {
                     (-1, FontAwesomeIcon.ChevronLeft, topLeft.X + 4f * scale),
                     (1, FontAwesomeIcon.ChevronRight, bottomRight.X - size.X - 4f * scale)
                 })
        {
            var start = new Vector2(x, y);
            var isHovered = isPhotoHovered && ImGui.IsMouseHoveringRect(start, start + size);
            if (isHovered)
                hovered = step;
            drawList.AddCircleFilled(start + size / 2f, size.X / 2f,
                ImGui.GetColorU32(isHovered ? DellowTheme.Accent : DellowTheme.Background with { W = isPhotoHovered ? 0.85f : 0.55f }));
            using var _ = ImRaii.PushColor(ImGuiCol.Text, DellowTheme.AccentText, isHovered);
            DrawLabel(string.Empty, icon, start, size);
        }

        return hovered;
    }

    public static string Shorten(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;

        var length = text.Length;
        while (length > 0 && ImGui.CalcTextSize($"{text.AsSpan(0, length).TrimEnd()}...").X > width)
            --length;
        return $"{text.AsSpan(0, length).TrimEnd()}...";
    }

    /// <summary> Draws photos in rows, as many as fit, with buttons to turn the page if there are more. </summary>
    /// <param name="draw"> Draws one of them with the given size. </param>
    /// <param name="jumpTo"> The one whose page is turned to, or a negative number to stay. </param>
    public static void DrawPhotoPages(string id, int count, ref int page, float noteHeight, Action<int, Vector2> draw,
        int jumpTo = -1)
    {
        const float photoWidth = 128f;
        const float maximumRatio = 1.3f;
        using var _ = ImRaii.PushId(id);
        var spacing = 10f * ImGuiHelpers.GlobalScale;
        var footer = ImGui.GetFrameHeight() + spacing;
        var area = ImGui.GetContentRegionAvail() - new Vector2(0f, footer);
        if (area.X < 1f || area.Y < 1f)
            return;

        var smallest = photoWidth * ImGuiHelpers.GlobalScale;
        var columns = Math.Max(2, (int)((area.X + spacing) / (smallest + spacing)));
        var width = MathF.Floor((area.X - spacing * (columns - 1)) / columns);
        var labelHeight = ImGui.GetTextLineHeight() + 10f * ImGuiHelpers.GlobalScale + noteHeight;
        var rows = Math.Max(1, (int)((area.Y + spacing) / (width + labelHeight + spacing)));
        // Fills the page, but does not make the photos look like strips.
        var height = MathF.Floor(Math.Min((area.Y - spacing * (rows - 1)) / rows, width * maximumRatio + labelHeight));

        var pages = Math.Max(1, (count + columns * rows - 1) / (columns * rows));
        page = Math.Clamp(jumpTo < 0 ? page : jumpTo / (columns * rows), 0, pages - 1);
        var topLeft = ImGui.GetCursorPos();
        var first = page * columns * rows;
        for (var i = first; i < Math.Min(count, first + columns * rows); ++i)
        {
            var (row, column) = Math.DivRem(i - first, columns);
            ImGui.SetCursorPos(topLeft + new Vector2(column * (width + spacing), row * (height + spacing)));
            draw(i, new Vector2(width, height));
        }

        if (pages > 1 && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows) && ImGui.GetIO().MouseWheel is not 0f and var wheel)
            page = Math.Clamp(page - Math.Sign(wheel), 0, pages - 1);

        ImGui.SetCursorPos(topLeft + new Vector2(0f, area.Y + spacing));
        if (pages == 1)
        {
            ImGui.Dummy(new Vector2(area.X, ImGui.GetFrameHeight()));
            return;
        }

        if (IconButton(FontAwesomeIcon.ArrowLeft, "Previous page", disabled: page == 0))
            --page;
        var text = $"Page {page + 1} of {pages}";
        ImGui.SameLine(topLeft.X + (area.X - ImGui.CalcTextSize(text).X) / 2f);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(text);
        ImGui.SameLine(topLeft.X + area.X - ImGui.GetFrameHeight());
        if (IconButton(FontAwesomeIcon.ArrowRight, "Next page", disabled: page == pages - 1))
            ++page;
    }

    /// <summary> Draws two pages next to each other, with a line between them. </summary>
    public static void DrawBook(Vector2 size, Action left, Action right)
    {
        using var book = BeginBook(size);
        if (!book)
            return;

        var padding = PagePadding * ImGuiHelpers.GlobalScale;
        var gap = padding.X * 2f;
        var area = ImGui.GetContentRegionAvail();
        var width = MathF.Floor((area.X - gap) / 2f);
        var middle = ImGui.GetCursorScreenPos() + new Vector2(width + gap / 2f, -padding.Y);
        ImGui.GetWindowDrawList().AddLine(middle, middle + new Vector2(0f, area.Y + padding.Y * 2f),
            ImGui.GetColorU32(DellowTheme.Line), 1f * ImGuiHelpers.GlobalScale);
        DrawPage("LeftPage", new Vector2(width, area.Y), left);
        ImGui.SameLine(0f, gap);
        DrawPage("RightPage", new Vector2(area.X - width - gap, area.Y), right);
    }

    public static void DrawSinglePage(Vector2 size, Action draw, string id = "Book")
    {
        using var book = BeginBook(size, id);
        if (book)
            draw();
    }

    private static ImRaii.ChildDisposable BeginBook(Vector2 size, string id = "Book")
    {
        using var color = ImRaii.PushColor(ImGuiCol.ChildBg, DellowTheme.Panel);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, PagePadding * ImGuiHelpers.GlobalScale);
        return ImRaii.Child(id, size, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
    }

    private static void DrawPage(string id, Vector2 size, Action draw)
    {
        using var page = ImRaii.Child(id, size, false);
        if (page)
            draw();
    }

    /// <summary> A hint that goes on in the next line where the page ends. </summary>
    public static void DrawMessage(string text)
    {
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(text);
        ImGui.PopTextWrapPos();
    }
}
