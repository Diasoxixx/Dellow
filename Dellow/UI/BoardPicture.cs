using Dellow.Services.BoardGames;

namespace Dellow.UI;

/// <summary> A small board with its pieces, and moves marked on it. </summary>
internal static class BoardPicture
{
    private static readonly Vector4 LightSquare = new(0.80f, 0.74f, 0.66f, 1f);
    private static readonly Vector4 DarkSquare = new(0.47f, 0.38f, 0.34f, 1f);
    private static readonly Vector4 WhitePiece = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 BlackPiece = new(0.08f, 0.07f, 0.09f, 1f);

    /// <param name="IsWhole"> Whether to show where the piece goes, and not only which one it is. </param>
    public readonly record struct Mark(BoardHint Hint, Vector4 Color, bool IsWhole = true);

    /// <summary> Draws the board as the user sees it, with the own pieces at the bottom. In a small area, there is no board. </summary>
    /// <param name="marks"> The later ones lie on top. </param>
    /// <param name="drawMore"> Draws on top of it. Is told where a point is, counted in squares from the corner of a1. </param>
    public static void Draw(IBoardPosition position, int ownSide, Vector2 area, IReadOnlyList<Mark> marks, Action<ImDrawListPtr, Func<Vector2, Vector2?>>? drawMore = null)
    {
        var square = MathF.Floor(Math.Min(area.X, area.Y) / 8f);
        if (square < 12f * ImGuiHelpers.GlobalScale)
            return;

        var start = ImGui.GetCursorScreenPos();
        start.X += MathF.Floor((area.X - square * 8f) / 2f);
        var draw = ImGui.GetWindowDrawList();
        var white = ImGui.GetColorU32(WhitePiece);
        var black = ImGui.GetColorU32(BlackPiece);
        var thickness = Math.Max(2f, square * 0.08f);

        for (var index = 0; index < 64; index++)
        {
            var corner = GetCorner(index);
            var isLight = ((index & 7) + (index >> 3)) % 2 == 1;
            draw.AddRectFilled(corner, corner + new Vector2(square), ImGui.GetColorU32(isLight ? LightSquare : DarkSquare));
        }

        if (position is CheckersPosition)
            DrawMen(draw, position, GetCorner, square, white, black);
        else
            DrawPieces(draw, position, GetCorner, square, white, black);

        foreach (var (hint, color, isWhole) in marks)
        {
            var ink = ImGui.GetColorU32(color);
            var half = new Vector2(square / 2f);
            var from = GetCorner(hint.From);
            draw.AddRect(from, from + new Vector2(square), ink, 0f, ImDrawFlags.None, thickness);
            // A piece in checkers can jump several times.
            foreach (var step in isWhole ? hint.Path : [])
            {
                var to = GetCorner(step);
                draw.AddRect(to, to + new Vector2(square), ink, 0f, ImDrawFlags.None, thickness);
                DrawArrow(draw, from + half, to + half, square, thickness, ink);
                from = to;
            }
        }

        drawMore?.Invoke(draw, ToScreen);
        foreach (var (hint, color, isWhole) in marks)
            if (isWhole)
                PromotionLabel.Draw(draw, hint, color, ToScreen);
        ImGui.Dummy(new Vector2(area.X, square * 8f));
        return;

        Vector2? ToScreen(Vector2 point)
            => start + (ownSide > 0 ? point with { Y = 8f - point.Y } : point with { X = 8f - point.X }) * square;

        Vector2 GetCorner(int index)
        {
            var (file, row) = (index & 7, index >> 3);
            return start + (ownSide > 0 ? new Vector2(file, 7 - row) : new Vector2(7 - file, row)) * square;
        }
    }

    private static FontAwesomeIcon GetPieceIcon(int piece)
        => Math.Abs(piece) switch
        {
            ChessPosition.Pawn => FontAwesomeIcon.ChessPawn,
            ChessPosition.Knight => FontAwesomeIcon.ChessKnight,
            ChessPosition.Bishop => FontAwesomeIcon.ChessBishop,
            ChessPosition.Rook => FontAwesomeIcon.ChessRook,
            ChessPosition.Queen => FontAwesomeIcon.ChessQueen,
            _ => FontAwesomeIcon.ChessKing
        };

    private static void DrawPieces(ImDrawListPtr draw, IBoardPosition position, Func<int, Vector2> getCorner, float square, uint white, uint black)
    {
        using var _ = ImRaii.PushFont(UiBuilder.IconFont);
        var font = ImGui.GetFont();
        var fontSize = square * 0.62f;
        // A thin edge, so that white pieces can also be seen on light squares.
        var edge = Math.Max(1f, square * 0.03f);
        for (var index = 0; index < 64; index++)
        {
            var piece = position[index];
            if (piece == 0)
                continue;

            var icon = GetPieceIcon(piece).ToIconString();
            var size = ImGui.CalcTextSize(icon) * (fontSize / ImGui.GetFontSize());
            var place = getCorner(index) + (new Vector2(square) - size) / 2f;
            foreach (var offset in (ReadOnlySpan<Vector2>)[new(edge, 0f), new(-edge, 0f), new(0f, edge), new(0f, -edge)])
                draw.AddText(font, fontSize, place + offset, piece > 0 ? black : white, icon);
            draw.AddText(font, fontSize, place, piece > 0 ? white : black, icon);
        }
    }

    /// <summary> The round pieces of checkers. A king has a crown. </summary>
    private static void DrawMen(ImDrawListPtr draw, IBoardPosition position, Func<int, Vector2> getCorner, float square, uint white, uint black)
    {
        using var _ = ImRaii.PushFont(UiBuilder.IconFont);
        var font = ImGui.GetFont();
        var fontSize = square * 0.36f;
        var crown = FontAwesomeIcon.Crown.ToIconString();
        var size = ImGui.CalcTextSize(crown) * (fontSize / ImGui.GetFontSize());
        for (var index = 0; index < 64; index++)
        {
            var piece = position[index];
            if (piece == 0)
                continue;

            var (color, edge) = piece > 0 ? (white, black) : (black, white);
            var center = getCorner(index) + new Vector2(square / 2f);
            draw.AddCircleFilled(center, square * 0.38f, color);
            draw.AddCircle(center, square * 0.38f, edge, 0, Math.Max(1f, square * 0.03f));
            if (Math.Abs(piece) == CheckersPosition.King)
                draw.AddText(font, fontSize, center - size / 2f, edge, crown);
        }
    }

    private static void DrawArrow(ImDrawListPtr draw, Vector2 from, Vector2 to, float square, float thickness, uint color)
    {
        var way = Vector2.Normalize(to - from);
        var side = new Vector2(-way.Y, way.X) * square * 0.18f;
        var neck = to - way * square * 0.3f;
        draw.AddLine(from, neck, color, thickness);
        draw.AddTriangleFilled(to, neck + side, neck - side, color);
    }
}
