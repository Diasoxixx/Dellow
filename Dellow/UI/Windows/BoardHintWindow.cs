using System.Collections.Concurrent;
using System.Threading;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.BoardGames;

namespace Dellow.UI.Windows;

/// <summary> Shows the best next move while the user plays chess or checkers with the plugin Slappy and Grabby. </summary>
public sealed class BoardHintWindow : DellowWindow, IDisposable
{
    private const long ReadIntervalMs = 200;
    /// <summary> The move of the other player is still shown on the board for a moment. </summary>
    private const long ShortestTurnMs = 1_500;
    /// <summary> For how many moves of the other player hints are looked for before they move. </summary>
    private const int AnswerCount = 6;

    private static readonly (float Seconds, string Name)[] ThinkingTimes =
    [
        (1.5f, "Quick (1.5 seconds)"),
        (5f, "Better (5 seconds)"),
        (10f, "Best (10 seconds)")
    ];

    private static readonly (PlayStyle Style, string Name, string Tooltip)[] PlayStyles =
    [
        (PlayStyle.Normal, "Normal", "Always the best move."),
        (PlayStyle.Aggressive, "Aggressive", "Attacks and sets traps, with moves that are almost as good as the best one."),
        (PlayStyle.AllOut, "All-out attack", "Takes risks for an attack. Good against people, but not against another chess program."),
        (PlayStyle.Beginner, "Beginner", "Plays badly on purpose: it misses threats and gives pieces away, like someone who just learned the game.")
    ];

    private static readonly Vector4 LightSquare = new(0.80f, 0.74f, 0.66f, 1f);
    private static readonly Vector4 DarkSquare = new(0.47f, 0.38f, 0.34f, 1f);
    private static readonly Vector4 WhitePiece = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 BlackPiece = new(0.08f, 0.07f, 0.09f, 1f);

    private readonly Dellow _dellow;
    private readonly SlappyPlugin _plugin = new();
    private long _nextRead;
    private SlappyBoard? _board;
    private string? _problem;

    /// <summary> The positions of this game so far, with the number of moves before each. </summary>
    private readonly List<(int MoveCount, IBoardPosition Position)> _earlier = [];
    private int _round = -1;
    /// <summary> Learns from the hints how well the other side plays. </summary>
    private readonly OtherPlayer _otherPlayer = new();

    private CancellationTokenSource? _search;
    private Task _lastSearch = Task.CompletedTask;
    private ulong _searchedKey;
    /// <summary> Only there while the window is open. </summary>
    private SearchMemory? _memory;
    private BoardHint? _hint;
    /// <summary> Stays for the panel after the move was made, because reading takes longer than moving. </summary>
    private BoardHint? _lastHint;
    /// <summary> What a coach would draw for the hint. </summary>
    private List<CoachArrows.Arrow>? _arrows;
    private bool _isFromStockfish;
    /// <summary> Hints for what the other player may do, found while they still think. </summary>
    private AheadSearch? _ahead;

    /// <summary> Whether Dellow makes the moves. Always off when the window opens, so that it never plays unexpectedly. </summary>
    private bool _playsAlone;
    private long _turnStart;
    private bool _hasPlayed;
    private bool _canPlay;
    /// <summary> Whether this game shows itself to others on this computer, so that two own characters can play for gil. </summary>
    private bool _isTesting;
    private readonly OwnPlayers _ownPlayers = new();

    private readonly StockfishFiles _stockfishFiles
        = new(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "Stockfish"));
    private readonly CancellationTokenSource _closing = new();
    /// <summary> Runs while the window is open. Used by the searches, which come one after the other. </summary>
    private UciEngine? _stockfish;
    private readonly Lock _stockfishLock = new();
    private volatile bool _isStockfishInstalled;
    private RunningTask? _stockfishDownload;
    private bool _hasFailed;
    /// <summary> Whether the board could not be found, so that hints are only in the window. </summary>
    private bool _hasOverlayFailed;
    /// <summary> The position for which the user wanted to see the whole move. </summary>
    private ulong _revealedKey;

    internal BoardHintWindow(Dellow dellow)
        : base("Dellow Board Hints")
    {
        _dellow = dellow;
        Size = new Vector2(320, 440);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(220, 180),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        _isStockfishInstalled = _stockfishFiles.IsInstalled;
        if (dellow.Configuration.DeveloperKey is { Length: > 0 } key)
            dellow.ExecuteBackgroundTask(() =>
            {
                var isRight = DeveloperKey.IsRight(key);
                // It may have been turned off since then.
                dellow.QueueAction(() => _ownPlayers.IsDeveloper = isRight && dellow.Configuration.DeveloperKey == key);
                return Task.CompletedTask;
            });
    }

    /// <summary> Whether the right developer key was given. </summary>
    internal bool IsDeveloper
        => _ownPlayers.IsDeveloper;

    public void Dispose()
    {
        _closing.Cancel();
        Forget();
    }

    public override void OnClose()
        => Forget();

    private void Forget()
    {
        StopSearch();
        StopStockfish();
        _playsAlone = false;
        _canPlay = false;
        _isTesting = false;
        _ownPlayers.Show(string.Empty);
        _ahead = null;
        _memory = null;
        _earlier.Clear();
        _otherPlayer.Forget();
        _lastHint = null;
        _round = -1;
        _board = null;
        _nextRead = 0;
        _hasOverlayFailed = false;
        _plugin.Forget();
    }

    /// <summary> Also goes on while the window is folded up. </summary>
    public override void Update()
    {
        _dellow.GameHelper.Follow();
        UpdateBoard();
        DrawOverlay();
    }

    private void UpdateBoard()
    {
        var now = Environment.TickCount64;
        if (now < _nextRead)
            return;

        _nextRead = now + ReadIntervalMs;
        ReadBoard();
        try
        {
            _ownPlayers.Show(_isTesting ? _board?.OwnName ?? string.Empty : string.Empty);
            _canPlay = _board is { } board && SlappyBoardReader.CanPlay(board, _ownPlayers);
        }
        catch (Exception ex)
        {
            // Windows does not let two games see each other if only one of them runs as administrator.
            (_isTesting, _canPlay) = (false, false);
            PluginLog.Warning($"The test mode does not work: {ex}");
            Notify.Error("The test mode does not work here. Start both games in the same way, not only one of them as administrator.");
        }

        if (_playsAlone && _canPlay)
            PlayAlone(now);
    }

    /// <summary> Shows the hint on the board of the other plugin. </summary>
    private void DrawOverlay()
    {
        if (!_dellow.Configuration.BoardHintsShowOnBoard || Svc.GameGui.GameUiHidden || _hasOverlayFailed || _hasPlayed
            || _board is not { Position: { } position } board || GetHint(board, position) is not { } hint
            || _plugin.Current is not { } plugin || !BoardHintOverlay.IsBoardShown)
            return;

        try
        {
            if (SlappyBoardPlace.Find(plugin, board) is { } place)
                BoardHintOverlay.Draw(place, hint, !board.IsOwnTurn || ShowsWholeMove(position), board.IsOwnTurn ? CoachArrowsToDraw : null, GetHintColor(board));
        }
        catch (Exception ex)
        {
            _hasOverlayFailed = true;
            PluginLog.Warning($"Could not find the board on the screen: {ex}");
        }
    }

    /// <summary> The hint for whoever has the turn. Null while it is looked for, and if the one for the other player is not wanted. </summary>
    private BoardHint? GetHint(SlappyBoard board, IBoardPosition position)
    {
        if (board.IsOwnTurn)
            return _searchedKey == position.Key ? _hint : null;
        return _dellow.Configuration.BoardHintsShowOther && _ahead is { } ahead && ahead.Key == position.Key ? ahead.Theirs?.Hint : null;
    }

    private static Vector4 GetHintColor(SlappyBoard board)
        => board.IsOwnTurn ? DellowTheme.Accent : CoachArrows.TheirColor;

    private List<CoachArrows.Arrow>? CoachArrowsToDraw
        => _dellow.Configuration.BoardHintsCoach ? _arrows : null;

    private bool ShowsWholeMove(IBoardPosition position)
        => !_dellow.Configuration.BoardHintsOnlyShowPiece || _revealedKey == position.Key;

    /// <summary> For two characters of the user, in two games on this computer. Both have to turn it on. </summary>
    internal void ToggleTest()
    {
        IsOpen = true;
        _isTesting = !_isTesting;
        Notify.Info(_isTesting
            ? "Test mode is on until the window closes. Turn it on in your other game on this computer as well. \"Play for me\" then also works for gil between your two characters."
            : "Test mode is off.");
    }

    /// <param name="key"> Is remembered if it is the right one. "off" forgets it. </param>
    internal void SetDeveloperKey(string key)
    {
        if (key.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            ApplyDeveloperKey(string.Empty, false);
            return;
        }

        _dellow.ExecuteBackgroundTask(() =>
        {
            var isRight = DeveloperKey.IsRight(key);
            _dellow.QueueAction(() =>
            {
                if (isRight)
                    ApplyDeveloperKey(key, true);
                else
                    Notify.Error("This is not the right key.");
            });
            return Task.CompletedTask;
        });
    }

    private void ApplyDeveloperKey(string key, bool isRight)
    {
        _ownPlayers.IsDeveloper = isRight;
        _dellow.Configuration.DeveloperKey = key;
        _dellow.Configuration.Save();
        Notify.Info(isRight ? "Developer mode is on. Open \"Game helper\" in the shortcuts, or type /dellow games." : "Developer mode is off.");
    }

    private void PlayAlone(long now)
    {
        if (_hasPlayed || _hint is not { } hint || now - _turnStart < ShortestTurnMs
            || _board is not { IsOwnTurn: true, Position: { } position } board || _searchedKey != position.Key
            || _plugin.Current is not { } plugin)
            return;

        try
        {
            _hasPlayed = SlappyBoardReader.Play(plugin, _ownPlayers, board, hint);
        }
        catch (Exception ex)
        {
            _playsAlone = false;
            PluginLog.Warning($"Could not make a move: {ex}");
            Notify.Error($"Dellow can't make moves in this version of {SlappyPlugin.Title}. The hints still work.");
        }
    }

    /// <summary> Whether the panel belongs on the screen now. </summary>
    internal bool HasPanel
        => IsOpen && _dellow.Configuration.BoardHintsPanel && _board?.Position is ChessPosition;

    /// <summary> Where the window was drawn the last time: its upper corners. Null before that. </summary>
    internal (Vector2 Left, Vector2 Right)? Corners { get; private set; }

    /// <summary> What the panel says about the board as it is now. </summary>
    internal BoardPanel DescribePanel()
    {
        if (_board is not { Position: { } position } board)
            return new BoardPanel("No game", string.Empty, null, null, []);

        var hint = GetHint(board, position);
        if (!board.IsOwnTurn)
        {
            if (hint != null)
                return new BoardPanel($"Their best move: {hint.Title}", string.Empty, hint.Explanation, null, []);
            // What was hidden before the move stays hidden.
            return _lastHint is { } last && !_dellow.Configuration.BoardHintsOnlyShowPiece
                ? new BoardPanel($"Your move: {last.Title}", "This was your last hint. It is their turn now.", last.Explanation, null, [])
                : new BoardPanel("Their turn", "The next explanation comes when they have moved.", null, null, []);
        }

        if (hint == null)
            return new BoardPanel("Your turn", _hasFailed ? "There is no hint for this move." : "Thinking...", null, null, []);
        return ShowsWholeMove(position)
            ? new BoardPanel($"Your move: {hint.Title}", string.Empty, hint.Explanation, hint.LastMove, CoachArrowsToDraw ?? [])
            : new BoardPanel("Your turn", "Press \"Show the move\" in the other window to see the move and the reasons for it.", null, hint.LastMove, []);
    }

    public override void Draw()
    {
        var corner = ImGui.GetWindowPos();
        Corners = (corner, corner with { X = corner.X + ImGui.GetWindowWidth() });
        if (_problem != null || _board is not { } board)
        {
            AlbumUi.DrawMessage(_problem ?? string.Empty);
            _dellow.GameHelper.DrawOption();
            return;
        }

        if (board.Position is not { } position)
        {
            AlbumUi.DrawMessage(board.State switch
            {
                SlappyBoardState.Waiting => "Hints start with the game.",
                _ => $"Sit down to {(IsDeveloper ? "chess, checkers, blackjack, poker, pool or a race" : "chess or checkers")} in {SlappyPlugin.Title}, and the best next move is shown here."
            });
            _dellow.GameHelper.DrawOption();
            return;
        }

        var hint = GetHint(board, position);
        var isWhole = !board.IsOwnTurn || ShowsWholeMove(position);
        DrawHint(board, position, hint, isWhole);

        var onlyPiece = _dellow.Configuration.BoardHintsOnlyShowPiece;
        if (ImGui.Checkbox("Only show which piece to move", ref onlyPiece))
        {
            _dellow.Configuration.BoardHintsOnlyShowPiece = onlyPiece;
            _dellow.Configuration.Save();
        }

        DrawOtherOption();
        DrawBoardOption();
        if (position is ChessPosition)
            DrawCoachOption(isWhole && board.IsOwnTurn ? hint : null);
        if (position is ChessPosition)
            DrawPanelOption();
        DrawPlaysAlone();
        DrawThinkingTime(board, position);
        if (position is ChessPosition)
            DrawStockfish(board, position);
        else
            DrawPlayStyle(board, position, true);
        _dellow.GameHelper.DrawOption();

        DrawBoard(board, position, hint, isWhole, board.IsOwnTurn ? CoachArrowsToDraw : null);
    }

    private void DrawOtherOption()
    {
        var showsOther = _dellow.Configuration.BoardHintsShowOther;
        if (ImGui.Checkbox("Also show their best move", ref showsOther))
        {
            _dellow.Configuration.BoardHintsShowOther = showsOther;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Shows the best move of the other player in orange while it is their turn. Only you see it."u8);
    }

    private void DrawBoardOption()
    {
        using (ImRaii.Disabled(_hasOverlayFailed))
        {
            var showsOnBoard = _dellow.Configuration.BoardHintsShowOnBoard && !_hasOverlayFailed;
            if (ImGui.Checkbox("Show hints on Slappy's board", ref showsOnBoard))
            {
                _dellow.Configuration.BoardHintsShowOnBoard = showsOnBoard;
                _dellow.Configuration.Save();
            }
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, _hasOverlayFailed
            ? $"Dellow can't find the board of this version of {SlappyPlugin.Title}. The hints are still here."
            : "Marks the move on the flat board on your screen, or on the table if you put that one away.\nOnly you see it. This window has to stay open, but you can fold it up.");
    }

    private void DrawCoachOption(BoardHint? hint)
    {
        var isCoach = _dellow.Configuration.BoardHintsCoach;
        if (ImGui.Checkbox("Coach arrows", ref isCoach))
        {
            _dellow.Configuration.BoardHintsCoach = isCoach;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Draws the move like a coach: also why it is good, what they may answer, and what you can do then."u8);
        if (hint != null && CoachArrowsToDraw is { } arrows)
            CoachArrows.DrawLegend(hint, arrows);
    }

    private void DrawPanelOption()
    {
        var hasPanel = _dellow.Configuration.BoardHintsPanel;
        if (ImGui.Checkbox("Explain the move in a panel", ref hasPanel))
        {
            _dellow.Configuration.BoardHintsPanel = hasPanel;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Opens a second window next to this one. It says why the move is good, what it is trying to do, and what their last move does.\nWith \"Also show their best move\", it explains their move, too."u8);
    }

    private void DrawPlaysAlone()
    {
        using (ImRaii.Disabled(!_canPlay))
        {
            var playsAlone = _playsAlone && _canPlay;
            if (ImGui.Checkbox("Play for me", ref playsAlone))
                _playsAlone = playsAlone;
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, !_canPlay
            ? "Not in games that are played for gil. There are only hints."
            : "Dellow makes the move by itself when it is your turn, until you untick this or close the window.");
    }

    private void DrawThinkingTime(SlappyBoard board, IBoardPosition position)
    {
        var current = _dellow.Configuration.BoardHintSeconds;
        var name = Array.Find(ThinkingTimes, time => time.Seconds == current).Name ?? $"{current:0.#} seconds";
        ImGui.SetNextItemWidth(Math.Min(ImGui.GetContentRegionAvail().X, 200f * ImGuiHelpers.GlobalScale));
        using var combo = ImRaii.Combo("##ThinkingTime", name);
        Im.Tooltip.OnHover("How long it thinks about a move. With more time it looks further ahead and finds better moves."u8);
        if (!combo)
            return;

        foreach (var (seconds, text) in ThinkingTimes)
        {
            if (!ImGui.Selectable(text, seconds == current) || seconds == current)
                continue;

            _dellow.Configuration.BoardHintSeconds = seconds;
            _dellow.Configuration.Save();
            // The move that is on now is looked at again.
            if (board.IsOwnTurn)
                StartSearch(board, position);
        }
    }

    private void DrawStockfish(SlappyBoard board, IBoardPosition position)
    {
        if (_stockfishDownload is { } download)
        {
            AlbumUi.DrawMessage($"Getting Stockfish... {download.Status}");
            return;
        }

        if (!_isStockfishInstalled)
        {
            if (AlbumUi.Button("Get Stockfish", FontAwesomeIcon.Download,
                    $"Stockfish {StockfishFiles.Version} is one of the strongest chess programs, and it is free.\nThis downloads it from its page on GitHub ({StockfishFiles.DownloadMegabytes} MB). It then runs next to the game while this window is open."))
                InstallStockfish();
            DrawPlayStyle(board, position, false);
            return;
        }

        var uses = _dellow.Configuration.BoardHintsUseStockfish;
        if (ImGui.Checkbox("Use Stockfish", ref uses))
        {
            _dellow.Configuration.BoardHintsUseStockfish = uses;
            _dellow.Configuration.Save();
            StopSearch();
            StopStockfish();
            if (board.IsOwnTurn)
                StartSearch(board, position);
        }

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Trash, "Delete Stockfish from your disk again. Dellow then finds the moves itself.", AlbumButton.Plain))
            RemoveStockfish();
        DrawPlayStyle(board, position, uses);
    }

    /// <param name="canAttack"> Dellow does not know how to attack in chess without Stockfish. </param>
    private void DrawPlayStyle(SlappyBoard board, IBoardPosition position, bool canAttack)
    {
        var current = _dellow.Configuration.BoardPlayStyle;
        if (!canAttack && current is PlayStyle.Aggressive or PlayStyle.AllOut)
            current = PlayStyle.Normal;
        var (_, name, tooltip) = Array.Find(PlayStyles, style => style.Style == current);
        ImGui.SetNextItemWidth(Math.Min(ImGui.GetContentRegionAvail().X, 200f * ImGuiHelpers.GlobalScale));
        using var combo = ImRaii.Combo("##PlayStyle", name);
        Im.Tooltip.OnHover($"How it plays.\n{tooltip}{(canAttack ? string.Empty : "\nWith Stockfish, it can also attack more.")}");
        if (!combo)
            return;

        foreach (var (style, text, details) in PlayStyles)
        {
            if (!canAttack && style is PlayStyle.Aggressive or PlayStyle.AllOut)
                continue;

            var isChosen = ImGui.Selectable(text, style == current);
            Im.Tooltip.OnHover(details);
            if (!isChosen || style == current)
                continue;

            _dellow.Configuration.BoardPlayStyle = style;
            _dellow.Configuration.Save();
            // The move that is on now is looked at again.
            if (board.IsOwnTurn)
                StartSearch(board, position);
        }
    }

    private void InstallStockfish()
    {
        var token = _closing.Token;
        _stockfishDownload = _dellow.ExecuteTrackedTask("Getting Stockfish", async task =>
        {
            try
            {
                await _stockfishFiles.InstallAsync(task.Report, token).ConfigureAwait(false);
                _isStockfishInstalled = true;
                // The next look at the board starts a search with it.
                _dellow.QueueAction(() =>
                {
                    _dellow.Configuration.BoardHintsUseStockfish = true;
                    _dellow.Configuration.Save();
                    StopSearch();
                });
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                PluginLog.Error($"Could not get Stockfish: {ex}");
                Notify.Error($"Stockfish could not be downloaded: {ex.Message}");
            }
            catch (OperationCanceledException)
            {
                // The plugin closes.
            }
            finally
            {
                _dellow.QueueAction(() => _stockfishDownload = null);
            }
        });
    }

    private void RemoveStockfish()
    {
        StopSearch();
        StopStockfish();
        _isStockfishInstalled = false;
        var last = _lastSearch;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            await last.ConfigureAwait(false);
            // Windows needs a moment until the file of a program that has ended can be deleted.
            for (var attempt = 0;; attempt++)
                try
                {
                    _stockfishFiles.Remove();
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 10)
                    {
                        _isStockfishInstalled = _stockfishFiles.IsInstalled;
                        PluginLog.Warning($"Could not delete Stockfish: {ex}");
                        Notify.Error("Stockfish could not be deleted. Try it again later.");
                        return;
                    }

                    await Task.Delay(300).ConfigureAwait(false);
                }
        });
    }

    private void StopStockfish()
    {
        UciEngine? stockfish;
        lock (_stockfishLock)
            (stockfish, _stockfish) = (_stockfish, null);
        stockfish?.Dispose();
    }

    /// <summary> Asks Stockfish. Null if it does not work, so that Dellow has to find the move itself. </summary>
    private T? AskStockfish<T>(Func<UciEngine, T?> ask, CancellationToken token) where T : class
    {
        try
        {
            UciEngine? stockfish;
            lock (_stockfishLock)
                stockfish = _stockfish;
            if (stockfish is not { IsRunning: true })
            {
                stockfish?.Dispose();
                stockfish = new UciEngine(_stockfishFiles.ProgramPath);
                lock (_stockfishLock)
                {
                    // The window can close while it starts. Nobody would end it then.
                    if (token.IsCancellationRequested)
                    {
                        stockfish.Dispose();
                        token.ThrowIfCancellationRequested();
                    }

                    _stockfish = stockfish;
                }
            }

            return ask(stockfish);
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            PluginLog.Warning($"Stockfish did not find a move: {ex}");
            StopStockfish();
            return null;
        }
    }

    private void ReadBoard()
    {
        try
        {
            if (!SlappyPlugin.IsAvailable)
            {
                Fail($"This needs the plugin {SlappyPlugin.Title}. It is not installed or turned off.");
                return;
            }

            if (_plugin.Find() is not { } plugin)
            {
                Fail($"{SlappyPlugin.Title} is still starting.");
                return;
            }

            _board = SlappyBoardReader.Read(plugin);
            _problem = null;
        }
        catch (Exception ex)
        {
            if (_problem == null || _board != null)
                PluginLog.Warning($"Could not read the board: {ex}");
            Fail($"Dellow can't read the board of this version of {SlappyPlugin.Title}.");
            return;
        }

        if (_board is not { Position: { } position } board)
        {
            StopSearch();
            return;
        }

        Remember(board, position);
        if (board.IsOwnTurn)
        {
            if (_searchedKey != position.Key && !UseHintFromAhead(board, position))
                StartSearch(board, position);
        }
        else if (_ahead is not { } ahead || ahead.Key != position.Key || ahead.MoveCount != board.MoveCount || ahead.Settings != ReadSettings())
            StartAhead(board, position);
    }

    private void Fail(string problem)
    {
        StopSearch();
        _board = null;
        _problem = problem;
    }

    private void Remember(SlappyBoard board, IBoardPosition position)
    {
        if (_round != board.Round)
        {
            _earlier.Clear();
            _otherPlayer.Forget();
            _lastHint = null;
        }

        _round = board.Round;
        // A move can also be taken back.
        _earlier.RemoveAll(earlier => earlier.MoveCount >= board.MoveCount);
        _earlier.Add((board.MoveCount, position));
    }

    private void StopSearch()
    {
        _search?.Cancel();
        _search = null;
        _ahead = null;
        _hint = null;
        _hasFailed = false;
        _hasPlayed = false;
        _searchedKey = 0;
    }

    private void StartSearch(SlappyBoard board, IBoardPosition position)
    {
        StopSearch();
        _searchedKey = position.Key;
        _turnStart = Environment.TickCount64;
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        var earlier = _earlier.Select(entry => entry.Position).ToArray();
        var settings = ReadSettings();
        var memory = _memory ??= new SearchMemory();
        var last = _lastSearch;
        _lastSearch = Task.Run(async () =>
        {
            // The one before ends within a moment, and both would use the same memory.
            await last.ConfigureAwait(false);
            BoardHint? hint = null;
            var isFromStockfish = false;
            try
            {
                (hint, isFromStockfish) = FindHint(board, earlier, settings, memory, token);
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

                _hasFailed = hint == null;
                if (hint != null)
                    ShowHint(board, hint, isFromStockfish);
            });
        });
    }

    private void ShowHint(SlappyBoard board, BoardHint hint, bool isFromStockfish)
    {
        _lastHint = hint;
        (_hint, _arrows, _isFromStockfish) = (hint, hint.Explanation == null ? null : CoachArrows.Choose(hint), isFromStockfish);
        _otherPlayer.Learn(board.MoveCount, hint, _earlier.Find(before => before.MoveCount == board.MoveCount - 1).Position?.Key ?? 0);
    }

    private SearchSettings ReadSettings()
        => new(TimeSpan.FromSeconds(_dellow.Configuration.BoardHintSeconds), _isStockfishInstalled && _dellow.Configuration.BoardHintsUseStockfish,
            _otherPlayer.Choose(_dellow.Configuration.BoardPlayStyle), _dellow.Configuration.BoardHintsShowOther);

    /// <param name="earlier"> The positions of the game, the one on the board last. </param>
    private (BoardHint? Hint, bool IsFromStockfish) FindHint(SlappyBoard board, IReadOnlyList<IBoardPosition> earlier, SearchSettings settings, SearchMemory memory,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings.AsksStockfish && board.Position is ChessPosition chess
            && AskStockfish(stockfish => AskForMove(stockfish, chess, earlier, settings, memory, token), token) is { } found)
            return (BoardHint.Describe(chess, found, earlier, board.IsOwnTurn), true);
        return (BoardHint.Find(board, settings.Style, earlier, settings.Time, memory, token), false);
    }

    private static ChessHint? AskForMove(UciEngine stockfish, ChessPosition position, IReadOnlyList<IBoardPosition> earlier, SearchSettings settings,
        SearchMemory memory, CancellationToken token)
    {
        var game = CreateHistory(earlier);
        return settings.Style == PlayStyle.Beginner
            ? Beginner.FindMove(position, earlier.Select(before => before.Key).ToList(),
                (move, time) => stockfish.FindBestMove(move is { } first ? game.GoOn(first) : game, PlayStyle.Normal, time, token), settings.Time, memory, Random.Shared, token)
            : stockfish.FindBestMove(game, settings.Style, settings.Time, token);
    }

    private static ChessHistory CreateHistory(IEnumerable<IBoardPosition> positions)
        => ChessHistory.Create(positions.OfType<ChessPosition>().ToList());

    /// <summary> Looks for hints for what the other player may do, until they have moved. It ends by itself, so that it does not always need the processor. </summary>
    private void StartAhead(SlappyBoard board, IBoardPosition position)
    {
        StopSearch();
        var ahead = _ahead = new AheadSearch(position.Key, board.MoveCount, ReadSettings());
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        var earlier = _earlier.Select(entry => entry.Position).ToArray();
        var memory = _memory ??= new SearchMemory();
        var last = _lastSearch;
        _lastSearch = Task.Run(async () =>
        {
            await last.ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (ahead.Settings.ShowsOther)
                {
                    // The user has chosen how to play for themselves. They may move soon, so it is not looked at for long.
                    var theirs = FindHint(board, earlier, ahead.Settings with { Time = ahead.Settings.Time / 2, Style = PlayStyle.Normal }, memory, token);
                    ahead.Theirs = new FoundHint(theirs.Hint, theirs.IsFromStockfish);
                }

                foreach (var answer in FindAnswers(board, earlier, ahead.Settings, memory, token))
                    if (FindHint(answer, [..earlier, answer.Position!], ahead.Settings, memory, token) is ({ } hint, var isFromStockfish))
                        ahead.Hints[answer.Position!.Key] = (hint, isFromStockfish);
            }
            catch (OperationCanceledException)
            {
                // They have moved.
            }
            catch (Exception ex)
            {
                // The hint is then looked for when it is needed.
                PluginLog.Warning($"Could not look for hints ahead: {ex}");
                ahead.Theirs ??= new FoundHint(null, false);
            }
        });
    }

    /// <summary> What the other player will most likely do. </summary>
    private List<SlappyBoard> FindAnswers(SlappyBoard board, IReadOnlyList<IBoardPosition> earlier, SearchSettings settings, SearchMemory memory, CancellationToken token)
    {
        if (settings.AsksStockfish && board.Position is ChessPosition chess
            && AskStockfish(stockfish => stockfish.FindBestMoves(CreateHistory(earlier), AnswerCount, settings.Time / 2, token), token) is { } moves)
            return moves.Select(move => LikelyAnswers.After(board, chess, move)).ToList();
        return LikelyAnswers.Find(board, AnswerCount, earlier, settings.Time / 2, memory, token);
    }

    /// <returns> False if the hint still has to be looked for. </returns>
    private bool UseHintFromAhead(SlappyBoard board, IBoardPosition position)
    {
        if (_ahead is not { } ahead || ahead.MoveCount + 1 != board.MoveCount || ahead.Settings != ReadSettings()
            || !ahead.Hints.TryGetValue(position.Key, out var found))
            return false;

        StopSearch();
        _searchedKey = position.Key;
        _turnStart = Environment.TickCount64;
        ShowHint(board, found.Hint, found.IsFromStockfish);
        return true;
    }

    private readonly record struct SearchSettings(TimeSpan Time, bool AsksStockfish, PlayStyle Style, bool ShowsOther);

    private sealed record FoundHint(BoardHint? Hint, bool IsFromStockfish);

    /// <param name="Key"> The position in which the other player is on. </param>
    private sealed record AheadSearch(ulong Key, int MoveCount, SearchSettings Settings)
    {
        private volatile FoundHint? _theirs;

        public ConcurrentDictionary<ulong, (BoardHint Hint, bool IsFromStockfish)> Hints { get; } = new();

        /// <summary> The best move of the other player. Null while it is looked for, and without a hint if there is none. </summary>
        public FoundHint? Theirs
        {
            get => _theirs;
            set => _theirs = value;
        }
    }

    private void DrawHint(SlappyBoard board, IBoardPosition position, BoardHint? hint, bool isWhole)
    {
        if (!board.IsOwnTurn)
        {
            if (hint != null)
            {
                DellowTheme.DrawTitle("Their best move");
                AlbumUi.DrawMessage($"{hint.Title}. {hint.Details}\n{DescribeDepth(hint, _ahead?.Theirs?.IsFromStockfish == true)}");
                DrawChances(hint, false);
                return;
            }

            DellowTheme.DrawTitle("Their turn");
            AlbumUi.DrawMessage(_dellow.Configuration.BoardHintsShowOther && _ahead is { Theirs: null }
                ? "Looking for their best move..."
                : "The next hint comes when they have moved. Dellow already thinks about what they may do.");
            return;
        }

        if (hint == null)
        {
            DellowTheme.DrawTitle(_hasFailed ? "No hint" : "Thinking...");
            AlbumUi.DrawMessage(_hasFailed ? "Something went wrong. The next move gets a hint again." : $"This takes up to {_dellow.Configuration.BoardHintSeconds:0.#} seconds.");
            return;
        }

        if (!isWhole)
        {
            DellowTheme.DrawTitle($"Move the {hint.Piece} on {BoardHint.GetSquareName(hint.From)}");
            if (AlbumUi.Button("Show the move", FontAwesomeIcon.Eye))
                _revealedKey = position.Key;
            return;
        }

        DellowTheme.DrawTitle(hint.Title);
        AlbumUi.DrawMessage($"{hint.Details}\n{DescribeDepth(hint, _isFromStockfish)}");
        DrawChances(hint, true);
    }

    private static string DescribeDepth(BoardHint hint, bool isFromStockfish)
        => $"{(isFromStockfish ? "Stockfish" : "Dellow")} looked {hint.Depth} moves ahead.";

    /// <summary> How the game stands, and how well the other side plays. </summary>
    /// <param name="isOwn"> Whether the hint is for the user. </param>
    private void DrawChances(BoardHint hint, bool isOwn)
    {
        var chance = isOwn ? hint.WinChance : 1f - hint.WinChance;
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, DellowTheme.Accent))
            ImGui.ProgressBar(chance, new Vector2(Math.Min(ImGui.GetContentRegionAvail().X, 200f * ImGuiHelpers.GlobalScale), 0f), $"Your chance: {chance:P0}");
        Im.Tooltip.OnHover("How likely you win if both sides make about equally many mistakes from now on."u8);
        if (!isOwn || _otherPlayer.AverageMistake is not { } mistake)
            return;

        var level = _otherPlayer.IsStrong ? "They play very well." : mistake < 70 ? "They make some mistakes." : "They make many mistakes.";
        var isCareful = _otherPlayer.IsStrong && _dellow.Configuration.BoardPlayStyle is PlayStyle.Aggressive or PlayStyle.AllOut && (_isFromStockfish || _board?.Position is CheckersPosition);
        AlbumUi.DrawMessage(isCareful ? $"{level} So this is the best move, without risks." : level);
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

    /// <summary> The board as the user sees it, with the own pieces at the bottom. </summary>
    private static void DrawBoard(SlappyBoard board, IBoardPosition position, BoardHint? hint, bool isWhole, List<CoachArrows.Arrow>? arrows)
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
        var accent = ImGui.GetColorU32(GetHintColor(board));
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

        if (hint != null && isWhole && arrows != null)
            CoachArrows.Draw(draw, hint, arrows, point => start + (board.OwnSide > 0 ? point with { Y = 8f - point.Y } : point with { X = 8f - point.X }) * square);
        else if (hint != null)
        {
            var half = new Vector2(square / 2f);
            var from = GetCorner(hint.From);
            draw.AddRect(from, from + new Vector2(square), accent, 0f, ImDrawFlags.None, thickness);
            // A piece in checkers can jump several times.
            foreach (var step in isWhole ? hint.Path : [])
            {
                var to = GetCorner(step);
                draw.AddRect(to, to + new Vector2(square), accent, 0f, ImDrawFlags.None, thickness);
                DrawArrow(draw, from + half, to + half, square, thickness, accent);
                from = to;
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
