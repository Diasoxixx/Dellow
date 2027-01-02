using System.Threading;
using Dalamud.Game.ClientState.Conditions;
using Dellow.Services;
using Dellow.Services.BoardGames;

namespace Dellow.UI.Windows;

/// <summary> Hints for games of chess that others play nearby. The user only watches, so nothing is ever moved there. </summary>
public sealed partial class BoardHintWindow
{
    private const long NearbyIntervalMs = 1_000;

    private NearbyGames _nearby = NearbyGames.None;
    private long _nextNearby;
    /// <summary> The table that the user has picked. Null for the nearest one. </summary>
    private string? _chosenGame;
    /// <summary> The game that has hints now. Null without one, and always while the user plays. </summary>
    private WatchedGame? _watched;
    private CancellationTokenSource? _watchSearch;
    private bool _hasWatchFailed;

    /// <param name="Earlier"> The positions of this game so far, with the number of moves before each. </param>
    private sealed record WatchedGame(NearbyGame Game, SlappyBoard Board, ChessPosition Position, IReadOnlyList<(int MoveCount, ChessPosition Position)> Earlier)
    {
        public SearchSettings Settings { get; init; }
        /// <summary> Null while it is looked for, and without a hint if there is none. </summary>
        public FoundHint? Found { get; init; }
    }

    private void StopWatching()
    {
        _watchSearch?.Cancel();
        _watchSearch = null;
        _watched = null;
        _nextNearby = 0;
    }

    /// <summary> Looks at the games nearby. Only while the user does not play. </summary>
    private void Watch()
    {
        if (!_dellow.Configuration.BoardHintsWatchOthers || _plugin.Current is not { } plugin || Svc.Objects.LocalPlayer is not { } own)
        {
            StopWatching();
            _nearby = NearbyGames.None;
            return;
        }

        try
        {
            var now = Environment.TickCount64;
            if (now >= _nextNearby)
            {
                _nearby = NearbyGames.Find(plugin, own.Position);
                _nextNearby = now + NearbyIntervalMs;
            }

            if (_nearby.Choose(_chosenGame, _watched?.Game.Key) is not { } game
                || SlappyBoardReader.ReadWatched(plugin, game.Key) is not { Position: ChessPosition position } board)
            {
                StopWatching(_nextNearby);
                return;
            }

            _hasWatchFailed = false;
            Watch(game, board, position);
        }
        catch (Exception ex)
        {
            if (!_hasWatchFailed)
                PluginLog.Warning($"Could not read the games nearby: {ex}");
            _hasWatchFailed = true;
            _nearby = NearbyGames.None;
            StopWatching(Environment.TickCount64 + NearbyIntervalMs);
        }
    }

    /// <param name="nextNearby"> When to look for games again, so that this does not happen all the time without one. </param>
    private void StopWatching(long nextNearby)
    {
        StopWatching();
        _nextNearby = nextNearby;
    }

    private void Watch(NearbyGame game, SlappyBoard board, ChessPosition position)
    {
        var settings = ReadSettings() with { Style = PlayStyle.Normal, ShowsOther = false, GoesForDraw = false };
        var last = _watched is { } watched && watched.Game.Key == game.Key && watched.Board.Round == board.Round ? watched : null;
        if (last != null && last.Position.Key == position.Key && last.Board.MoveCount == board.MoveCount && last.Settings == settings)
        {
            // The table can be moved.
            _watched = last with { Game = game };
            return;
        }

        // A move can also be taken back.
        var earlier = (last?.Earlier ?? []).Where(before => before.MoveCount < board.MoveCount).Append((board.MoveCount, position)).ToArray();
        _watched = new WatchedGame(game, board, position, earlier) { Settings = settings };
        StartWatchSearch(_watched);
    }

    private void StartWatchSearch(WatchedGame watched)
    {
        _watchSearch?.Cancel();
        var search = _watchSearch = new CancellationTokenSource();
        var token = search.Token;
        var memory = _memory ??= new SearchMemory();
        var last = _lastSearch;
        _lastSearch = Task.Run(async () =>
        {
            // The one before ends within a moment, and both would use the same memory.
            await last.ConfigureAwait(false);
            var found = new FoundHint(null, false);
            try
            {
                var (hint, isFromStockfish) = FindHint(watched.Board, [.. watched.Earlier.Select(before => before.Position)], watched.Settings, memory, token);
                found = new FoundHint(hint, isFromStockfish);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not find a move for a game nearby: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (_watchSearch == search && _watched is { } current)
                    _watched = current with { Found = found };
            });
        });
    }

    /// <summary> Shows the hint on the table of the others. </summary>
    private void DrawWatchedOverlay()
    {
        if (_watched is not { Found.Hint: { } hint } watched || !_dellow.Configuration.BoardHintsShowOnBoard || Svc.GameGui.GameUiHidden
            || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51] || Svc.Condition[ConditionFlag.WatchingCutscene]
            || Svc.Condition[ConditionFlag.WatchingCutscene78] || Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent])
            return;

        BoardHintOverlay.Draw(watched.Game.Place, hint, true, null, DellowTheme.Accent);
    }

    private BoardPanel DescribeWatchedPanel(WatchedGame watched)
    {
        var side = watched.Position.Side;
        return watched.Found is not { } found
            ? new BoardPanel($"{watched.Game.Describe(side)} is on", "Thinking...", null, null, [])
            : found.Hint is not { } hint
                ? new BoardPanel($"{watched.Game.Describe(side)} is on", "There is no hint for this move.", null, null, [])
                : new BoardPanel($"Best move for {watched.Game.Describe(side)}: {hint.Title}", string.Empty, hint.Explanation, hint.LastMove, [])
                {
                    Other = watched.Game.Describe(-side)
                };
    }

    private void DrawWatched(WatchedGame watched)
    {
        DrawGameChoice(watched.Game);
        var side = watched.Position.Side;
        var hint = watched.Found?.Hint;
        DellowTheme.DrawTitle(hint == null ? $"{watched.Game.Describe(side)} is on" : $"{BoardHint.GetSideName(side)}: {hint.Title}");
        if (hint == null)
            AlbumUi.DrawMessage(watched.Found == null ? $"Looking for the best move. This takes up to {_dellow.Configuration.BoardHintSeconds:0.#} seconds." : "There is no hint for this move.");
        else
        {
            AlbumUi.DrawMessage($"Best move for {watched.Game.Describe(side)}. {hint.Details}\n{DescribeDepth(hint, watched.Found!.IsFromStockfish)}");
            var chance = side > 0 ? hint.WinChance : 1f - hint.WinChance;
            using (ImRaii.PushColor(ImGuiCol.PlotHistogram, DellowTheme.Accent))
                ImGui.ProgressBar(chance, new Vector2(Math.Min(ImGui.GetContentRegionAvail().X, 200f * ImGuiHelpers.GlobalScale), 0f), $"White's chance: {chance:P0}");
            Im.Tooltip.OnHover("How likely white wins if both sides make about equally many mistakes from now on."u8);
        }

        DrawWatchOption();
        DrawBoardOption();
        DrawPanelOption();
        DrawThinkingTime();
        DrawStockfish();
        // For the last own game.
        _dellow.GameSummaryWindow.DrawButton();
        _dellow.GameHelper.DrawOption();
        BoardPicture.Draw(watched.Position, 1, ImGui.GetContentRegionAvail(), hint == null ? [] : [new BoardPicture.Mark(hint, DellowTheme.Accent)]);
    }

    /// <summary> Which game it is, with a list if there are several. </summary>
    private void DrawGameChoice(NearbyGame current)
    {
        if (_nearby.Games.Count < 2)
        {
            AlbumUi.DrawMessage($"You are watching {current.Title}.");
            return;
        }

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        using var combo = ImRaii.Combo("##NearbyGame", current.Title);
        Im.Tooltip.OnHover("Several games are on near you. Choose which one gets hints."u8);
        if (!combo)
            return;

        if (ImGui.Selectable("Always the nearest game", _chosenGame == null))
            _chosenGame = null;
        foreach (var game in _nearby.Games)
            if (ImGui.Selectable($"{game.Title}, {game.Distance:0} m away##{game.Key}", game.Key == _chosenGame))
                _chosenGame = game.Key;
    }

    private void DrawWatchOption()
    {
        var watches = _dellow.Configuration.BoardHintsWatchOthers;
        if (ImGui.Checkbox("Hints for chess games near me", ref watches))
        {
            _dellow.Configuration.BoardHintsWatchOthers = watches;
            _dellow.Configuration.Save();
            _nextRead = 0;
        }

        Im.Tooltip.OnHover($"While you don't play yourself, this shows the best move in games that others play near you, for whoever is on.\nOnly you see it. {SlappyPlugin.Title} only knows the moves if you are paired with the owner of the board.");
    }

    private void DrawNoGameNearby()
        => AlbumUi.DrawMessage(_hasWatchFailed ? $"Dellow can't read the games nearby in this version of {SlappyPlugin.Title}."
            : _nearby.HasSilentBoard ? $"There is a board near you, but {SlappyPlugin.Title} doesn't know its game. It needs a pair with the owner of the board."
            : "Nobody plays chess near you now.");
}
