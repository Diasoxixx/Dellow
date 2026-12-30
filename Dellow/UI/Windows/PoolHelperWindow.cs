using System.Threading;
using Dalamud.Game.ClientState.Keys;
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
    private static readonly Vector4 GoodColor = new(0.62f, 0.95f, 0.66f, 1f);
    /// <summary> So close to the right strength is good enough. </summary>
    private const float StrengthTolerance = 0.02f;
    /// <summary> The same for the direction, in degrees. </summary>
    private const double AimTolerance = 0.12;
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
    private float _strength;
    private PoolAim _aim;
    private PoolAimZone _zone;
    private PoolHit _hit = new(0, default, []);
    private int _turn;
    private bool _isAimCorrected;
    private bool _hasFailed;
    /// <summary> Whether Dellow takes the shots. Always off when the window opens, so that it never plays unexpectedly. </summary>
    private bool _playsAlone;
    private bool _hasPlayed;
    private bool _haveLinesFailed;
    private bool _hasAimFailed;
    private bool _hasCorrectionFailed;

    /// <summary> A key that is held down comes again and again. </summary>
    private const long KeyPauseMs = 800;
    private long _nextKey;
    private bool _picksKey;
    /// <summary> Whether the key was pressed for this turn. The shot may not be found yet. </summary>
    private bool _wantsShot;

    internal PoolHelperWindow(Dellow dellow)
        : base("Dellow Pool Helper")
    {
        _dellow = dellow;
        Size = new Vector2(320, 340);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(220, 120),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    public void Dispose()
    {
        Svc.Framework.Update -= WatchKey;
        StopSearch();
    }

    public override void OnOpen()
    {
        base.OnOpen();
        Svc.Framework.Update -= WatchKey;
        Svc.Framework.Update += WatchKey;
    }

    public override void OnClose()
    {
        Svc.Framework.Update -= WatchKey;
        _picksKey = false;
        StopSearch();
        _table = new PoolTable(PoolTableState.NoTable);
        _problem = null;
        _playsAlone = false;
        _nextRead = 0;
        (_haveLinesFailed, _hasAimFailed, _hasCorrectionFailed) = (false, false, false);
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
        if (_wantsShot && _advice != null && _table.State == PoolTableState.OwnTurn)
        {
            _wantsShot = false;
            Shoot();
        }

        if (now >= _nextRead)
        {
            _nextRead = now + ReadIntervalMs;
            Look();
            if (_playsAlone && !_hasPlayed && now - _turnStart >= ShortestTurnMs)
                Shoot();
        }

        ReadAim();
        DrawLines();
    }

    /// <summary> In every frame, because the user watches it while the cue is drawn back. </summary>
    private void ReadAim()
    {
        (_aim, _isAimCorrected) = (default, false);
        if (_advice is not { } advice || _table.State is not (PoolTableState.OwnTurn or PoolTableState.Shooting) || _plugin.Current is not { } plugin)
            return;

        // Dellow itself has already set everything for its own shots.
        if (_dellow.Configuration is { PoolHelperIsForHand: true, PoolHelperCorrectsAim: true } && !advice.PutsWhite && !_hasCorrectionFailed)
        {
            try
            {
                _isAimCorrected = SlappyPoolReader.CorrectAim(plugin, _turn, advice.Shot, _zone);
            }
            catch (Exception ex)
            {
                _hasCorrectionFailed = true;
                PluginLog.Warning($"Could not correct the aim at the pool table: {ex}");
            }
        }

        try
        {
            _aim = SlappyPoolReader.ReadAim(plugin);
        }
        catch (Exception ex)
        {
            if (!_hasAimFailed)
                PluginLog.Warning($"Could not read the aim at the pool table: {ex}");
            _hasAimFailed = true;
        }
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
        (_advice, _hasFailed, _hasPlayed, _wantsShot) = (null, false, false, false);
    }

    private void StartSearch(string key, PoolLayout layout)
    {
        _searchedKey = key;
        _turnStart = Environment.TickCount64;
        var search = _search = new CancellationTokenSource();
        var token = search.Token;
        // The game itself needs the rest.
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        var isForHand = _dellow.Configuration.PoolHelperIsForHand;
        var isAimCorrected = _dellow.Configuration.PoolHelperCorrectsAim;
        var wantsTricks = _dellow.Configuration.PoolHelperWantsTricks;
        var turn = _table.Turn;
        _dellow.ExecuteBackgroundTask(() =>
        {
            PoolAdvice? advice = null;
            try
            {
                var rules = new SlappyPoolRules(layout.Source);
                advice = isForHand ? PoolSolver.SolveForHand(rules, layout, ThinkingTime, threads, isAimCorrected, wantsTricks, token)
                    : PoolSolver.Solve(rules, layout, ThinkingTime, threads, wantsTricks, token);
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
                if (_search != search)
                    return;

                (_advice, _hasFailed) = (advice, advice == null);
                if (advice == null)
                    return;

                (_zone, _hit, _turn) = (PoolAimZone.Find(layout, advice.Shot), PoolHit.Find(layout, advice.Result.Paths[0], advice.Result.FirstBall), turn);
                ReadStrength(advice);
            });
            return Task.CompletedTask;
        });
    }

    /// <summary> Runs before the game looks at its keys, so that the key does nothing else there in the own turn. </summary>
    private void WatchKey(Dalamud.Plugin.Services.IFramework _)
    {
        if (IsTyping())
            return;

        if (_picksKey)
        {
            PickKey();
            return;
        }

        var key = _dellow.Configuration.PoolHelperKey;
        if (key == VirtualKey.NO_KEY || !Svc.KeyState.IsVirtualKeyValid(key))
            return;

        if (!Svc.KeyState[key] || _table.State != PoolTableState.OwnTurn || _problem != null)
            return;

        Svc.KeyState[key] = false;
        var now = Environment.TickCount64;
        if (now >= _nextKey)
            _wantsShot = true;
        _nextKey = now + KeyPauseMs;
    }

    private void PickKey()
    {
        foreach (var key in Svc.KeyState.GetValidVirtualKeys())
        {
            // These only change what other keys do, or are part of the mouse.
            if (!Svc.KeyState[key] || key is VirtualKey.NO_KEY or VirtualKey.LBUTTON or VirtualKey.RBUTTON or VirtualKey.MBUTTON or VirtualKey.SHIFT
                    or VirtualKey.CONTROL or VirtualKey.MENU or VirtualKey.LSHIFT or VirtualKey.RSHIFT or VirtualKey.LCONTROL or VirtualKey.RCONTROL or VirtualKey.LMENU or VirtualKey.RMENU)
                continue;

            Svc.KeyState[key] = false;
            // It is still held down, and must not take a shot already.
            (_picksKey, _nextKey) = (false, Environment.TickCount64 + KeyPauseMs);
            if (key == VirtualKey.ESCAPE)
                return;

            _dellow.Configuration.PoolHelperKey = key == VirtualKey.BACK ? VirtualKey.NO_KEY : key;
            _dellow.Configuration.Save();
            return;
        }
    }

    /// <summary> Whether the keys go to the chat or to another text. </summary>
    private static unsafe bool IsTyping()
    {
        if (ImGui.GetIO().WantTextInput)
            return true;

        var module = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule.Instance();
        return module != null && module->AtkModule.IsTextInputActive();
    }

    private void DrawKey()
    {
        var key = _dellow.Configuration.PoolHelperKey;
        var name = _picksKey ? "Press a key..." : key == VirtualKey.NO_KEY ? "No key" : key.GetFancyName();
        if (AlbumUi.Button($"{name}##Key", FontAwesomeIcon.Keyboard,
                "Click here, and then press the key that takes the shot.\nIt works while this window is open and it is your turn.\nEscape changes nothing, and Backspace turns the key off."))
            _picksKey = !_picksKey;
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("takes the shot");
    }

    private void ReadStrength(PoolAdvice advice)
    {
        try
        {
            _strength = _plugin.Current is { } plugin ? SlappyPoolReader.FindStrength(plugin, advice.Shot) : 0f;
        }
        catch (Exception ex)
        {
            _strength = 0f;
            PluginLog.Warning($"Could not find out how strong the shot is: {ex}");
        }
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
        DrawKey();
        if (ImGui.Checkbox("Play for me", ref _playsAlone) && _playsAlone)
            SetForHand(false);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Dellow takes every shot by itself when it is your turn, until you untick this or close the window.");
        var isForHand = _dellow.Configuration.PoolHelperIsForHand;
        if (ImGui.Checkbox("I hit it myself", ref isForHand))
        {
            SetForHand(isForHand);
            _playsAlone = false;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Looks for shots that also work when you are a little off, and helps you to aim them.");
        if (isForHand)
        {
            using var _ = ImRaii.PushIndent();
            var corrects = _dellow.Configuration.PoolHelperCorrectsAim;
            if (ImGui.Checkbox("Correct my aim", ref corrects))
            {
                _dellow.Configuration.PoolHelperCorrectsAim = corrects;
                _dellow.Configuration.Save();
                SearchAgain();
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Point at the right ball, and Dellow turns the cue to exactly the right direction.");
        }

        var wantsTricks = _dellow.Configuration.PoolHelperWantsTricks;
        if (ImGui.Checkbox("Trick shots", ref wantsTricks))
        {
            _dellow.Configuration.PoolHelperWantsTricks = wantsTricks;
            _dellow.Configuration.Save();
            SearchAgain();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Puts in several balls at a time and uses spin where it can. Without this, Dellow takes the safest way.");
        var lines = _dellow.Configuration.PoolHelperShowsLines;
        if (ImGui.Checkbox("Show the shot on the table", ref lines))
        {
            _dellow.Configuration.PoolHelperShowsLines = lines;
            _dellow.Configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Marks the ball to hit, and draws the way to it and into the pocket.");
        if (!lines)
            return;

        using var indent = ImRaii.PushIndent();
        var allLines = _dellow.Configuration.PoolHelperShowsAllLines;
        if (ImGui.Checkbox("Show all other lines too", ref allLines))
        {
            _dellow.Configuration.PoolHelperShowsAllLines = allLines;
            _dellow.Configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Also draws thin lines for where the white ball goes after the hit, and for every other ball that goes in.");
    }

    private void DrawShot()
    {
        if (_advice is not { } advice)
        {
            DellowTheme.DrawTitle(_hasFailed ? "No shot found" : _wantsShot ? "It comes in a moment..." : "One moment...");
            if (_hasFailed)
                DrawText("Take this one yourself. The next turn is looked at again.");
            return;
        }

        DrawText(DescribeResult(advice));
        ImGui.Spacing();
        if (_dellow.Configuration.PoolHelperIsForHand)
            DrawAim(advice);
        else if (_table.State == PoolTableState.Shooting)
        {
            DellowTheme.DrawTitle("Here it goes...");
            DrawText("Your character walks to the right place and hits the ball. A click on the table stops it.");
        }
        else if (DrawButton("Take the shot"))
        {
            Shoot();
        }

        ImGui.Spacing();
        DrawStrength(advice);
        ImGui.Spacing();
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
            DrawText(DescribePlan(advice));
        if (_table.IsDrunk)
            DrawText("Your character is drunk and can't aim well. The ball may go somewhere else.");
    }

    private void SetForHand(bool isForHand)
    {
        if (_dellow.Configuration.PoolHelperIsForHand == isForHand)
            return;

        _dellow.Configuration.PoolHelperIsForHand = isForHand;
        _dellow.Configuration.Save();
        SearchAgain();
    }

    /// <summary> The next look at the table starts a new search. Not while the cue already moves. </summary>
    private void SearchAgain()
    {
        if (_table.State != PoolTableState.Shooting)
            StopSearch();
    }

    /// <summary> Tells somebody who aims with the mouse which way to turn. </summary>
    private void DrawAim(PoolAdvice advice)
    {
        if (_table.Layout is { CanPlace: true })
        {
            DellowTheme.DrawTitle("Put down the white ball");
            DrawText(_dellow.Configuration.PoolHelperShowsLines
                ? "Click on the ring on the table. Dellow then looks again from where it really lies."
                : "Tick \"Show the shot on the table\" to see where.");
            return;
        }

        if (_dellow.Configuration.PoolHelperCorrectsAim)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, _isAimCorrected ? GoodColor : MarkColor))
                DellowTheme.DrawTitle(_isAimCorrected ? "Your aim is right" : _zone.Ball == 0 ? "Point along the white line" : $"Point at the {NameOf(_zone.Ball)} ball");
            DrawText(_isAimCorrected ? "Dellow holds it for you. Now draw back until the bar is green, and let go." : "Dellow then turns the cue to exactly the right direction.");
            return;
        }

        var off = PoolAimZone.OffOf(advice.Shot, _aim.Way);
        var isGood = Math.Abs(off) <= AimTolerance;
        using (ImRaii.PushColor(ImGuiCol.Text, isGood ? GoodColor : MarkColor))
            DellowTheme.DrawTitle(isGood ? "Your aim is good" : $"Aim {(Math.Abs(off) > 5 ? "far" : Math.Abs(off) > 1 ? "more" : "a tiny bit")} to the {(off > 0 ? "left" : "right")}");
        DrawText(isGood ? "Now draw back until the bar is green, and let go."
            : Math.Abs(off) > 1 ? _hit.Ball == 0 ? "Point the mouse along the white line on the table." : $"Point the mouse along the white line. It has to hit the {NameOf(_hit.Ball)} ball."
            : "Hold Shift and turn the mouse wheel for this.");
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
            DrawText(advice.Safety > 0.85 ? "This one is easy." : advice.Safety > 0.5 ? "Aim well for this one." : "This one is hard. Aim as well as you can.");
    }

    /// <summary> How far to draw the cue back, and how far it is now. </summary>
    private void DrawStrength(PoolAdvice advice)
    {
        if (_strength <= 0f)
            return;

        var isGood = Math.Abs(_aim.Strength - _strength) <= StrengthTolerance;
        ImGui.TextUnformatted($"Strength: {100 * _strength:0}% ({NameOfStrength(_strength)})");
        if (_aim.Strength > 0f)
        {
            ImGui.SameLine();
            using var _ = ImRaii.PushColor(ImGuiCol.Text, isGood ? GoodColor : MarkColor);
            ImGui.TextUnformatted(isGood ? "Let go!" : _aim.Strength < _strength ? $"{100 * _aim.Strength:0}%, more" : $"{100 * _aim.Strength:0}%, less");
        }

        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 12 * scale);
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var rounding = 3 * scale;
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(DellowTheme.Control), rounding);
        // The place to stop at can be seen before the cue is drawn back.
        draw.AddRectFilled(start + new Vector2(size.X * Math.Max(0f, _strength - StrengthTolerance), 0),
            start + new Vector2(size.X * Math.Min(1f, _strength + StrengthTolerance), size.Y), ImGui.GetColorU32(GoodColor with { W = 0.45f }));
        if (_aim.Strength > 0f)
            draw.AddRectFilled(start, start + size with { X = Math.Max(2 * rounding, size.X * Math.Min(1f, _aim.Strength)) }, ImGui.GetColorU32(isGood ? GoodColor : MarkColor), rounding);
        var mark = start.X + size.X * _strength;
        draw.AddLine(new Vector2(mark, start.Y - 2 * scale), new Vector2(mark, start.Y + size.Y + 2 * scale), ImGui.GetColorU32(GoodColor), 2 * scale);
        ImGui.Dummy(size);

        if (advice.Shot is not { Aside: 0, Up: 0 })
            DrawText(_isAimCorrected ? $"Spin: {DescribeSpin(advice.Shot)}. Dellow has set it for you." : $"Spin: put the red dot on the small ball {DescribeSpin(advice.Shot)}.");
    }

    private static string NameOfStrength(float strength)
        => strength switch
        {
            < 0.25f => "very soft",
            < 0.42f => "soft",
            < 0.62f => "medium",
            < 0.85f => "hard",
            _ => "as hard as you can"
        };

    private static string DescribeSpin(PoolShot shot)
    {
        var up = shot.Up == 0 ? null : $"{(Math.Abs(shot.Up) > 20 ? "far " : "a bit ")}{(shot.Up > 0 ? "up" : "down")}";
        var aside = shot.Aside == 0 ? null : $"{(Math.Abs(shot.Aside) > 20 ? "far " : "a bit ")}to the {(shot.Aside > 0 ? "right" : "left")}";
        return string.Join(" and ", new[] { up, aside }.Where(part => part != null));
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
        if (!_dellow.Configuration.PoolHelperShowsLines || _advice is not { } advice || _problem != null || Svc.ClientState.IsGPosing || Svc.GameGui.GameUiHidden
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
        if (paths[0] is not [var first, .., var stop])
            return;

        var potted = advice.Result.Potted.Select(potted => potted.Ball).Where(ball => ball != 0).Distinct().ToArray();
        if (_dellow.Configuration.PoolHelperShowsAllLines)
        {
            DrawPath(paths[0], ColorOf(0) with { W = 0.45f }, 1.5f * scale);
            DrawRing(stop, 1f, ColorOf(0) with { W = 0.45f }, 1.5f * scale);
            foreach (var ball in potted)
                DrawPath(paths[ball], ColorOf(ball) with { W = 0.45f }, 1.5f * scale);
        }

        // Only one ball, so that nobody has to look for the one that matters.
        var goal = potted.Contains(_hit.Ball) ? _hit.Ball : potted.FirstOrDefault();
        if (goal != 0 && paths[goal] is [.., var last])
        {
            DrawPath(paths[goal], ColorOf(goal), 3f * scale);
            DrawRing(last, 1.5f, ColorOf(goal), 2.5f * scale);
        }

        DrawPath(_hit.Way, ColorOf(0), 4.5f * scale);
        if (_hit.Way is [.., var touch])
            DrawRing(touch, 1f, ColorOf(0), 2f * scale);
        if (_hit.Ball != 0)
        {
            var beat = 0.5f + 0.5f * MathF.Sin(Environment.TickCount64 % 1_000 / 1_000f * MathF.Tau);
            DrawRing(_hit.At, 1.4f + 0.25f * beat, ButtonColor, 7f * scale);
            DrawRing(_hit.At, 1.4f + 0.25f * beat, MarkColor, 4f * scale);
            DrawLabel(_hit.At, advice.PutsWhite ? "2. Hit this" : "Hit this", true);
        }

        if (advice.PutsWhite)
        {
            DrawRing(first, 1.4f, MarkColor, 3f * scale);
            DrawLabel(first, "1. White ball here", false);
        }

        return;

        Vector2? ToScreen(PoolPoint point)
            => Svc.GameGui.WorldToScreen(place.ToWorld(point.X, point.Y, (float)PoolLayout.Radius), out var screen) ? screen : null;

        // Above or below the ring around the ball, with a tip that points at it.
        void DrawLabel(PoolPoint point, string text, bool isAbove)
        {
            const float ring = 1.8f;
            var radius = (float)PoolLayout.Radius * ring;
            Vector2?[] corners = [ToScreen(point), ToScreen(point with { X = point.X + radius }), ToScreen(point with { X = point.X - radius }),
                ToScreen(point with { Y = point.Y + radius }), ToScreen(point with { Y = point.Y - radius })];
            if (corners.Any(corner => corner == null))
                return;

            var way = isAbove ? -1f : 1f;
            var size = ImGui.CalcTextSize(text);
            var room = new Vector2(8, 4) * scale;
            var tip = new Vector2(corners[0]!.Value.X, way * corners.Max(corner => way * corner!.Value.Y) + way * 4 * scale);
            var side = tip.Y + way * 8 * scale;
            var start = new Vector2(tip.X - size.X / 2 - room.X, isAbove ? side - size.Y - 2 * room.Y : side);
            var end = start + size + 2 * room;
            var color = ImGui.GetColorU32(MarkColor);
            draw.AddRectFilled(start, end, color, 5 * scale);
            draw.AddTriangleFilled(tip, tip + new Vector2(-7, 9 * way) * scale, tip + new Vector2(7, 9 * way) * scale, color);
            draw.AddText(start + room, ImGui.GetColorU32(ButtonColor with { W = 1f }), text);
        }

        void DrawPath(IReadOnlyList<PoolPoint> path, Vector4 color, float thickness)
        {
            Vector2? before = null;
            foreach (var point in path)
            {
                var now = ToScreen(point);
                if (before is { } from && now is { } to)
                {
                    draw.AddLine(from, to, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.5f * color.W)), thickness + 2 * scale);
                    draw.AddLine(from, to, ImGui.GetColorU32(color), thickness);
                }

                before = now;
            }
        }

        void DrawRing(PoolPoint point, float size, Vector4 color, float thickness)
        {
            const int corners = 20;
            Vector2? before = null;
            for (var corner = 0; corner <= corners; corner++)
            {
                var (sin, cos) = MathF.SinCos(corner * MathF.Tau / corners);
                var radius = (float)PoolLayout.Radius * size;
                var now = ToScreen(point with { X = point.X + radius * cos, Y = point.Y + radius * sin });
                if (before is { } from && now is { } to)
                    draw.AddLine(from, to, ImGui.GetColorU32(color), thickness);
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
