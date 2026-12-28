using System.Threading;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.CardGames;

namespace Dellow.UI.Windows;

/// <summary>
/// Shows the best move in blackjack and poker with the plugin Slappy and Grabby, from the cards that the user can see.
/// Only opens for the developer.
/// </summary>
public sealed class CardHelperWindow : DellowWindow, IDisposable
{
    private const long ReadIntervalMs = 100;

    private readonly Dellow _dellow;
    private readonly SlappyPlugin _plugin = new();
    private long _nextRead;
    private CardTable _table = new(CardTableState.NoTable);
    private string? _problem;

    private CancellationTokenSource? _search;
    private string _searchedKey = string.Empty;
    private BlackjackAdvice? _blackjack;
    private PokerAdvice? _poker;
    /// <summary> How the others play. Forgotten when the plugin closes. </summary>
    private readonly PokerMemory _memory = new();
    private bool _hasFailed;

    internal CardHelperWindow(Dellow dellow)
        : base("Dellow Card Helper")
    {
        _dellow = dellow;
        Size = new Vector2(320, 380);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(220, 120),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    public void Dispose()
        => StopSearch();

    public override void OnClose()
    {
        StopSearch();
        _table = new CardTable(CardTableState.NoTable);
        _problem = null;
        _memory.Pause();
        _nextRead = 0;
        _plugin.Forget();
    }

    /// <summary> Also goes on while the window is folded up. </summary>
    public override void Update()
    {
        if (!_dellow.BoardHintWindow.IsDeveloper)
        {
            IsOpen = false;
            return;
        }

        var now = Environment.TickCount64;
        if (now < _nextRead)
            return;

        _nextRead = now + ReadIntervalMs;
        ReadTable();
        var key = _table.Blackjack?.Key ?? _table.Poker?.Key ?? string.Empty;
        if (key == _searchedKey)
            return;

        StopSearch();
        if (key.Length > 0)
            StartSearch(key, _table);
    }

    private void ReadTable()
    {
        try
        {
            if (!SlappyPlugin.IsAvailable)
                Fail($"This needs the plugin {SlappyPlugin.Title}. It is not installed or turned off.");
            else if (_plugin.Find() is not { } plugin)
                Fail($"{SlappyPlugin.Title} is still starting.");
            else
                (_table, _problem) = (SlappyCardReader.Read(plugin, _memory), null);
        }
        catch (Exception ex)
        {
            var problem = $"Dellow can't read the card tables of this version of {SlappyPlugin.Title}.";
            if (_problem != problem)
                PluginLog.Warning($"Could not read the card table: {ex}");
            Fail(problem);
        }
    }

    private void Fail(string problem)
        => (_table, _problem) = (new CardTable(CardTableState.NoTable), problem);

    private void StopSearch()
    {
        _search?.Cancel();
        _search = null;
        _searchedKey = string.Empty;
        (_blackjack, _poker, _hasFailed) = (null, null, false);
    }

    private void StartSearch(string key, CardTable table)
    {
        _searchedKey = key;
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        _dellow.ExecuteBackgroundTask(() =>
        {
            BlackjackAdvice? blackjack = null;
            PokerAdvice? poker = null;
            try
            {
                if (table.Blackjack is { } blackjackSpot)
                    blackjack = BlackjackSolver.Solve(blackjackSpot, token);
                else if (table.Poker is { } pokerSpot)
                    poker = PokerSolver.Solve(pokerSpot, token);
            }
            catch (OperationCanceledException)
            {
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not work out the cards {key}: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                // The table has changed in the meantime.
                if (_search != search)
                    return;

                (_blackjack, _poker) = (blackjack, poker);
                _hasFailed = blackjack == null && poker == null;
            });
            return Task.CompletedTask;
        });
    }

    public override void Draw()
    {
        if (_problem != null)
            AlbumUi.DrawMessage(_problem);
        else if (_hasFailed)
            AlbumUi.DrawMessage("Dellow could not work this out. The log says why.");
        else if (_table.Blackjack is { } blackjack)
            DrawBlackjack(blackjack);
        else if (_table.Poker is { } poker)
            DrawPoker(poker);
        else if (_table.State == CardTableState.BlackjackBets)
            DrawBlackjackBets(_table.Rules);
        else
            AlbumUi.DrawMessage(_table.State switch
            {
                CardTableState.Dealer => "You are the dealer. There is nothing to decide.",
                CardTableState.Waiting => "The help comes when you have your cards and can decide something.",
                _ => $"Sit down to blackjack or poker in {SlappyPlugin.Title}, and the best move is shown here."
            });
    }

    private void DrawBlackjack(BlackjackSpot spot)
    {
        if (_blackjack is not { } advice)
        {
            DellowTheme.DrawTitle("Thinking...");
            return;
        }

        DellowTheme.DrawTitle(advice.Moves[0].Move.ToString());
        var (total, isSoft) = BlackjackSolver.Count(spot.Hand);
        DrawText($"You have {(isSoft ? "a soft " : string.Empty)}{total}. The dealer shows the {CardTable.NameOf(spot.DealerCard)} and goes over 21 in {advice.DealerBust:P0} of all cases.");
        ImGui.Spacing();
        ImGui.TextUnformatted("Average for a bet of 100:");
        using var table = ImRaii.Table("##Moves", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
        if (!table)
            return;

        foreach (var (move, value) in advice.Moves)
            DrawRow(move.ToString(), $"{100 * value:+0.0;-0.0;0.0}");
    }

    private static void DrawBlackjackBets(BlackjackRules rules)
    {
        var edge = 100 * BlackjackSolver.EdgeOf(rules);
        DellowTheme.DrawTitle(edge > 0 ? "A good table" : "Bet little here");
        DrawText($"With the rules of this table you {(edge > 0 ? "win" : "lose")} {Math.Abs(edge):0.0} for every 100 you bet on average, if you always make the best move and can pay to double and split.");
        DrawText("The cards are new in every round, so no round is better than another. You can still lose many times in a row.");
    }

    private void DrawPoker(PokerSpot spot)
    {
        if (_poker is not { } advice)
        {
            DellowTheme.DrawTitle("Thinking...");
            return;
        }

        DellowTheme.DrawTitle(_table.IsOwnTurn ? NameOf(spot, advice.Options[0]) : "Not your turn");
        DrawText($"You win {advice.Share:P0} of the pot on average against {spot.Opponents.Length} other{(spot.Opponents.Length == 1 ? string.Empty : "s")}.");
        Im.Tooltip.OnHover("If everybody stays in until the end. Dellow does not know the cards of the others. It guesses them from how they bet in this hand,\nand remembers how often each of them raises and folds until the game closes."u8);
        DrawText($"You have now: {PokerHand.NameOf(advice.Current)}");
        if (_table.IsOwnTurn)
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("Average from now on:");
            Im.Tooltip.OnHover("What each move wins or loses. What you have already paid is not counted, so folding is 0.\nA raise has to be clearly better to come first, because the others can raise again."u8);
            using var table = ImRaii.Table("##Options", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
            if (table)
                foreach (var option in advice.Options)
                    DrawRow(NameOf(spot, option), $"{option.Value:+#,0;-#,0;0}");
        }

        if (spot.Board.Length == 5)
            return;

        ImGui.Spacing();
        ImGui.TextUnformatted("At the end you have:");
        using var kinds = ImRaii.Table("##Kinds", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
        if (!kinds)
            return;

        for (var kind = advice.Kinds.Length - 1; kind >= 0; kind--)
            if (advice.Kinds[kind] >= 0.0005)
                DrawRow(PokerHand.NameOf((PokerHandKind)kind), $"{advice.Kinds[kind]:P1}");
    }

    private static string NameOf(PokerSpot spot, PokerOption option)
        => option.Move switch
        {
            PokerMove.Raise when option.To == spot.MostRaise => "All in",
            PokerMove.Raise when spot.HighestBet == 0 => $"Bet {option.To:N0}",
            PokerMove.Raise => $"Raise to {option.To:N0}",
            PokerMove.Call => $"Call {spot.ToCall:N0}",
            var move => move.ToString()
        };

    private static void DrawText(string text)
    {
        // Unlike with TextWrapped, a percent sign in the text stays what it is.
        using var _ = ImRaii.TextWrapPos(0f);
        ImGui.TextUnformatted(text);
    }

    private static void DrawRow(string name, string value)
    {
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(name);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }
}
