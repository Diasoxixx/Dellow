using System.Threading;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.Chess;

namespace Dellow.UI.Windows;

/// <summary> Shows the best next move while the user plays chess with the plugin Slappy and Grabby. </summary>
public sealed class ChessHintWindow : DellowWindow, IDisposable
{
    private const string PluginTitle = "Slappy & Grabby";
    private const long ReadIntervalMs = 200;
    private const long FindIntervalMs = 2_000;
    private static readonly TimeSpan ThinkingTime = TimeSpan.FromSeconds(1.5);

    private static readonly Vector4 LightSquare = new(0.80f, 0.74f, 0.66f, 1f);
    private static readonly Vector4 DarkSquare = new(0.47f, 0.38f, 0.34f, 1f);
    private static readonly Vector4 WhitePiece = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 BlackPiece = new(0.08f, 0.07f, 0.09f, 1f);

    private readonly Dellow _dellow;
    /// <summary> Not kept alive by this, so that the plugin can be updated. </summary>
    private readonly WeakReference<object?> _plugin = new(null);
    private long _nextFind;
    private long _nextRead;
    private ChessBoard? _board;
    private string? _problem;

    /// <summary> The positions of this game so far, with the number of moves before each. </summary>
    private readonly List<(int MoveCount, ulong Key)> _earlier = [];
    private int _round = -1;

    private CancellationTokenSource? _search;
    private Task _lastSearch = Task.CompletedTask;
    private ulong _searchedKey;
    /// <summary> Only there while the window is open. </summary>
    private ChessMemory? _memory;
    private ChessHint? _hint;
    private bool _hasFailed;
    /// <summary> The position for which the user wanted to see the whole move. </summary>
    private ulong _revealedKey;

    internal ChessHintWindow(Dellow dellow)
        : base("Dellow Chess Hints")
    {
        _dellow = dellow;
        Size = new Vector2(320, 440);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(220, 180),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    internal static bool IsAvailable
        => IpcSubscriber.IsPluginLoaded(SlappyChessBoard.PluginName);

    public void Dispose()
        => Forget();

    public override void OnClose()
        => Forget();

    private void Forget()
    {
        StopSearch();
        _memory = null;
        _earlier.Clear();
        _round = -1;
        _board = null;
        _nextRead = _nextFind = 0;
        _plugin.SetTarget(null);
    }

    public override void Draw()
    {
        var now = Environment.TickCount64;
        if (now >= _nextRead)
        {
            _nextRead = now + ReadIntervalMs;
            ReadBoard(now);
        }

        if (_problem != null || _board is not { } board)
        {
            AlbumUi.DrawMessage(_problem ?? string.Empty);
            return;
        }

        if (board.Position is not { } position)
        {
            AlbumUi.DrawMessage(board.State switch
            {
                ChessBoardState.Checkers => "This board is set up for checkers. There are only hints for chess.",
                ChessBoardState.HasStake => "This game is played for gil, so there are no hints. They come back at a board without a stake.",
                ChessBoardState.Waiting => "Hints start with the game.",
                _ => $"Sit down at a chess board of {PluginTitle}, and the best next move is shown here."
            });
            return;
        }

        var hint = board.IsOwnTurn && _searchedKey == position.Key ? _hint : null;
        var isWhole = !_dellow.Configuration.ChessHintsOnlyShowPiece || _revealedKey == position.Key;
        DrawHint(board, position, hint, isWhole);

        var onlyPiece = _dellow.Configuration.ChessHintsOnlyShowPiece;
        if (ImGui.Checkbox("Only show which piece to move", ref onlyPiece))
        {
            _dellow.Configuration.ChessHintsOnlyShowPiece = onlyPiece;
            _dellow.Configuration.Save();
        }

        DrawBoard(board, position, hint, isWhole);
    }

    private void ReadBoard(long now)
    {
        try
        {
            if (!IsAvailable)
            {
                Fail($"This needs the plugin {PluginTitle}. It is not installed or turned off.");
                return;
            }

            if (!_plugin.TryGetTarget(out var plugin) || plugin == null || now >= _nextFind)
            {
                _nextFind = now + FindIntervalMs;
                IpcSubscriber.TryGetLoadedPluginInstance(SlappyChessBoard.PluginName, out plugin);
                _plugin.SetTarget(plugin);
            }

            if (plugin == null)
            {
                Fail($"{PluginTitle} is still starting.");
                return;
            }

            _board = SlappyChessBoard.Read(plugin);
            _problem = null;
        }
        catch (Exception ex)
        {
            if (_problem == null || _board != null)
                PluginLog.Warning($"Could not read the chess board: {ex}");
            Fail($"Dellow can't read the board of this version of {PluginTitle}.");
            return;
        }

        if (_board is not { Position: { } position } board)
        {
            StopSearch();
            return;
        }

        Remember(board, position);
        if (!board.IsOwnTurn)
            StopSearch();
        else if (_searchedKey != position.Key)
            StartSearch(position);
    }

    private void Fail(string problem)
    {
        StopSearch();
        _board = null;
        _problem = problem;
    }

    private void Remember(ChessBoard board, ChessPosition position)
    {
        if (_round != board.Round)
            _earlier.Clear();
        _round = board.Round;
        // A move can also be taken back.
        _earlier.RemoveAll(earlier => earlier.MoveCount >= board.MoveCount);
        _earlier.Add((board.MoveCount, position.Key));
    }

    private void StopSearch()
    {
        _search?.Cancel();
        _search = null;
        _hint = null;
        _hasFailed = false;
        _searchedKey = 0;
    }

    private void StartSearch(ChessPosition position)
    {
        StopSearch();
        _searchedKey = position.Key;
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        var earlier = _earlier.Select(entry => entry.Key).ToArray();
        var memory = _memory ??= new ChessMemory();
        var last = _lastSearch;
        _lastSearch = Task.Run(async () =>
        {
            // The one before ends within a moment, and both would use the same memory.
            await last.ConfigureAwait(false);
            ChessHint? hint = null;
            try
            {
                hint = ChessEngine.FindBestMove(position, earlier, ThinkingTime, memory, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not find a move: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (_search != search)
                    return;

                _hint = hint;
                _hasFailed = hint == null;
            });
        });
    }

    private void DrawHint(ChessBoard board, ChessPosition position, ChessHint? hint, bool isWhole)
    {
        if (!board.IsOwnTurn)
        {
            DellowTheme.DrawTitle("Their turn");
            AlbumUi.DrawMessage("The next hint comes when they have moved.");
            return;
        }

        if (hint == null)
        {
            DellowTheme.DrawTitle(_hasFailed ? "No hint" : "Thinking...");
            AlbumUi.DrawMessage(_hasFailed ? "Something went wrong. The next move gets a hint again." : "This takes about two seconds.");
            return;
        }

        var piece = GetPieceName(position[hint.Move.From]);
        if (!isWhole)
        {
            DellowTheme.DrawTitle($"Move the {piece} on {ChessPosition.GetName(hint.Move.From)}");
            if (AlbumUi.Button("Show the move", FontAwesomeIcon.Eye))
                _revealedKey = position.Key;
            return;
        }

        DellowTheme.DrawTitle(IsCastling(position, hint.Move)
            ? "Castle"
            : $"{char.ToUpperInvariant(piece[0])}{piece[1..]} {ChessPosition.GetName(hint.Move.From)} to {ChessPosition.GetName(hint.Move.To)}");
        AlbumUi.DrawMessage(DescribeMove(position, hint));
    }

    private static bool IsCastling(ChessPosition position, ChessMove move)
        => Math.Abs(position[move.From]) == ChessPosition.King && Math.Abs(move.From - move.To) == 2;

    private static string DescribeMove(ChessPosition position, ChessHint hint)
    {
        var parts = new List<string>();
        var move = hint.Move;
        if (IsCastling(position, move))
            parts.Add($"Move the king from {ChessPosition.GetName(move.From)} to {ChessPosition.GetName(move.To)}.");
        if (position[move.To] != 0)
            parts.Add($"Takes the {GetPieceName(position[move.To])}.");
        else if (Math.Abs(position[move.From]) == ChessPosition.Pawn && move.To == position.Passing)
            parts.Add("Takes the pawn next to it in passing.");
        if (move.Promotion != 0)
            parts.Add($"Turn the pawn into a {GetPieceName(move.Promotion)}.");

        if (hint.MateIn == 1)
            parts.Add("Checkmate!");
        else
        {
            var next = new ChessPosition(position);
            next.TryMove(move, out _);
            if (next.IsCheck)
                parts.Add("Gives check.");
            parts.Add(hint.MateIn switch
            {
                > 0 => $"You can win in {hint.MateIn} moves.",
                < 0 => "They can force checkmate, but this holds out longest.",
                _ => hint.Score switch
                {
                    > 500 => "You are winning.",
                    > 120 => "You are ahead.",
                    < -500 => "You are losing.",
                    < -120 => "You are behind.",
                    _ => "The game is even."
                }
            });
        }

        return string.Join(' ', parts);
    }

    private static string GetPieceName(int piece)
        => Math.Abs(piece) switch
        {
            ChessPosition.Pawn => "pawn",
            ChessPosition.Knight => "knight",
            ChessPosition.Bishop => "bishop",
            ChessPosition.Rook => "rook",
            ChessPosition.Queen => "queen",
            _ => "king"
        };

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

    /// <summary> The board as the user sees it, with the own pieces at the bottom. </summary>
    private static void DrawBoard(ChessBoard board, ChessPosition position, ChessHint? hint, bool isWhole)
    {
        var area = ImGui.GetContentRegionAvail();
        var square = MathF.Floor(Math.Min(area.X, area.Y) / 8f);
        // In a small window, the words are enough.
        if (square < 12f * ImGuiHelpers.GlobalScale)
            return;

        var start = ImGui.GetCursorScreenPos();
        start.X += MathF.Floor((area.X - square * 8f) / 2f);
        var draw = ImGui.GetWindowDrawList();
        var white = ImGui.GetColorU32(WhitePiece);
        var black = ImGui.GetColorU32(BlackPiece);
        var accent = ImGui.GetColorU32(DellowTheme.Accent);
        var thickness = Math.Max(2f, square * 0.08f);

        for (var index = 0; index < 64; index++)
        {
            var corner = GetCorner(index);
            var isLight = ((index & 7) + (index >> 3)) % 2 == 1;
            draw.AddRectFilled(corner, corner + new Vector2(square), ImGui.GetColorU32(isLight ? LightSquare : DarkSquare));
        }

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var font = ImGui.GetFont();
            var fontSize = square * 0.62f;
            for (var index = 0; index < 64; index++)
            {
                var piece = position[index];
                if (piece == 0)
                    continue;

                var icon = GetPieceIcon(piece).ToIconString();
                var size = ImGui.CalcTextSize(icon) * (fontSize / ImGui.GetFontSize());
                var place = GetCorner(index) + (new Vector2(square) - size) / 2f;
                // A thin edge, so that white pieces can also be seen on light squares.
                var edge = Math.Max(1f, square * 0.03f);
                foreach (var offset in (ReadOnlySpan<Vector2>)[new(edge, 0f), new(-edge, 0f), new(0f, edge), new(0f, -edge)])
                    draw.AddText(font, fontSize, place + offset, piece > 0 ? black : white, icon);
                draw.AddText(font, fontSize, place, piece > 0 ? white : black, icon);
            }
        }

        if (hint != null)
        {
            var from = GetCorner(hint.Move.From);
            draw.AddRect(from, from + new Vector2(square), accent, 0f, ImDrawFlags.None, thickness);
            if (isWhole)
            {
                var to = GetCorner(hint.Move.To);
                draw.AddRect(to, to + new Vector2(square), accent, 0f, ImDrawFlags.None, thickness);
                DrawArrow(draw, from + new Vector2(square / 2f), to + new Vector2(square / 2f), square, thickness, accent);
            }
        }

        ImGui.Dummy(new Vector2(area.X, square * 8f));
        return;

        Vector2 GetCorner(int index)
        {
            var (file, row) = (index & 7, index >> 3);
            return start + (board.OwnSide > 0 ? new Vector2(file, 7 - row) : new Vector2(7 - file, row)) * square;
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
