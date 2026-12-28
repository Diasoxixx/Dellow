using Dalamud.Plugin.Services;
using Dellow.Services;
using Dellow.Services.BoardGames;
using Dellow.UI.Windows;

namespace Dellow.UI;

/// <summary>
/// One button for all help in Slappy and Grabby. Opens the window for the game that the user sits at, and changes to another one
/// when they sit down somewhere else.
/// </summary>
internal sealed class GameHelper : IDisposable
{
    private const long LookIntervalMs = 500;
    /// <summary> Somebody who only changes the seat is back within this time. </summary>
    private const long LeavingMs = 3_000;

    private readonly Configuration _configuration;
    private readonly BoardHintWindow _boards;
    private readonly (SlappyGame Game, DellowWindow Window)[] _windows;
    private readonly SlappyPlugin _plugin = new();
    private long _nextLook;
    private bool _hasFailed;

    private long _nextWatch;
    /// <summary> What the user played when it was looked at last. </summary>
    private SlappyGame _game;
    private long _lastPlayed;
    /// <summary> The window that was not opened by the user. </summary>
    private SlappyGame _openedAlone;

    public GameHelper(Configuration configuration, BoardHintWindow boards, CardHelperWindow cards, PoolHelperWindow pool, RaceHelperWindow race)
    {
        (_configuration, _boards) = (configuration, boards);
        _windows = [(SlappyGame.Boards, boards), (SlappyGame.Cards, cards), (SlappyGame.Pool, pool), (SlappyGame.Race, race)];
        Svc.Framework.Update += Watch;
    }

    public void Dispose()
        => Svc.Framework.Update -= Watch;

    /// <summary> Opens the window when the user sits down to a game, if they want that. </summary>
    private void Watch(IFramework _)
    {
        if (!_configuration.GameHelperOpensAlone)
        {
            (_game, _openedAlone) = (SlappyGame.None, SlappyGame.None);
            return;
        }

        var now = Environment.TickCount64;
        if (now < _nextWatch)
            return;

        _nextWatch = now + LookIntervalMs;
        var game = FindGame();
        if (game == SlappyGame.None)
        {
            if (_game == SlappyGame.None || now - _lastPlayed < LeavingMs)
                return;

            // What the user has opened stays open.
            if (_openedAlone != SlappyGame.None && _windows.Any(entry => entry.Game == _openedAlone && entry.Window.IsOpen))
                Show(SlappyGame.None);
            (_game, _openedAlone) = (SlappyGame.None, SlappyGame.None);
            return;
        }

        _lastPlayed = now;
        // Only once for each game, so that the window can also be closed.
        if (game == _game)
            return;

        _game = game;
        if (_windows.Any(entry => entry.Game == game && entry.Window.IsOpen))
        {
            // The open window has already changed to this game.
            if (_openedAlone != SlappyGame.None)
                _openedAlone = game;
            return;
        }

        Show(game);
        _openedAlone = game;
    }

    /// <summary> The tick box for it. </summary>
    public void DrawOption()
    {
        var opensAlone = _configuration.GameHelperOpensAlone;
        if (ImGui.Checkbox("Open when I join a game", ref opensAlone))
        {
            _configuration.GameHelperOpensAlone = opensAlone;
            _configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"This help opens by itself when you sit down to a game in {SlappyPlugin.Title}, and closes when you leave.");
    }

    public void Toggle()
    {
        if (_windows.Any(entry => entry.Window.IsOpen))
            Show(SlappyGame.None);
        else if (FindGame() is var game && game != SlappyGame.None)
            Show(game);
        else
            Show(SlappyGame.Boards);
    }

    private void Show(SlappyGame game)
    {
        foreach (var entry in _windows)
            entry.Window.IsOpen = entry.Game == game;
    }

    /// <summary> Called by the windows while they are open. </summary>
    public void Follow()
    {
        var now = Environment.TickCount64;
        // Several are only open if the user wanted that.
        if (now < _nextLook || !_boards.IsDeveloper || _windows.Count(entry => entry.Window.IsOpen) != 1)
            return;

        _nextLook = now + LookIntervalMs;
        var game = FindGame();
        if (game != SlappyGame.None)
            Show(game);
    }

    private SlappyGame FindGame()
    {
        if (!SlappyPlugin.IsAvailable || _plugin.Find() is not { } plugin)
            return SlappyGame.None;

        try
        {
            return SlappyBoardReader.FindGame(plugin, !_boards.IsDeveloper);
        }
        catch (Exception ex)
        {
            // The windows say themselves that they can't read this version.
            if (!_hasFailed)
                PluginLog.Warning($"Could not find out which game is played: {ex}");
            _hasFailed = true;
            return SlappyGame.None;
        }
    }
}
