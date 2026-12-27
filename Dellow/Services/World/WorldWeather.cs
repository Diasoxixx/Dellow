using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using Lumina.Excel.Sheets;

namespace Dellow.Services.World;

/// <param name="Id"> The row in the sheet of the game. </param>
public sealed record WeatherKind(byte Id, string Name, string Description, uint Icon);

/// <param name="Start"> On the clock of this computer. </param>
public sealed record WeatherForecast(WeatherKind Kind, DateTime Start);

/// <summary>
/// Shows another weather and time of day in the game. Only this computer sees it, and nothing is sent to the server.
/// Everything here runs on the main thread.
/// </summary>
public sealed class WorldWeather : IDisposable
{
    // The game may set its own weather again now and then. More often in a row than this, it does so all the time.
    private const int MaximumLosses = 5;
    // After this many frames, the game should have its own weather again.
    private const int RestoreFrames = 60;
    private static readonly TimeSpan RememberInterval = TimeSpan.FromSeconds(5);
    private const int ForecastCount = 6;
    // The weather can change every eight hours of the game world, which is this long.
    private const int ForecastSeconds = 1400;

    // What the game does in every frame. While something else is shown, both are left out, and otherwise nothing is changed.
    private const string WeatherUpdateSignature = "48 89 5C 24 ?? 55 56 57 48 83 EC ?? 48 8B F9 48 8D 0D";
    private const string TimeUpdateSignature = "48 89 5C 24 ?? 57 48 83 EC ?? 48 8B F9 48 8B DA 48 81 C1 ?? ?? ?? ?? E8 ?? ?? ?? ?? 4C";

    private delegate void WeatherUpdateDelegate(nint manager);

    private delegate void TimeUpdateDelegate(nint first, nint second);

    // Null if an update of the game changed the function. There is another way for that, which does not work everywhere.
    private readonly Hook<WeatherUpdateDelegate>? _weatherUpdate;
    private readonly Hook<TimeUpdateDelegate>? _timeUpdate;

    private readonly Configuration _configuration;
    private IReadOnlyList<WeatherKind>? _kinds;
    private readonly List<byte> _placeWeathers = [];

    // What was picked, which is not always shown.
    private WorldTime? _time;
    private bool _showsWeather;
    private bool _showsTime;
    private int _losses;
    // Counts up after the weather was given back to the game.
    private int _restoredFrames = RestoreFrames;
    private byte _lastWeather;
    // The values of the game from before, if they had to be changed.
    private byte? _gameOverride;
    private (long Time, bool IsOverridden)? _gameTime;
    private bool _hasFailed;
    // From the start or the logout until the character is in the world.
    private bool _isRestorePending = true;
    private TimeSpan _sinceRemembered;

    public WorldWeather(Configuration configuration)
    {
        _configuration = configuration;
        _weatherUpdate = CreateHook<WeatherUpdateDelegate>(WeatherUpdateSignature, _ => { });
        _timeUpdate = CreateHook<TimeUpdateDelegate>(TimeUpdateSignature, (_, _) => { });
        Svc.Framework.Update += OnUpdate;
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
        Svc.ClientState.Logout += OnLogout;
    }

    private static Hook<T>? CreateHook<T>(string signature, T replacement) where T : Delegate
    {
        try
        {
            return Svc.Hook.HookFromSignature(signature, replacement);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Weather] A function of the game was not found, so another way is used: {ex.Message}");
            return null;
        }
    }

    private static void SetHook<T>(Hook<T>? hook, bool isOn) where T : Delegate
    {
        if (hook == null || hook.IsEnabled == isOn)
            return;

        if (isOn)
            hook.Enable();
        else
            hook.Disable();
    }

    private WorldWeatherSettings Settings
        => _configuration.WorldWeather;

    /// <summary> The weather that was picked, or null for the one of the game. </summary>
    public byte? Weather { get; private set; }

    /// <summary> What the game itself would show, or zero if that is not known. </summary>
    public byte GameWeather { get; private set; }

    /// <summary> The time that is seen, which is the one of the game if no other one was picked. </summary>
    public WorldTime Time
        => _time ?? new WorldTime(GameTime);

    public bool HasOwnTime
        => _time != null;

    private double GameTime { get; set; }

    /// <summary> The weathers that the current place has a sky and light for. </summary>
    public IReadOnlyList<byte> PlaceWeathers
        => _placeWeathers;

    /// <summary> The weathers that the game will have here, starting with the one of now. Empty where it does not change by itself. </summary>
    public IReadOnlyList<WeatherForecast> Forecast { get; private set; } = [];

    private (uint Territory, long Window) _forecastPlace;

    /// <summary> Why nothing can be changed, or null. </summary>
    public string? Problem
        => _hasFailed ? "This version of Dellow does not know the weather of this version of the game. Please update Dellow." : null;

    /// <summary> Whether something was picked, but is not shown for the moment. </summary>
    public bool IsWaiting
        => (Weather != null || _time != null) && !CanShow();

    /// <summary> All weathers with a name, by that name. </summary>
    public IReadOnlyList<WeatherKind> Kinds
        => _kinds ??= ReadKinds();

    private static WeatherKind[] ReadKinds()
        => Svc.Data.GetExcelSheet<Weather>()
            .Where(row => row.RowId is > 0 and <= byte.MaxValue)
            .Select(row => new WeatherKind((byte)row.RowId, row.Name.ExtractText().Trim(), row.Description.ExtractText().Trim(), (uint)Math.Max(row.Icon, 0)))
            .Where(kind => kind.Name.Length > 0)
            .OrderBy(kind => kind.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(kind => kind.Id).ToArray();

    public WeatherKind? GetKind(byte id)
        => Kinds.FirstOrDefault(kind => kind.Id == id);

    /// <param name="id"> Null goes back to the weather of the game. </param>
    public void SetWeather(byte? id)
    {
        _isRestorePending = false;
        Weather = id is 0 ? null : id;
        _losses = 0;
    }

    /// <param name="time"> Null goes back to the time of the game. </param>
    public void SetTime(WorldTime? time)
    {
        _isRestorePending = false;
        _time = time;
    }

    /// <summary> Picks another weather that this place has. </summary>
    public void SetRandomWeather()
    {
        var shown = Weather ?? GameWeather;
        var others = _placeWeathers.Where(id => id != shown && GetKind(id) != null).ToArray();
        if (others.Length > 0)
            SetWeather(others[Random.Shared.Next(others.Length)]);
    }

    /// <summary> The weathers whose name is meant by a text. One that the place has comes first. </summary>
    public WeatherKind? Find(string name)
        => Find(Kinds, _placeWeathers, name);

    internal static WeatherKind? Find(IEnumerable<WeatherKind> kinds, IReadOnlyCollection<byte> preferred, string name)
        => kinds.Where(kind => LookSearchMatch(kind.Name, name))
            .OrderByDescending(kind => kind.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))
            .ThenByDescending(kind => preferred.Contains(kind.Id)).ThenBy(kind => kind.Name.Length).ThenBy(kind => kind.Id).FirstOrDefault();

    private static bool LookSearchMatch(string text, string search)
        => search.Length > 0 && Array.TrueForAll(search.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            word => text.Contains(word, StringComparison.CurrentCultureIgnoreCase));

    private void OnTerritoryChanged(uint territory)
    {
        // Logging in is not a journey, and what was there before comes back after it.
        if (Settings.StaysEverywhere || _isRestorePending)
            return;

        SetWeather(null);
        SetTime(null);
    }

    private void OnLogout(int type, int code)
    {
        Remember();
        SetWeather(null);
        SetTime(null);
        _isRestorePending = true;
    }

    /// <summary> Keeps what is picked for the next login. </summary>
    private void Remember()
    {
        // Before it came back, there is nothing new to keep.
        if (_isRestorePending)
            return;

        var (weather, time) = Settings.RemembersOnLogin ? (Weather, _time?.Seconds) : (null, null);
        if (Settings.LastWeather == weather && Settings.LastTime == time)
            return;

        (Settings.LastWeather, Settings.LastTime) = (weather, time);
        _configuration.Save();
    }

    /// <summary> Brings back what was there before the logout, once the character is in the world. </summary>
    private void RestoreAfterLogin()
    {
        if (!_isRestorePending || !Svc.ClientState.IsLoggedIn || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
            return;

        _isRestorePending = false;
        if (!Settings.RemembersOnLogin)
            return;

        SetWeather(Settings.LastWeather);
        SetTime(Settings.LastTime is { } seconds && double.IsFinite(seconds) ? new WorldTime(seconds) : null);
    }

    /// <summary> Also keeps it from time to time, as the game does not always end with a logout. </summary>
    private void RememberSometimes(TimeSpan passed)
    {
        _sinceRemembered += passed;
        if (_sinceRemembered < RememberInterval)
            return;

        _sinceRemembered = TimeSpan.Zero;
        // A time that goes on would be different every time, and the logout keeps it anyway.
        if (Weather != Settings.LastWeather || _time == null != (Settings.LastTime == null) || Settings.TimeSpeed <= 0f)
            Remember();
    }

    private bool CanShow()
    {
        if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
            return false;

        if (Svc.Condition[ConditionFlag.InCombat] && !Settings.ShowsInFights)
            return false;

        // GPose counts as a cutscene for the game.
        return Settings.ShowsInCutscenes || PluginUtil.IsInGpose()
                                         || !(Svc.Condition[ConditionFlag.WatchingCutscene] || Svc.Condition[ConditionFlag.WatchingCutscene78]
                                                                                             || Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent]);
    }

    private void OnUpdate(IFramework framework)
    {
        if (_hasFailed)
            return;

        try
        {
            if (_time is { } time)
                _time = time.After(Math.Min(framework.UpdateDelta.TotalSeconds, 1d), Math.Max(Settings.TimeSpeed, 0f));
            RestoreAfterLogin();
            RememberSometimes(framework.UpdateDelta);
            var canShow = CanShow();
            UpdateForecast();
            UpdateWeather(canShow ? Weather : null);
            UpdateTime(canShow ? _time : null);
        }
        catch (Exception ex)
        {
            // It would be the same in every frame.
            _hasFailed = true;
            (Weather, _time) = (null, null);
            SetHook(_weatherUpdate, false);
            SetHook(_timeUpdate, false);
            PluginLog.Error($"[Weather] The weather and time cannot be changed: {ex}");
        }
    }

    private unsafe void UpdateWeather(byte? wanted)
    {
        // Also while a place is loaded, as the game looks for its weather then.
        if (wanted == null)
            SetHook(_weatherUpdate, false);

        var environment = EnvManager.Instance();
        var manager = WeatherManager.Instance();
        // There is none while a place is loaded.
        if (environment == null || environment->EnvScene == null || manager == null)
            return;

        ReadPlaceWeathers(environment);
        if (_gameOverride == null)
            GameWeather = manager->GetCurrentWeather();

        if (wanted is not { } weather)
        {
            if (_showsWeather)
            {
                RestoreWeather(environment, manager);
                (_showsWeather, _losses, _restoredFrames) = (false, 0, 0);
            }
            else if (_restoredFrames < RestoreFrames && ++_restoredFrames == RestoreFrames && _lastWeather != 0
                     && environment->ActiveWeather == _lastWeather && GameWeather != _lastWeather)
            {
                SetGameWeather(environment);
            }

            return;
        }

        if (_showsWeather && environment->ActiveWeather == weather)
        {
            // Now and then is not all the time.
            _losses = 0;
            KeepOverride(manager, weather);
            return;
        }

        if (_showsWeather && ++_losses == MaximumLosses && _gameOverride == null)
        {
            PluginLog.Information("[Weather] The game sets its own weather in every frame, so it is changed where the game takes it from.");
            _gameOverride = manager->WeatherOverride;
        }

        _showsWeather = true;
        SetHook(_weatherUpdate, true);
        KeepOverride(manager, weather);
        environment->TransitionTime = Math.Max(Settings.FadeSeconds, 0f);
        environment->ActiveWeather = weather;
        _lastWeather = weather;
    }

    private unsafe void KeepOverride(WeatherManager* manager, byte weather)
    {
        if (_gameOverride != null)
            manager->WeatherOverride = weather;
    }

    private unsafe void RestoreWeather(EnvManager* environment, WeatherManager* manager)
    {
        if (_gameOverride is { } before)
        {
            manager->WeatherOverride = before;
            _gameOverride = null;
            GameWeather = manager->GetCurrentWeather();
        }

        // Otherwise, the game does it by itself now, with a change that fits.
        if (_weatherUpdate == null)
            SetGameWeather(environment);
    }

    private unsafe void SetGameWeather(EnvManager* environment)
    {
        if (GameWeather == 0)
            return;

        environment->TransitionTime = Math.Max(Settings.FadeSeconds, 0f);
        environment->ActiveWeather = GameWeather;
    }

    private unsafe void ReadPlaceWeathers(EnvManager* environment)
    {
        _placeWeathers.Clear();
        foreach (var id in environment->EnvScene->WeatherIds)
            if (id != 0 && !_placeWeathers.Contains(id))
                _placeWeathers.Add(id);
    }

    private unsafe void UpdateTime(WorldTime? wanted)
    {
        var framework = Framework.Instance();
        if (framework == null)
            return;

        ref var clock = ref framework->ClientTime;
        // The clock of the game stands still while it is replaced, but it always follows the real one.
        GameTime = _showsTime && _timeUpdate != null
            ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d * WorldTime.NormalSpeed
            : clock.EorzeaTime;
        if (wanted is not { } time)
        {
            if (_showsTime && _timeUpdate == null)
                (clock.EorzeaTimeOverride, clock.IsEorzeaTimeOverridden) = _gameTime ?? (0, false);
            SetHook(_timeUpdate, false);
            (_showsTime, _gameTime) = (false, null);
            return;
        }

        if (_timeUpdate != null)
        {
            // The other time that can be set belongs to conversations and stories, which go on as usual.
            SetHook(_timeUpdate, true);
            clock.EorzeaTime = (long)time.Seconds;
        }
        else
        {
            _gameTime ??= (clock.EorzeaTimeOverride, clock.IsEorzeaTimeOverridden);
            clock.EorzeaTimeOverride = (long)time.Seconds;
            clock.IsEorzeaTimeOverridden = true;
        }

        _showsTime = true;
    }

    private unsafe void UpdateForecast()
    {
        uint territory = Svc.ClientState.TerritoryType;
        var window = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / ForecastSeconds;
        if (_forecastPlace == (territory, window))
            return;

        // The game would count from the time that is shown.
        if (_showsTime)
        {
            if (_forecastPlace.Territory != territory)
                Forecast = [];
            else
                Forecast = Forecast.Where(item => new DateTimeOffset(item.Start).ToUnixTimeSeconds() >= window * ForecastSeconds).ToArray();
            return;
        }

        var manager = WeatherManager.Instance();
        if (manager == null)
            return;

        _forecastPlace = (territory, window);
        // Some places have the weather of a story instead.
        if (territory is 0 or > ushort.MaxValue || manager->HasIndividualWeather((ushort)territory))
        {
            Forecast = [];
            return;
        }

        var forecast = new List<WeatherForecast>();
        for (var i = 0; i < ForecastCount; ++i)
            if (GetKind(manager->GetWeatherForDaytime((ushort)territory, i)) is { } kind)
                forecast.Add(new WeatherForecast(kind, DateTimeOffset.FromUnixTimeSeconds((window + i) * ForecastSeconds).LocalDateTime));
        Forecast = forecast;
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnUpdate;
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Svc.ClientState.Logout -= OnLogout;
        (Weather, _time) = (null, null);
        try
        {
            if (!_hasFailed)
            {
                Remember();
                UpdateWeather(null);
                UpdateTime(null);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Weather] The weather of the game could not be brought back: {ex}");
        }

        _weatherUpdate?.Dispose();
        _timeUpdate?.Dispose();
    }
}
