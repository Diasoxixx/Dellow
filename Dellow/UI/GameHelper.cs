using Dellow.Services;
using Dellow.Services.BoardGames;
using Dellow.UI.Windows;

namespace Dellow.UI;

/// <summary>
/// One button for all help in Slappy and Grabby. Opens the window for the game that the user sits at, and changes to another one
/// when they sit down somewhere else.
/// </summary>
internal sealed class GameHelper(BoardHintWindow boards, CardHelperWindow cards, PoolHelperWindow pool, RaceHelperWindow race)
{
    private const long LookIntervalMs = 500;

    private readonly (SlappyGame Game, DellowWindow Window)[] _windows =
    [
        (SlappyGame.Boards, boards), (SlappyGame.Cards, cards), (SlappyGame.Pool, pool), (SlappyGame.Race, race)
    ];
    private readonly SlappyPlugin _plugin = new();
    private long _nextLook;
    private bool _hasFailed;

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
        if (now < _nextLook || !boards.IsDeveloper || _windows.Count(entry => entry.Window.IsOpen) != 1)
            return;

        _nextLook = now + LookIntervalMs;
        var game = FindGame();
        if (game != SlappyGame.None)
            Show(game);
    }

    private SlappyGame FindGame()
    {
        if (!boards.IsDeveloper || !SlappyPlugin.IsAvailable || _plugin.Find() is not { } plugin)
            return SlappyGame.None;

        try
        {
            return SlappyBoardReader.FindGame(plugin);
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
