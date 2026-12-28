using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dellow.Services;
using Dellow.Services.RaceGames;

namespace Dellow.UI.Windows;

/// <summary> Drives the kart of the user in the races of the plugin Slappy and Grabby. Only opens for the developer. </summary>
public sealed class RaceHelperWindow : DellowWindow, IDisposable
{
    private const long PlaceIntervalMs = 250;
    private static readonly Vector4 GoodColor = new(0.62f, 0.95f, 0.66f, 1f);

    private readonly Dellow _dellow;
    private readonly SlappyPlugin _plugin = new();
    private readonly RaceDriver _driver = new();
    /// <summary> Always off when the window opens, so that it never drives unexpectedly. </summary>
    private bool _drives;
    private RacePhase _phase;
    private (int Place, int Count) _place;
    private long _nextPlace;
    private string? _problem;

    internal RaceHelperWindow(Dellow dellow)
        : base("Dellow Race Helper")
    {
        _dellow = dellow;
        Size = new Vector2(300, 190);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(220, 120),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    public void Dispose()
        => StopDriving();

    public override void OnOpen()
    {
        base.OnOpen();
        // Not while windows are drawn: they can be hidden, and nobody would steer the kart any more.
        Svc.Framework.Update -= Drive;
        Svc.Framework.Update += Drive;
    }

    public override void OnClose()
    {
        StopDriving();
        _phase = RacePhase.NoRace;
        _problem = null;
        _plugin.Forget();
    }

    private void StopDriving()
    {
        Svc.Framework.Update -= Drive;
        _drives = false;
        LetGo();
    }

    /// <summary> Gives the wheel back to the user. </summary>
    private void LetGo()
    {
        try
        {
            _driver.Stop();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not give back the wheel of the kart: {ex}");
        }
    }

    public override void Update()
    {
        if (_dellow.BoardHintWindow.IsDeveloper)
            _dellow.GameHelper.Follow();
        else
            IsOpen = false;
    }

    private void Drive(IFramework _)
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

            var race = SlappyRaceReader.Read(plugin);
            (_phase, _problem) = (race.Phase, null);
            var now = Environment.TickCount64;
            if (race.Phase != RacePhase.NoRace && now >= _nextPlace)
                (_place, _nextPlace) = (SlappyRaceReader.ReadPlace(race), now + PlaceIntervalMs);
            if (_drives)
                _driver.Drive(race);
        }
        catch (Exception ex)
        {
            _drives = false;
            var problem = $"Dellow can't drive in this version of {SlappyPlugin.Title}.";
            if (_problem != problem)
                PluginLog.Warning($"Could not drive: {ex}");
            Fail(problem);
        }
    }

    private void Fail(string problem)
    {
        (_phase, _problem) = (RacePhase.NoRace, problem);
        LetGo();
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

        if (_phase == RacePhase.NoRace)
            AlbumUi.DrawMessage($"Join a race of {SlappyPlugin.Title}. Dellow can drive your kart there.");
        else
            DrawPhase();

        ImGui.Spacing();
        if (ImGui.Checkbox("Drive for me", ref _drives) && !_drives)
            LetGo();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Dellow steers, drifts, jumps and uses your items by itself, until you untick this or close the window.\nYou only join the race and start it. Your keys do nothing in the kart meanwhile.");
    }

    private void DrawPhase()
    {
        switch (_phase)
        {
            case RacePhase.Waiting:
                DellowTheme.DrawTitle("Wait for the start");
                AlbumUi.DrawMessage(_drives ? "Dellow drives off when the lights turn green." : "Tick the box, and Dellow drives for you.");
                break;
            case RacePhase.Lights:
                DellowTheme.DrawTitle("Get ready...");
                break;
            default:
                using (ImRaii.PushColor(ImGuiCol.Text, GoodColor, _place.Place == 1))
                    DellowTheme.DrawTitle($"Place {_place.Place} of {_place.Count}");
                AlbumUi.DrawMessage(_phase == RacePhase.Finished ? "You are done." : _drives ? "Dellow drives." : "You drive.");
                break;
        }
    }
}
