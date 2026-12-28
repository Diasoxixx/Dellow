using System.Threading;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.PoolGames;

namespace Dellow.UI.Windows;

/// <summary>
/// Finds the best shot in pool with the plugin Slappy and Grabby, shows on the table where the balls will roll, and takes the shot
/// after one click. Only opens for the developer.
/// </summary>
public sealed class PoolHelperWindow : DellowWindow, IDisposable
{
    private const long ReadIntervalMs = 100;
    /// <summary> Everybody can see for a moment how the balls lie before the next shot. </summary>
    private const long ShortestTurnMs = 1_500;
    private static readonly TimeSpan ThinkingTime = TimeSpan.FromSeconds(2.5);
    private static readonly Vector4 MarkColor = new(1f, 0.8f, 0.5f, 1f);
    private static readonly Vector4 ButtonColor = new(0.1f, 0.1f, 0.12f, 0.9f);

    /// <summary> The white ball, then the balls from 1 to 8. The striped ones have the colors of 1 to 7 again. </summary>
    private static readonly (string Name, Vector4 Color)[] Balls =
    [
        ("white", new Vector4(1f, 1f, 1f, 1f)),
        ("yellow", new Vector4(1f, 0.82f, 0.2f, 1f)),
        ("blue", new Vector4(0.35f, 0.55f, 1f, 1f)),
        ("red", new Vector4(1f, 0.35f, 0.3f, 1f)),
        ("purple", new Vector4(0.72f, 0.45f, 1f, 1f)),
        ("orange", new Vector4(1f, 0.58f, 0.2f, 1f)),
        ("green", new Vector4(0.35f, 0.85f, 0.45f, 1f)),
        ("dark red", new Vector4(0.8f, 0.3f, 0.35f, 1f)),
        ("black", new Vector4(0.25f, 0.25f, 0.28f, 1f))
    ];

    private readonly Dellow _dellow;
    private readonly SlappyPlugin _plugin = new();
    private long _nextRead;
    private PoolTable _table = new(PoolTableState.NoTable);
    private string? _problem;

    private CancellationTokenSource? _search;
    private string _searchedKey = string.Empty;
    private long _turnStart;
    private PoolAdvice? _advice;
    private bool _hasFailed;
    /// <summary> Whether Dellow takes the shots. Always off when the window opens, so that it never plays unexpectedly. </summary>
    private bool _playsAlone;
    private bool _hasPlayed;
    private bool _haveLinesFailed;

    internal PoolHelperWindow(Dellow dellow)
        : base("Dellow Pool Helper")
    {
        _dellow = dellow;
        Size = new Vector2(320, 260);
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
        _table = new PoolTable(PoolTableState.NoTable);
        _problem = null;
        _playsAlone = false;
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
        var now = Environment.TickCount64;
        if (now >= _nextRead)
        {
            _nextRead = now + ReadIntervalMs;
            Look();
            if (_playsAlone && !_hasPlayed && now - _turnStart >= ShortestTurnMs)
                Shoot();
        }

        DrawLines();
    }

    private void Look()
    {
        ReadTable();
        // The cue still moves. The shot is shown until the balls roll.
        if (_table.State == PoolTableState.Shooting || _table.Key == _searchedKey)
            return;

        StopSearch();
        if (_table is { State: PoolTableState.OwnTurn, Layout: { } layout })
            StartSearch(_table.Key, layout);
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
                (_table, _problem) = (SlappyPoolReader.Read(plugin), null);
        }
        catch (Exception ex)
        {
            var problem = $"Dellow can't read the pool tables of this version of {SlappyPlugin.Title}.";
            if (_problem != problem)
                PluginLog.Warning($"Could not read the pool table: {ex}");
            Fail(problem);
        }
    }

    private void Fail(string problem)
        => (_table, _problem) = (new PoolTable(PoolTableState.NoTable), problem);

    private void StopSearch()
    {
        _search?.Cancel();
        _search = null;
        _searchedKey = string.Empty;
        (_advice, _hasFailed, _hasPlayed) = (null, false, false);
    }

    private void StartSearch(string key, PoolLayout layout)
    {
        _searchedKey = key;
        _turnStart = Environment.TickCount64;
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        // The game itself needs the rest.
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        _dellow.ExecuteBackgroundTask(() =>
        {
            PoolAdvice? advice = null;
            try
            {
                advice = PoolSolver.Solve(new SlappyPoolRules(layout.Source), layout, ThinkingTime, threads, token);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not find a shot: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (_search == search)
                    (_advice, _hasFailed) = (advice, advice == null);
            });
            return Task.CompletedTask;
        });
    }

    /// <summary> Does nothing if there is no shot yet, or if the table has changed. </summary>
    private void Shoot()
    {
        if (_advice is not { } advice || _table.State != PoolTableState.OwnTurn || _plugin.Current is not { } plugin)
            return;

        try
        {
            _hasPlayed = SlappyPoolReader.Shoot(plugin, _searchedKey, advice);
        }
        catch (Exception ex)
        {
            _playsAlone = false;
            PluginLog.Warning($"Could not take the shot: {ex}");
            Notify.Error($"Dellow can't take shots in this version of {SlappyPlugin.Title}.");
        }
    }

    public override void Draw()
    {
        if (_problem != null)
        {
            AlbumUi.DrawMessage(_problem);
            return;
        }

        switch (_table.State)
        {
            case PoolTableState.NoTable:
                AlbumUi.DrawMessage($"Join a game at a pool table of {SlappyPlugin.Title}. Dellow then finds the best shot, and takes it for you with one click.");
                return;
            case PoolTableState.Over:
                AlbumUi.DrawMessage("The game is over. The next shot comes with the next game.");
                break;
            case PoolTableState.Waiting:
                DellowTheme.DrawTitle("Wait for your turn");
                break;
            default:
                DrawShot();
                break;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Checkbox("Play for me", ref _playsAlone);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Dellow takes every shot by itself when it is your turn, until you untick this or close the window.");
        var lines = _dellow.Configuration.PoolHelperShowsLines;
        if (ImGui.Checkbox("Show the shot on the table", ref lines))
        {
            _dellow.Configuration.PoolHelperShowsLines = lines;
            _dellow.Configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Draws where the white ball will roll, and the balls that go in.");
    }

    private void DrawShot()
    {
        if (_advice is not { } advice)
        {
            DellowTheme.DrawTitle(_hasFailed ? "No shot found" : "One moment...");
            if (_hasFailed)
                DrawText("Take this one yourself. The next turn is looked at again.");
            return;
        }

        DrawText(DescribeResult(advice));
        ImGui.Spacing();
        if (_table.State == PoolTableState.Shooting)
        {
            DellowTheme.DrawTitle("Here it goes...");
            DrawText("Your character walks to the right place and hits the ball. A click on the table stops it.");
        }
        else if (DrawButton("Take the shot"))
        {
            Shoot();
        }

        ImGui.Spacing();
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
            DrawText(DescribePlan(advice));
        if (_table.IsDrunk)
            DrawText("Your character is drunk and can't aim well. The ball may go somewhere else.");
    }

    private static string DescribeResult(PoolAdvice advice)
    {
        var names = advice.Result.Potted.Where(potted => potted.Ball != 0).Select(potted => NameOf(potted.Ball)).ToArray();
        var goesIn = names.Length switch
        {
            0 => string.Empty,
            1 => $"The {names[0]} ball goes in.",
            _ => $"The {string.Join(", ", names[..^1])} and {names[^1]} balls go in."
        };
        return advice.Result.End switch
        {
            PoolEnd.Won => $"{goesIn} You win!",
            PoolEnd.GoesOn or PoolEnd.Cleared => goesIn,
            PoolEnd.Passes => "Nothing can go in now. This shot makes it hard for the others.",
            _ => "There is no good shot here. This is the best of the bad ones."
        };
    }

    private static string DescribePlan(PoolAdvice advice)
    {
        var more = advice.Planned - 1;
        return advice.Result.End switch
        {
            PoolEnd.GoesOn when advice.Wins && more > 0 => $"After that, {(more == 1 ? "one more shot" : $"{more} more shots")} and {(advice.Result.After.Target == PoolTarget.Everything ? "the table is empty" : "you win")}.",
            PoolEnd.GoesOn => "Then it is your turn again.",
            PoolEnd.Passes or PoolEnd.Foul => "Then it is their turn.",
            _ => string.Empty
        };
    }

    private static string NameOf(int ball)
        => ball > PoolLayout.Black ? $"striped {Balls[ball - PoolLayout.Black].Name}" : Balls[ball].Name;

    private static Vector4 ColorOf(int ball)
        => Balls[ball > PoolLayout.Black ? ball - PoolLayout.Black : ball].Color;

    /// <summary> As wide as the window, and glowing, so that nobody has to look for it. </summary>
    private static bool DrawButton(string text)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var textSize = DellowTheme.GetTitleSize(text);
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(Math.Max(ImGui.GetContentRegionAvail().X, textSize.X + 16 * scale), textSize.Y + 20 * scale);
        var isPressed = ImGui.InvisibleButton("##Shoot", size);
        var isHovered = ImGui.IsItemHovered();
        var end = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var glow = 0.5f + 0.5f * MathF.Sin(Environment.TickCount64 % 1_200 / 1_200f * MathF.Tau);
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(isHovered ? MarkColor : ButtonColor), 6 * scale);
        draw.AddRect(start, start + size, ImGui.GetColorU32(MarkColor with { W = 0.55f + 0.45f * glow }), 6 * scale, ImDrawFlags.None, 2.5f * scale);
        ImGui.SetCursorScreenPos(start + (size - textSize) / 2);
        using (ImRaii.PushColor(ImGuiCol.Text, isHovered ? ButtonColor with { W = 1f } : MarkColor))
            DellowTheme.DrawTitle(text);
        ImGui.SetCursorScreenPos(end);
        return isPressed;
    }

    /// <summary> Draws on the table itself where the balls will roll. The mouse goes through it. </summary>
    private void DrawLines()
    {
        if (!_dellow.Configuration.PoolHelperShowsLines || _advice is not { } advice || _problem != null || Svc.ClientState.IsGPosing
            || _table.State is not (PoolTableState.OwnTurn or PoolTableState.Shooting) || _plugin.Current is not { } plugin)
            return;

        PoolPlace place;
        try
        {
            if (SlappyPoolReader.ReadPlace(plugin) is not { } found)
                return;
            place = found;
        }
        catch (Exception ex)
        {
            if (!_haveLinesFailed)
                PluginLog.Warning($"Could not find the place of the pool table: {ex}");
            _haveLinesFailed = true;
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var draw = ImGui.GetBackgroundDrawList();
        var paths = advice.Result.Paths;
        foreach (var potted in advice.Result.Potted.Where(potted => potted.Ball != 0).DistinctBy(potted => potted.Ball))
        {
            DrawPath(potted.Ball, 3.5f * scale);
            if (paths[potted.Ball] is [.., var last])
                DrawRing(last, 1.5f, ColorOf(potted.Ball));
        }

        DrawPath(0, 2.5f * scale);
        if (paths[0] is not [var first, .., var stop])
            return;

        DrawRing(stop, 1f, ColorOf(0));
        if (!advice.PutsWhite)
            return;

        DrawRing(first, 1.4f, MarkColor);
        if (ToScreen(first) is { } spot)
        {
            const string text = "White ball here";
            var at = spot + new Vector2(-ImGui.CalcTextSize(text).X / 2, 14 * scale);
            draw.AddText(at + new Vector2(scale), ImGui.GetColorU32(ButtonColor with { W = 1f }), text);
            draw.AddText(at, ImGui.GetColorU32(MarkColor), text);
        }

        return;

        Vector2? ToScreen(PoolPoint point)
            => Svc.GameGui.WorldToScreen(place.ToWorld(point.X, point.Y, (float)PoolLayout.Radius), out var screen) ? screen : null;

        void DrawPath(int ball, float thickness)
        {
            Vector2? before = null;
            foreach (var point in paths[ball])
            {
                var now = ToScreen(point);
                if (before is { } from && now is { } to)
                {
                    draw.AddLine(from, to, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.5f)), thickness + 2 * scale);
                    draw.AddLine(from, to, ImGui.GetColorU32(ColorOf(ball)), thickness);
                }

                before = now;
            }
        }

        void DrawRing(PoolPoint point, float size, Vector4 color)
        {
            const int corners = 20;
            Vector2? before = null;
            for (var corner = 0; corner <= corners; corner++)
            {
                var (sin, cos) = MathF.SinCos(corner * MathF.Tau / corners);
                var radius = (float)PoolLayout.Radius * size;
                var now = ToScreen(point with { X = point.X + radius * cos, Y = point.Y + radius * sin });
                if (before is { } from && now is { } to)
                    draw.AddLine(from, to, ImGui.GetColorU32(color), 2.5f * scale);
                before = now;
            }
        }
    }

    private static void DrawText(string text)
    {
        using var _ = ImRaii.TextWrapPos(0f);
        ImGui.TextUnformatted(text);
    }
}
