using Dellow.Services.BoardGames;

namespace Dellow.UI;

/// <summary> Shows a hint on the board of the plugin Slappy and Grabby. Clicks go through it. </summary>
internal static class BoardHintOverlay
{
    private const ImGuiWindowFlags Flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs
                                           | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav
                                           | ImGuiWindowFlags.NoDocking;

    private static readonly Vector4 Edge = new(0f, 0f, 0f, 0.6f);

    /// <summary> Whether the plugin draws its board now. It hides it in cutscenes, for example. </summary>
    public static bool IsBoardShown
    {
        get
        {
            var window = ImGuiP.FindWindowByName(SlappyBoardPlace.WindowName);
            return !window.IsNull && (window.Active || window.WasActive);
        }
    }

    /// <param name="isWhole"> Whether to show where the piece goes, and not only which one it is. </param>
    /// <param name="arrows"> What a coach would draw with it, or null to only mark the move. </param>
    /// <param name="color"> For the marks without a coach. </param>
    public static void Draw(SlappyBoardPlace place, BoardHint hint, bool isWhole, IReadOnlyList<CoachArrows.Arrow>? arrows, Vector4 color)
    {
        if (!place.IsFlat)
        {
            // Everything of the plugin is in front of its table, and windows are, too.
            DrawMove(ImGui.GetBackgroundDrawList(), place, hint, isWhole, arrows, color, 3f * ImGuiHelpers.GlobalScale);
            return;
        }

        var (first, last) = (Flatten(place.At(Vector2.Zero)), Flatten(place.At(new Vector2(8f))));
        var corner = Vector2.Min(first, last);
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(corner);
        ImGui.SetNextWindowSize(Vector2.Max(first, last) - corner);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero).Push(ImGuiStyleVar.WindowBorderSize, 0f)
            .Push(ImGuiStyleVar.WindowMinSize, Vector2.One);
        if (ImGui.Begin("##DellowBoardHint", Flags))
            DrawMove(ImGui.GetWindowDrawList(), place, hint, isWhole, arrows, color, Math.Max(2f, place.File.Length() * 0.07f));
        ImGui.End();
    }

    private static void DrawMove(ImDrawListPtr draw, SlappyBoardPlace place, BoardHint hint, bool isWhole,
        IReadOnlyList<CoachArrows.Arrow>? arrows, Vector4 color, float thickness)
    {
        if (isWhole && arrows != null)
        {
            CoachArrows.Draw(draw, hint, arrows, point => ToScreen(place, point));
            PromotionLabel.Draw(draw, hint, color, point => ToScreen(place, point));
            return;
        }

        DrawSquare(draw, place, hint.From, color, thickness);
        if (!isWhole)
            return;

        // A piece in checkers can jump several times.
        var from = hint.From;
        foreach (var to in hint.Path)
        {
            DrawSquare(draw, place, to, color, thickness);
            DrawArrow(draw, place, CenterOf(from), CenterOf(to), color, thickness);
            from = to;
        }

        PromotionLabel.Draw(draw, hint, color, point => ToScreen(place, point));
    }

    private static void DrawSquare(ImDrawListPtr draw, SlappyBoardPlace place, int square, Vector4 color, float thickness)
    {
        const float inset = 0.05f;
        var corner = new Vector2(square & 7, square >> 3);
        if (ToScreen(place, corner + new Vector2(inset)) is not { } a || ToScreen(place, corner + new Vector2(1f - inset, inset)) is not { } b
            || ToScreen(place, corner + new Vector2(1f - inset)) is not { } c || ToScreen(place, corner + new Vector2(inset, 1f - inset)) is not { } d)
            return;

        draw.AddQuad(a, b, c, d, ImGui.GetColorU32(Edge), thickness * 1.7f);
        draw.AddQuad(a, b, c, d, ImGui.GetColorU32(color), thickness);
    }

    private static void DrawArrow(ImDrawListPtr draw, SlappyBoardPlace place, Vector2 from, Vector2 to, Vector4 color, float thickness)
    {
        var way = Vector2.Normalize(to - from);
        var side = new Vector2(-way.Y, way.X) * 0.2f;
        var neck = to - way * 0.36f;
        if (ToScreen(place, from + way * 0.2f) is not { } start || ToScreen(place, neck) is not { } end || ToScreen(place, to) is not { } tip
            || ToScreen(place, neck + side) is not { } left || ToScreen(place, neck - side) is not { } right)
            return;

        var (edge, fill) = (ImGui.GetColorU32(Edge), ImGui.GetColorU32(color));
        draw.AddLine(start, end, edge, thickness * 1.7f);
        draw.AddTriangle(tip, left, right, edge, thickness * 0.7f);
        draw.AddLine(start, end, fill, thickness);
        draw.AddTriangleFilled(tip, left, right, fill);
    }

    private static Vector2 CenterOf(int square)
        => new((square & 7) + 0.5f, (square >> 3) + 0.5f);

    private static Vector2? ToScreen(SlappyBoardPlace place, Vector2 point)
    {
        var at = place.At(point);
        if (place.IsFlat)
            return Flatten(at);
        return Svc.GameGui.WorldToScreen(at, out var screen) ? screen : null;
    }

    private static Vector2 Flatten(Vector3 point)
        => new(point.X, point.Y);
}
