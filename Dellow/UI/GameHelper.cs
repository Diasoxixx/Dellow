using Dellow.Services;
using Dellow.Services.BoardGames;
using Dellow.UI.Windows;

namespace Dellow.UI;

/// <summary>
/// One button for all help in Slappy and Grabby. Opens the window for the game that the user sits at, and changes to the other one
/// when they sit down somewhere else.
/// </summary>
internal sealed class GameHelper(BoardHintWindow boards, CardHelperWindow cards)
{
    private const long LookIntervalMs = 500;

    private readonly SlappyPlugin _plugin = new();
    private long _nextLook;
    private bool _hasFailed;

    private bool IsOpen
        => boards.IsOpen || cards.IsOpen;

    public void Toggle()
    {
        if (IsOpen)
        {
            (boards.IsOpen, cards.IsOpen) = (false, false);
            return;
        }

        if (FindGame() == SlappyGame.Cards)
            cards.IsOpen = true;
        else
            boards.IsOpen = true;
    }

    /// <summary> Called by the windows while they are open. </summary>
    public void Follow()
    {
        var now = Environment.TickCount64;
        // Both are only open if the user wanted that.
        if (now < _nextLook || !boards.IsDeveloper || boards.IsOpen == cards.IsOpen)
            return;

        _nextLook = now + LookIntervalMs;
        var game = FindGame();
        if (game != SlappyGame.None)
            (boards.IsOpen, cards.IsOpen) = (game == SlappyGame.Boards, game == SlappyGame.Cards);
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
