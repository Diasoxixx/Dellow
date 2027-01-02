using Dellow.Services.BoardGames;

namespace Dellow.UI;

/// <summary> Says on the board what to choose when a pawn in chess reaches the other side. </summary>
internal static class PromotionLabel
{
    private static readonly Vector4 Background = new(0.08f, 0.07f, 0.09f, 0.9f);

    /// <param name="toScreen"> Where a point is, counted in squares from the corner of a1. Null if it cannot be seen. </param>
    public static void Draw(ImDrawListPtr draw, BoardHint hint, Vector4 color, Func<Vector2, Vector2?> toScreen)
    {
        if (hint.Promotion == 0)
            return;

        var corner = new Vector2(hint.Path[^1] & 7, hint.Path[^1] >> 3);
        if (toScreen(corner + new Vector2(0.5f)) is not { } center || toScreen(corner + new Vector2(0f, 0.5f)) is not { } left
            || toScreen(corner + new Vector2(1f, 0.5f)) is not { } right)
            return;

        var name = BoardHint.GetChessName(hint.Promotion);
        var text = $"{char.ToUpperInvariant(name[0])}{name[1..]}";
        var square = Vector2.Distance(left, right);
        var usual = ImGui.CalcTextSize(text);
        // It stays within its square as long as it can be read then.
        var scale = Math.Clamp(square * 0.84f / usual.X, 0.75f, 1.5f);
        var size = usual * scale;
        // Below the tip of the arrow.
        var place = center + new Vector2(-size.X / 2f, square * 0.12f);
        var margin = new Vector2(square * 0.05f, 1f);
        draw.AddRectFilled(place - margin, place + size + margin, ImGui.GetColorU32(Background), size.Y * 0.25f);
        draw.AddRect(place - margin, place + size + margin, ImGui.GetColorU32(color with { W = 1f }), size.Y * 0.25f);
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize() * scale, place, ImGui.GetColorU32(Vector4.One), text);
    }
}
