using System.Threading;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.BoardGames;

namespace Dellow.UI.Windows;

/// <summary> Tells what happened in the last game of chess or checkers, and answers questions about it. </summary>
public sealed class GameSummaryWindow : DellowWindow, IDisposable
{
    /// <summary> How long the whole game is looked at, and each position of it at least and at most. </summary>
    private const double TotalSeconds = 25;
    private const double ShortestSeconds = 0.1;
    private const double LongestSeconds = 0.5;
    private const int LongestQuestion = 200;
    private const float GraphHeight = 70f;
    private static readonly Vector4 MistakeColor = new(0.90f, 0.24f, 0.22f, 1f);

    private readonly Dellow _dellow;
    private GameRecord? _game;
    private GameReview? _review;
    private CancellationTokenSource? _search;
    private volatile int _done;
    private bool _hasFailed;

    private string _question = string.Empty;
    private string _asked = string.Empty;
    private GameAnswer? _answer;
    /// <summary> The move on the small board, as its place in the review. </summary>
    private int _shown;

    internal GameSummaryWindow(Dellow dellow)
        : base("Game summary###DellowGameSummary")
    {
        _dellow = dellow;
        Size = new Vector2(420, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(300, 260),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    public void Dispose()
        => Stop();

    public override void OnOpen()
    {
        if (_game is { } game && _review == null && _search == null)
            Start(game);
    }

    public override void OnClose()
        => Stop();

    /// <summary> Keeps the game that has just ended. It is only looked at once the window is open. </summary>
    internal void Take(GameRecord game)
    {
        Stop();
        (_game, _review, _answer, _hasFailed) = (game, null, null, false);
        (_question, _asked, _shown) = (string.Empty, string.Empty, 0);
        if (IsOpen)
            Start(game);
        else if (_dellow.Configuration.BoardSummaryOpensAlone)
            IsOpen = true;
    }

    /// <summary> For the window with the hints, after a game. </summary>
    internal void DrawButton()
    {
        if (_game != null && AlbumUi.Button("What happened in the last game?", FontAwesomeIcon.Search, "Shows mistakes, better moves and the turning point, and answers questions about the game."))
            IsOpen = true;
    }

    private void Stop()
    {
        _search?.Cancel();
        _search = null;
    }

    private void Start(GameRecord game)
    {
        Stop();
        (_done, _hasFailed) = (0, false);
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        var path = _dellow.BoardHintWindow.StockfishPath;
        Task.Run(() =>
        {
            GameReview? review = null;
            try
            {
                review = Review(game, path, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not look at the game: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (_search != search)
                    return;

                (_search, _review, _hasFailed) = (null, review, review == null);
                if (review != null)
                    Ask(GameQuestions.Summary);
            });
        });
    }

    private GameReview Review(GameRecord game, string? stockfishPath, CancellationToken token)
    {
        var time = TimeSpan.FromSeconds(Math.Clamp(TotalSeconds / game.Positions.Count, ShortestSeconds, LongestSeconds));
        var memory = new SearchMemory();
        // Its own one, because the next game may have started, and needs the other one.
        UciEngine? stockfish = null;
        try
        {
            if (stockfishPath != null && game.Positions[0].Position is ChessPosition)
                TryStockfish(() => stockfish = new UciEngine(stockfishPath));
            return GameReview.Create(game, Find, done => _done = done, token);
        }
        finally
        {
            stockfish?.Dispose();
        }

        BoardHint? Find(SlappyBoard board, IReadOnlyList<IBoardPosition> earlier)
        {
            BoardHint? hint = null;
            if (stockfish != null && board.Position is ChessPosition chess)
                TryStockfish(() =>
                {
                    var found = stockfish.FindBestMove(ChessHistory.Create(earlier.OfType<ChessPosition>().ToList()), PlayStyle.Normal, time, token);
                    hint = found == null ? null : BoardHint.Describe(chess, found, earlier, board.IsOwnTurn);
                });
            return hint ?? BoardHint.Find(board, PlayStyle.Normal, earlier, time, memory, token);
        }

        void TryStockfish(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                PluginLog.Warning($"Stockfish could not look at the game, so Dellow does it: {ex}");
                stockfish?.Dispose();
                stockfish = null;
            }
        }
    }

    private void Ask(string question)
    {
        if (_review is not { } review || question.Trim().Length == 0)
            return;

        _asked = question.Trim();
        _answer = GameQuestions.Answer(review, _asked, _shown < review.Moves.Count ? review.Moves[_shown] : null);
        if (_answer.Move is { } move)
            _shown = review.Moves.TakeWhile(other => other != move).Count();
    }

    public override void Draw()
    {
        DrawOption();
        if (_game is not { } game)
        {
            AlbumUi.DrawMessage($"After a game of chess or checkers in {SlappyPlugin.Title}, you can see here what happened. Keep the board hints open while you play (/dellow chess), because they write down the moves.");
            return;
        }

        if (_review is not { } review)
        {
            if (_hasFailed)
                AlbumUi.DrawMessage("Something went wrong, so there is no summary of this game.");
            else
            {
                AlbumUi.DrawMessage("Looking at every move of your game...");
                using var _ = ImRaii.PushColor(ImGuiCol.PlotHistogram, DellowTheme.Accent);
                ImGui.ProgressBar((float)_done / game.Positions.Count, new Vector2(ImGui.GetContentRegionAvail().X, 0f), $"{_done} of {game.Positions.Count}");
            }

            return;
        }

        DellowTheme.DrawTitle(review.Result switch
        {
            GameResult.Won => "You won",
            GameResult.Lost => "They won",
            GameResult.Drawn => "Draw",
            _ => "The game ended early"
        });
        if (review.Moves.Count == 0)
        {
            AlbumUi.DrawMessage("Too little of this game was seen to say something about it.");
            return;
        }

        DrawGraph(review);
        DrawQuestions(review);
        DrawMove(review, game.OwnSide);
    }

    private void DrawOption()
    {
        var opensAlone = _dellow.Configuration.BoardSummaryOpensAlone;
        if (ImGui.Checkbox("Open after each game", ref opensAlone))
        {
            _dellow.Configuration.BoardSummaryOpensAlone = opensAlone;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Opens this window when a game of chess or checkers is over. The board hints have to be open during the game.\nYou can also write /dellow summary in the chat."u8);
    }

    /// <summary> How likely the user was to win over the whole game. A click shows the move. </summary>
    private void DrawGraph(GameReview review)
    {
        var moves = review.Moves;
        var size = new Vector2(ImGui.GetContentRegionAvail().X, GraphHeight * ImGuiHelpers.GlobalScale);
        var start = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##Graph", size);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(ImGuiCol.FrameBg), 4f * ImGuiHelpers.GlobalScale);
        draw.AddLine(start + new Vector2(0f, size.Y / 2f), start + size with { Y = size.Y / 2f }, ImGui.GetColorU32(ImGuiCol.Separator));
        var width = size.X / moves.Count;
        var thickness = 2f * ImGuiHelpers.GlobalScale;
        for (var index = 0; index < moves.Count; index++)
            draw.AddLine(GetPoint(index, moves[index].Before), GetPoint(index + 1, moves[index].After), ImGui.GetColorU32(DellowTheme.Accent), thickness);
        for (var index = 0; index < moves.Count; index++)
            if (moves[index].Quality >= MoveQuality.Mistake)
                draw.AddCircleFilled(GetPoint(index + 1, moves[index].After), thickness * 2f, ImGui.GetColorU32(moves[index].IsOwn ? MistakeColor : CoachArrows.TheirColor));
        var line = start.X + (_shown + 1) * width;
        draw.AddLine(new Vector2(line, start.Y), new Vector2(line, start.Y + size.Y), ImGui.GetColorU32(ImGuiCol.TextDisabled));
        if (!ImGui.IsItemHovered())
            return;

        var pointed = Math.Clamp((int)((ImGui.GetMousePos().X - start.X) / width), 0, moves.Count - 1);
        var move = moves[pointed];
using (ImRaii.Tooltip())
            ImGui.TextUnformatted($"Your chance to win: {move.After:P0}\nAfter move {move.Number}, {(move.IsOwn ? "you" : "they")}: {move.Played.Title}\nRed dots are your mistakes, orange ones are theirs. Click to see the move.");
        if (ImGui.IsItemClicked())
            Show(review, pointed);
        return;

        Vector2 GetPoint(int place, float chance)
            => start + new Vector2(place * width, size.Y - thickness - chance * (size.Y - thickness * 2f));
    }

    private void DrawQuestions(GameReview review)
    {
        var button = AlbumUi.GetButtonWidth("Ask", null);
        ImGui.SetNextItemWidth(Math.Max(ImGui.GetContentRegionAvail().X - button - ImGui.GetStyle().ItemSpacing.X, 1f));
        var isAsked = ImGui.InputTextWithHint("##Question", "Ask something about this game...", ref _question, LongestQuestion, ImGuiInputTextFlags.EnterReturnsTrue);
        Im.Tooltip.OnHover("For example: why did I lose? When did I lose my queen? What should I have played on move 12? How was my opening?\nDellow answers this itself from the moves. Nothing is sent anywhere. Write in English."u8);
        ImGui.SameLine();
        isAsked |= AlbumUi.Button("Ask", null);
        if (isAsked)
            Ask(_question);

        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        var isFirst = true;
        foreach (var question in GameQuestions.Suggest(review))
        {
            if (!isFirst)
            {
                ImGui.SameLine();
                if (ImGui.GetCursorScreenPos().X + AlbumUi.GetButtonWidth(question, null) > right)
                    ImGui.NewLine();
            }

            isFirst = false;
            if (AlbumUi.Button(question, null))
                Ask(question);
        }

        if (_answer is not { } answer)
            return;

        ImGui.Spacing();
        ImGui.PushTextWrapPos(0f);
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.Accent))
            ImGui.TextUnformatted(_asked);
        ImGui.TextUnformatted(answer.Text);
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
    }

    private void Show(GameReview review, int index)
    {
        _shown = Math.Clamp(index, 0, review.Moves.Count - 1);
        var move = review.Moves[_shown];
        _asked = $"Move {move.Number}, {(move.IsOwn ? "you" : "they")}";
        _answer = new GameAnswer(GameQuestions.Describe(review, move), move);
    }

    /// <summary> The board before the move, with what was played and what would have been better. </summary>
    private void DrawMove(GameReview review, int ownSide)
    {
        var move = review.Moves[_shown];
        if (AlbumUi.IconButton(FontAwesomeIcon.ChevronLeft, "The move before", disabled: _shown == 0))
            Show(review, _shown - 1);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.ChevronRight, "The next move", disabled: _shown == review.Moves.Count - 1))
            Show(review, _shown + 1);
        ImGui.SameLine();
        ImGui.TextUnformatted($"Move {move.Number}, {(move.IsOwn ? "you" : "they")}");
        if (!move.IsBest)
        {
            ImGui.SameLine();
            ImGui.TextColored(CoachArrows.TheirColor, "played");
            ImGui.SameLine();
            ImGui.TextColored(DellowTheme.Accent, "best");
        }

        // The window gets longer with a long answer, and the board should not disappear then.
        var area = ImGui.GetContentRegionAvail();
        area.Y = Math.Max(area.Y, Math.Min(area.X, 240f * ImGuiHelpers.GlobalScale));
        BoardPicture.Draw(move.Position, ownSide, area, move.IsBest
            ? [new BoardPicture.Mark(move.Best, DellowTheme.Accent)]
            : [new BoardPicture.Mark(move.Played, CoachArrows.TheirColor), new BoardPicture.Mark(move.Best, DellowTheme.Accent)]);
    }
}
