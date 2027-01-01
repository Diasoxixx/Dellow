using Dellow.Services.BoardGames;

namespace Dellow.UI;

/// <summary> Draws a move in chess like a coach on a board: what to play, why, and what comes next. </summary>
internal static class CoachArrows
{
    private const int MostReasons = 2;
    private const float MoveWidth = 0.17f;
    private const float MarkWidth = 0.1f;

    /// <summary> For what the other player can do. </summary>
    internal static readonly Vector4 TheirColor = new(0.93f, 0.50f, 0.14f, 0.85f);
    private static readonly Vector4 MoveColor = new(0.16f, 0.66f, 0.42f, 0.9f);

    /// <summary> The kinds in the order in which they are told. </summary>
    private static readonly (MarkKind Kind, Vector4 Color, string Name)[] Kinds =
    [
        (MarkKind.Reason, new Vector4(0.98f, 0.77f, 0.18f, 0.85f), "Why"),
        (MarkKind.Danger, new Vector4(0.90f, 0.24f, 0.22f, 0.85f), "Watch out"),
        (MarkKind.Answer, TheirColor, "Their answer"),
        (MarkKind.Next, new Vector4(0.27f, 0.55f, 0.95f, 0.85f), "Then you")
    ];

    public static Vector4 GetColor(MarkKind kind)
        => Kinds.First(known => known.Kind == kind).Color with { W = 1f };

    /// <summary> An arrow, and the sentence that it stands for. </summary>
    internal readonly record struct Arrow(BoardMark Mark, string Text);

    /// <summary> The few arrows that say the most. More of them would hide the board. </summary>
    public static List<Arrow> Choose(BoardHint hint)
    {
        var all = new[] { hint.Explanation, hint.LastMove }.OfType<ChessExplanation>().SelectMany(part => part.Why.Concat(part.What))
            .SelectMany(reason => reason.Marks.Select(mark => new Arrow(mark, reason.Text)))
            .Where(arrow => arrow.Mark.From != hint.From || arrow.Mark.To != hint.Path[^1])
            .DistinctBy(arrow => (arrow.Mark.From, arrow.Mark.To)).ToList();
        return Kinds.SelectMany(kind => all.Where(arrow => arrow.Mark.Kind == kind.Kind).Take(kind.Kind == MarkKind.Reason ? MostReasons : 1)).ToList();
    }

    /// <param name="toScreen"> Where a point is, counted in squares from the corner of a1. Null if it cannot be seen. </param>
    public static void Draw(ImDrawListPtr draw, BoardHint hint, IReadOnlyList<Arrow> arrows, Func<Vector2, Vector2?> toScreen)
    {
        // What to play lies on top of everything.
        foreach (var arrow in arrows.Reverse())
            DrawArrow(draw, arrow.Mark.From, arrow.Mark.To, MarkWidth, Kinds.First(kind => kind.Kind == arrow.Mark.Kind).Color, toScreen);
        DrawArrow(draw, hint.From, hint.Path[^1], MoveWidth, MoveColor, toScreen);
    }

    /// <summary> Says what the colors mean. The whole sentence is there when the mouse is on one. </summary>
    public static void DrawLegend(BoardHint hint, IReadOnlyList<Arrow> arrows)
    {
        DrawEntry("Your move", MoveColor, hint.Title, true);
        foreach (var (kind, color, name) in Kinds)
            if (arrows.Where(arrow => arrow.Mark.Kind == kind).Select(arrow => arrow.Text).Distinct().ToArray() is { Length: > 0 } texts)
                DrawEntry(name, color, string.Join('\n', texts), false);
    }

    private static void DrawEntry(string name, Vector4 color, string tooltip, bool isFirst)
    {
        var size = ImGui.GetTextLineHeight();
        var spacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var width = size + spacing + ImGui.CalcTextSize(name).X;
        if (!isFirst)
        {
            ImGui.SameLine(0f, spacing * 2f);
            if (ImGui.GetContentRegionAvail().X < width)
                ImGui.NewLine();
        }

        var corner = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, size));
        Im.Tooltip.OnHover(tooltip);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(corner + new Vector2(size * 0.15f), corner + new Vector2(size * 0.85f), ImGui.GetColorU32(color with { W = 1f }), size * 0.2f);
        draw.AddText(corner + new Vector2(size + spacing, 0f), ImGui.GetColorU32(ImGuiCol.Text), name);
    }

    private static void DrawArrow(ImDrawListPtr draw, int from, int to, float width, Vector4 color, Func<Vector2, Vector2?> toScreen)
    {
        if (from == to)
            return;

        var (start, tip) = (CenterOf(from), CenterOf(to));
        var way = Vector2.Normalize(tip - start);
        var side = new Vector2(-way.Y, way.X) * width / 2f;
        var neck = tip - way * width * 2.4f;
        // Everything is placed on the board first, so that it also lies flat on the table.
        if (toScreen(start + side) is not { } a || toScreen(neck + side) is not { } b || toScreen(neck - side) is not { } c || toScreen(start - side) is not { } d
            || toScreen(tip) is not { } end || toScreen(neck + side * 2.6f) is not { } left || toScreen(neck - side * 2.6f) is not { } right)
            return;

        var fill = ImGui.GetColorU32(color);
        draw.AddQuadFilled(a, b, c, d, fill);
        draw.AddTriangleFilled(left, end, right, fill);
        // A thin edge, so that it can be seen on squares of a similar color.
        ReadOnlySpan<Vector2> outline = [a, b, left, end, right, c, d];
        var edge = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.45f));
        for (var index = 0; index < outline.Length; index++)
            draw.AddLine(outline[index], outline[(index + 1) % outline.Length], edge, ImGuiHelpers.GlobalScale);
    }

    private static Vector2 CenterOf(int square)
        => new((square & 7) + 0.5f, (square >> 3) + 0.5f);
}
