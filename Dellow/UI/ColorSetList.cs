using Dellow.Services.LookTools;

namespace Dellow.UI;

/// <summary> The list of color sets that the user keeps. </summary>
internal sealed class ColorSetList(Configuration configuration)
{
    public const float Width = 320f;
    private const int MaximumSwatches = 6;
    private const int MaximumRows = 9;

    // A name was changed, but not stored yet. Typing should not write the file for every letter.
    private bool _isRenamed;
    private bool _isMenuOpen;

    /// <summary> Has to be called in every frame, also when the list is closed, so that no new name is lost. </summary>
    public void Update()
    {
        if (_isRenamed && !_isMenuOpen)
        {
            _isRenamed = false;
            configuration.Save();
        }

        _isMenuOpen = false;
    }

    /// <summary> Returns the set that was clicked, or null. </summary>
    /// <param name="problem"> Why none can be used now. </param>
    public ColorSet? Draw(IReadOnlyList<GameDye> dyes, ColorSet? selected = null, string? problem = null)
    {
        var sets = configuration.ColorSets;
        var width = Width * ImGuiHelpers.GlobalScale;
        var rowHeight = ImGui.GetFrameHeight();
        var height = (rowHeight + ImGui.GetStyle().ItemSpacing.Y) * Math.Min(sets.Count, MaximumRows);
        using var list = ImRaii.Child("##ColorSets", new Vector2(width, height), false);
        if (!list)
            return null;

        ColorSet? clicked = null;
        ColorSet? removed = null;
        foreach (var (index, set) in sets.Index())
        {
            using var id = ImRaii.PushId(index);
            if (DrawRow(set, dyes, set == selected, rowHeight) && problem == null)
                clicked = set;
            Im.Tooltip.OnHover(problem ?? $"{set.ShownName}\n{Describe(set, dyes)}\n\nRight-click to rename or remove it.");
            if (DrawMenu(set))
                removed = set;
        }

        if (removed != null)
        {
            sets.Remove(removed);
            configuration.Save();
        }

        return clicked;
    }

    private static bool DrawRow(ColorSet set, IReadOnlyList<GameDye> dyes, bool isSelected, float height)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorScreenPos();
        var isClicked = ImGui.Selectable("##Set", isSelected, ImGuiSelectableFlags.DontClosePopups, new Vector2(width, height));
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var size = height - 6f * scale;
        var colors = set.Colors.Select(dye => dyes.FirstOrDefault(item => item.Id == dye)).OfType<GameDye>().Take(MaximumSwatches).ToArray();
        var x = start.X + width - (size + 3f * scale) * colors.Length;
        var textWidth = x - start.X - 10f * scale;
        foreach (var dye in colors)
        {
            var topLeft = new Vector2(x, start.Y + 3f * scale);
            drawList.AddRectFilled(topLeft, topLeft + new Vector2(size), ImGui.GetColorU32(new Vector4(dye.Color, 1f)), 4f * scale);
            drawList.AddRect(topLeft, topLeft + new Vector2(size), ImGui.GetColorU32(DellowTheme.Line), 4f * scale);
            x += size + 3f * scale;
        }

        drawList.AddText(start + new Vector2(4f * scale, (height - ImGui.GetTextLineHeight()) / 2f), ImGui.GetColorU32(ImGuiCol.Text),
            AlbumUi.Shorten(set.ShownName, textWidth));
        return isClicked;
    }

    /// <returns> Whether the user does not want to keep it anymore. </returns>
    private bool DrawMenu(ColorSet set)
    {
        using var menu = ImRaii.ContextPopupItem("##Menu");
        if (!menu)
            return false;

        _isMenuOpen = true;
        var name = set.Name;
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        if (ImGui.InputTextWithHint("##Name", ColorSet.DefaultName, ref name, 100))
        {
            set.Name = name;
            _isRenamed = true;
        }

        return ImGui.MenuItem("Do not keep it anymore");
    }

    private static string Describe(ColorSet set, IReadOnlyList<GameDye> dyes)
        => string.Join(", ", set.Colors.Select(dye => dyes.FirstOrDefault(item => item.Id == dye)?.Name ?? $"Dye {dye}"));
}
