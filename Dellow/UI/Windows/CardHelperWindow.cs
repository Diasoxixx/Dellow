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
    /// <summary> The colors of the other plugin, so that both look like they belong together. </summary>
    private static readonly Vector4 MarkColor = new(1f, 0.8f, 0.5f, 1f);
    private static readonly Vector4 GoodColor = new(0.62f, 0.95f, 0.66f, 1f);
    private static readonly Vector4 BadColor = new(1f, 0.55f, 0.46f, 1f);
    private static readonly Vector4 ButtonColor = new(0.1f, 0.1f, 0.12f, 0.9f);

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
    private bool _hasMarkFailed;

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

        _dellow.GameHelper.Follow();
        Look();
        DrawMark();
    }

    private void Look()
    {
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
        DrawHelp();
        _dellow.GameHelper.DrawOption();
    }

    private void DrawHelp()
    {
        if (_problem != null)
        {
            AlbumUi.DrawMessage(_problem);
            return;
        }

        if (_hasFailed)
        {
            AlbumUi.DrawMessage("Dellow could not work this out. The log says why.");
            return;
        }

        switch (_table)
        {
            case { Blackjack: { } spot }:
                DrawBlackjack(spot);
                DrawOptions(CardWords.BlackjackRules);
                break;
            case { Poker: { } spot }:
                DrawPoker(spot);
                DrawOptions(CardWords.PokerRules);
                break;
            case { Insurance: { } spot }:
                DrawPress(spot.IsGood ? "Insure" : "No thanks");
                DrawText(spot.IsGood
                    ? $"So many small cards are open that the dealer has a blackjack in {100 * spot.Chance:0} of 100 rounds. The insurance is worth it from 34 on."
                    : $"The dealer has a blackjack in only {100 * spot.Chance:0} of 100 rounds. The insurance is worth it from 34 on.");
                DrawOptions(CardWords.BlackjackRules);
                break;
            case { State: CardTableState.BlackjackBets }:
                DrawBlackjackBets(_table.Rules);
                DrawOptions(CardWords.BlackjackRules);
                break;
            default:
                AlbumUi.DrawMessage(_table.State switch
                {
                    CardTableState.Dealer => "You are the dealer. There is nothing to decide.",
                    CardTableState.Waiting => "Nothing to do for you now. Wait until it is your turn.",
                    _ => $"Sit down to chess, checkers, blackjack, poker, pool or a race in {SlappyPlugin.Title}. Dellow then tells you what to press."
                });
                break;
        }
    }

    private void DrawBlackjack(BlackjackSpot spot)
    {
        var (total, isSoft) = BlackjackSolver.Count(spot.Hand);
        if (_blackjack is not { } advice)
        {
            DellowTheme.DrawTitle("One moment...");
            return;
        }

        DrawPress(CardWords.ButtonOf(advice.Moves[0].Move));
        DrawText(CardWords.WhyOf(spot, advice));
        ImGui.Spacing();
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
            DrawText($"You have {(isSoft && total < 21 ? $"{total - 10} or {total}" : total)}. The dealer shows {CardTable.NameOf(spot.DealerCard)}. {CardWords.OutlookOf(advice)}");
        if (!_dellow.Configuration.CardHelperShowsNumbers)
            return;

        ImGui.Spacing();
        ImGui.TextUnformatted("On average, for a bet of 100:");
        using var table = ImRaii.Table("##Moves", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
        if (!table)
            return;

        foreach (var (move, value) in advice.Moves)
            DrawRow(CardWords.ButtonOf(move), $"{100 * value:+0.0;-0.0;0.0}");
    }

    private void DrawBlackjackBets(BlackjackRules rules)
    {
        DrawPress("Bet");
        var edge = 100 * BlackjackSolver.EdgeOf(rules);
        DrawText(CardWords.BetOf(edge));
        if (!_dellow.Configuration.CardHelperShowsNumbers)
            return;

        ImGui.Spacing();
        DrawText($"With the rules of this table you {(edge > 0 ? "win" : "lose")} {Math.Abs(edge):0.0} for every 100 you bet on average, if you always make the best move and can pay to double and split.");
    }

    private void DrawPoker(PokerSpot spot)
    {
        if (_poker is not { } advice)
        {
            DellowTheme.DrawTitle("One moment...");
            return;
        }

        if (_table.IsOwnTurn)
        {
            DrawPress(CardWords.ButtonOf(spot, advice.Options[0]));
            DrawText(CardWords.WhyOf(spot, advice));
        }
        else
        {
            DellowTheme.DrawTitle("Wait for your turn");
        }

        ImGui.Spacing();
        DrawChance(advice.Share, spot.Opponents.Length);
        if (spot.Opponents is [var other] && CardWords.StyleOf(other.Habits) is { Length: > 0 } style)
            DrawText(style);
        if (!_dellow.Configuration.CardHelperShowsNumbers)
            return;

        if (_table.IsOwnTurn)
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("On average from now on:");
            Im.Tooltip.OnHover("What each move wins or loses. What you have already paid is not counted, so folding is 0.\nAgainst several others, a raise has to be clearly better to come first, because they can raise again."u8);
            using var table = ImRaii.Table("##Options", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
            if (table)
                foreach (var option in advice.Options)
                    DrawRow(CardWords.ButtonOf(spot, option), $"{option.Value:+#,0;-#,0;0}");
        }

        if (spot.Board.Length == 5)
            return;

        ImGui.Spacing();
        ImGui.TextUnformatted("What you have at the end:");
        using var kinds = ImRaii.Table("##Kinds", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
        if (!kinds)
            return;

        for (var kind = advice.Kinds.Length - 1; kind >= 0; kind--)
            if (advice.Kinds[kind] >= 0.0005)
                DrawRow(PokerHand.NameOf((PokerHandKind)kind), $"{advice.Kinds[kind]:P1}");
    }

    /// <summary> The button to press, looking like the one in the other plugin. </summary>
    private static void DrawPress(string button)
    {
        var padding = new Vector2(16, 7) * ImGuiHelpers.GlobalScale;
        var press = DellowTheme.GetTitleSize("Press");
        var text = DellowTheme.GetTitleSize(button);
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        // A long one gets its own line in a narrow window.
        var isWide = press.X + text.X + 3 * padding.X <= ImGui.GetContentRegionAvail().X;
        var min = start + (isWide ? new Vector2(press.X + padding.X, 0) : new Vector2(0, press.Y + padding.Y / 2));
        var max = min + text + 2 * padding;
        draw.AddRectFilled(min, max, ImGui.GetColorU32(ButtonColor), 6 * ImGuiHelpers.GlobalScale);
        draw.AddRect(min, max, ImGui.GetColorU32(MarkColor), 6 * ImGuiHelpers.GlobalScale, ImDrawFlags.None, 1.5f * ImGuiHelpers.GlobalScale);
        ImGui.SetCursorScreenPos(start + new Vector2(0, isWide ? padding.Y : 0));
        DellowTheme.DrawTitle("Press");
        ImGui.SetCursorScreenPos(min + padding);
        using (ImRaii.PushColor(ImGuiCol.Text, MarkColor))
            DellowTheme.DrawTitle(button);
        ImGui.SetCursorScreenPos(new Vector2(start.X, max.Y));
        ImGui.Dummy(new Vector2(1, padding.Y / 2));
    }

    private static void DrawChance(double share, int others)
    {
        ImGui.TextUnformatted($"You win about {100 * share:0} of 100 times");
        const string tip = "If everybody stays in until the end. Dellow does not know the cards of the others. It guesses them from how they bet in this hand,\nand remembers how often each of them raises and folds until the game closes.";
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tip);

        // With this chance, everybody would be equally good.
        var equal = 1f / (others + 1);
        var color = share > 1.25 * equal ? GoodColor : share < 0.75 * equal ? BadColor : MarkColor;
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 8 * ImGuiHelpers.GlobalScale);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(DellowTheme.Control), size.Y / 2);
        draw.AddRectFilled(start, start + size with { X = Math.Max(size.Y, size.X * (float)share) }, ImGui.GetColorU32(color), size.Y / 2);
        ImGui.Dummy(size);
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
            DrawText(share > 1.25 * equal ? "Better than the others, probably." : share < 0.75 * equal ? "Worse than the others, probably." : "About as good as the others.");
    }

    private void DrawOptions(string rules)
    {
        ImGui.Spacing();
        ImGui.Separator();
        var marks = _dellow.Configuration.CardHelperMarksButtons;
        if (ImGui.Checkbox("Mark the button on the table", ref marks))
        {
            _dellow.Configuration.CardHelperMarksButtons = marks;
            _dellow.Configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Shows on the buttons of {SlappyPlugin.Title} which one to press.");
        var numbers = _dellow.Configuration.CardHelperShowsNumbers;
        if (ImGui.Checkbox("Show the numbers", ref numbers))
        {
            _dellow.Configuration.CardHelperShowsNumbers = numbers;
            _dellow.Configuration.Save();
        }

        if (ImGui.CollapsingHeader("How to play"))
            DrawText(rules);
    }

    /// <summary> Points at the button on the screen. The mouse goes through it. </summary>
    private void DrawMark()
    {
        if (!_dellow.Configuration.CardHelperMarksButtons || !_table.IsOwnTurn || _problem != null || Svc.ClientState.IsGPosing || Svc.GameGui.GameUiHidden
            || _plugin.Current is not { } plugin)
            return;

        SlappyMark? found;
        try
        {
            found = (_table, _blackjack, _poker) switch
            {
                ({ Blackjack: { } spot }, { } advice, _) when SlappyCardReader.ReadControls(plugin) is { } controls
                    => SlappyButtons.FindBlackjack(controls, spot.Hand.Length, advice.Moves[0].Move),
                ({ Insurance: { } spot }, _, _) when SlappyCardReader.ReadControls(plugin) is { } controls
                    => SlappyButtons.FindInsurance(controls, spot.IsGood),
                ({ Poker: { } spot }, _, { } advice) when SlappyCardReader.ReadControls(plugin) is { } controls
                    => SlappyButtons.FindPoker(controls, spot, advice.Options[0]),
                _ => null
            };
        }
        catch (Exception ex)
        {
            if (!_hasMarkFailed)
                PluginLog.Warning($"Could not find the buttons of the card table: {ex}");
            _hasMarkFailed = true;
            return;
        }

        if (found is not { } mark)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var draw = ImGui.GetForegroundDrawList();
        // Breathes slowly, so that it is noticed.
        var glow = 0.5f + 0.5f * MathF.Sin(Environment.TickCount64 % 1_200 / 1_200f * MathF.Tau);
        var half = mark.Size / 2 + new Vector2(3 * scale);
        for (var ring = 3; ring >= 1; ring--)
        {
            var wider = new Vector2(ring * 2.5f * scale);
            draw.AddRect(mark.Center - half - wider, mark.Center + half + wider, ImGui.GetColorU32(MarkColor with { W = glow * 0.35f / ring }), 8 * scale, ImDrawFlags.None, 3 * scale);
        }

        draw.AddRect(mark.Center - half, mark.Center + half, ImGui.GetColorU32(MarkColor), 7 * scale, ImDrawFlags.None, 2.5f * scale);

        // Below all buttons, so that it covers none of them.
        var padding = new Vector2(8, 4) * scale;
        var textSize = ImGui.CalcTextSize(mark.Text);
        var top = new Vector2(mark.Center.X, mark.LabelTop + 10 * scale);
        var min = top - new Vector2(textSize.X / 2 + padding.X, 0);
        draw.AddTriangleFilled(top - new Vector2(0, 7 * scale), top + new Vector2(7 * scale, 1), top + new Vector2(-7 * scale, 1), ImGui.GetColorU32(MarkColor));
        draw.AddRectFilled(min, min + textSize + 2 * padding, ImGui.GetColorU32(MarkColor), 5 * scale);
        draw.AddText(min + padding, ImGui.GetColorU32(ButtonColor with { W = 1 }), mark.Text);
    }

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
