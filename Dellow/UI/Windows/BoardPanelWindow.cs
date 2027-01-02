using Dalamud.Interface.Windowing;
using Dellow.Services.BoardGames;

namespace Dellow.UI.Windows;

/// <summary> What the panel next to the board hints says. </summary>
/// <param name="Title"> The move that it is about, or whose turn it is. </param>
/// <param name="Note"> What else there is to know, or empty. </param>
/// <param name="Explanation"> Null while there is nothing to explain. </param>
/// <param name="LastMove"> What the other side has just done, or null. </param>
/// <param name="Arrows"> What is drawn on the board now, so that the sentences can have the same colors. </param>
internal sealed record BoardPanel(string Title, string Note, ChessExplanation? Explanation, ChessExplanation? LastMove, IReadOnlyList<CoachArrows.Arrow> Arrows)
{
    /// <summary> Who made the last move. </summary>
    public string Other { get; init; } = "They";
}

/// <summary> Says in whole sentences why a move in chess is good, and what comes next. Is there together with the board hints. </summary>
public sealed class BoardPanelWindow : DellowWindow
{
    private const float Width = 300f;

    private readonly Dellow _dellow;
    private readonly BoardHintWindow _hints;
    private bool _wasShown;

    internal BoardPanelWindow(Dellow dellow, BoardHintWindow hints)
        : base("Why this move###DellowBoardPanel", ImGuiWindowFlags.NoFocusOnAppearing)
    {
        _dellow = dellow;
        _hints = hints;
        Size = new Vector2(Width, 440);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(200, 120),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        // It comes and goes with the game, and Escape is for the other windows.
        DisableWindowSounds = true;
        RespectCloseHotkey = false;
    }

    public override void PreOpenCheck()
    {
        // The cross in the corner means the same as the option.
        if (_wasShown && !IsOpen)
        {
            _dellow.Configuration.BoardHintsPanel = false;
            _dellow.Configuration.Save();
        }

        _wasShown = IsOpen = _hints.HasPanel;
    }

    public override void PreDraw()
    {
        base.PreDraw();
        if (_hints.Corners is not var (left, right))
            return;

        // Next to the hints at first, on the side with room for it.
        var width = Width * ImGuiHelpers.GlobalScale;
        var screen = ImGui.GetMainViewport();
        var x = right.X + width <= screen.Pos.X + screen.Size.X ? right.X : Math.Max(screen.Pos.X, left.X - width);
        ImGui.SetNextWindowPos(new Vector2(x, left.Y), ImGuiCond.FirstUseEver);
    }

    public override void Draw()
    {
        var panel = _hints.DescribePanel();
        ImGui.PushTextWrapPos(0f);
        DellowTheme.DrawTitle(panel.Title);
        if (panel.Note.Length > 0)
            AlbumUi.DrawMessage(panel.Note);
        if (panel.Explanation is { } explanation)
        {
            DrawPart("Why it's good", explanation.Why, panel.Arrows);
            DrawPart("What it's trying to do", explanation.What, panel.Arrows);
        }

        if (panel.LastMove is { } last)
        {
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            DellowTheme.DrawTitle($"{panel.Other} played {last.Move}");
            DrawPart("What it does", last.Why, panel.Arrows);
            DrawPart("What it's trying to do", last.What, panel.Arrows);
        }

        ImGui.PopTextWrapPos();
    }

    private static void DrawPart(string title, IReadOnlyList<MoveReason> reasons, IReadOnlyList<CoachArrows.Arrow> arrows)
    {
        if (reasons.Count == 0)
            return;

        ImGui.Spacing();
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.Accent))
            ImGui.TextUnformatted(title);
        foreach (var reason in reasons)
            DrawReason(reason.Text, arrows);
    }

    /// <summary> A sentence. If its arrow is on the board, a square has the color of it. </summary>
    private static void DrawReason(string text, IReadOnlyList<CoachArrows.Arrow> arrows)
    {
        var size = ImGui.GetTextLineHeight();
        foreach (var arrow in arrows)
            if (arrow.Text == text)
            {
                var corner = ImGui.GetCursorScreenPos();
                ImGui.Dummy(new Vector2(size * 0.7f, size));
                ImGui.GetWindowDrawList().AddRectFilled(corner + new Vector2(0f, size * 0.15f), corner + new Vector2(size * 0.7f, size * 0.85f),
                    ImGui.GetColorU32(CoachArrows.GetColor(arrow.Mark.Kind)), size * 0.2f);
                ImGui.SameLine();
                break;
            }

        ImGui.TextUnformatted(text);
    }
}
