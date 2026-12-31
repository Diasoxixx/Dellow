using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using Dellow.Services.World;

namespace Dellow.UI.Windows;

/// <summary> Picks the weather and the time of day of the game. Stays open next to the game while posing. </summary>
public sealed class WeatherWindow : DellowWindow
{
    private const float CardWidth = 104f;
    private const float CardHeight = 92f;
    private const float IconSize = 40f;
    private const float SliderWidth = 300f;
    private const float MaximumSpeed = 1000f;
    private const float MaximumFade = 30f;

    private static readonly (string Name, FontAwesomeIcon Icon, int Minute)[] Times =
    [
        ("Sunrise", FontAwesomeIcon.CloudSun, 5 * 60 + 30),
        ("Noon", FontAwesomeIcon.Sun, 12 * 60),
        ("Sunset", FontAwesomeIcon.CloudMoon, 18 * 60),
        ("Midnight", FontAwesomeIcon.Moon, 0)
    ];

    private readonly Dellow _dellow;
    private string _filter = string.Empty;

    internal WeatherWindow(Dellow dellow)
        : base("Dellow Weather")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(600, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        _dellow = dellow;
    }

    private WorldWeather World
        => _dellow.WorldWeather;

    private WorldWeatherSettings Settings
        => _dellow.Configuration.WorldWeather;

    public override void Draw()
        => Draw(null);

    /// <param name="drawAfterTitle"> Draws something into the line of the title. </param>
    public void Draw(Action? drawAfterTitle)
    {
        DellowTheme.DrawTitle("Weather and time");
        drawAfterTitle?.Invoke();
        if (World.Problem is { } problem)
        {
            AlbumUi.DrawMessage(problem);
            return;
        }

        if (!Svc.ClientState.IsLoggedIn)
        {
            AlbumUi.DrawMessage("Log in with a character first.");
            return;
        }

        AlbumUi.DrawMessage(World.IsWaiting ? "This is off for the moment, and comes back after the fight, cutscene or loading screen."
            : "Only you see this. For everyone else, the weather stays as it is.");
        ImGui.Spacing();
        DrawTime();
        ImGui.Separator();
        DrawWeather();
    }

    private void DrawTime()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var minute = World.Time.MinuteOfDay;
        ImGui.SetNextItemWidth(SliderWidth * scale);
        if (ImGui.SliderInt("Time of day", ref minute, 0, WorldTime.MinutesPerDay - 1, WorldTime.Format(minute),
                ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.NoInput))
            World.SetTime(World.Time.WithMinute(minute));

        foreach (var (name, icon, start) in Times)
        {
            if (AlbumUi.Button(name, icon, WorldTime.Format(start)))
                World.SetTime(World.Time.WithMinute(start));
            ImGui.SameLine();
        }

        if (AlbumUi.Button("Real time##Time", FontAwesomeIcon.Undo, World.HasOwnTime ? "Go back to the time of the game" : "This is the time of the game.",
                disabled: !World.HasOwnTime))
            World.SetTime(null);

        var speed = Settings.TimeSpeed;
        ImGui.SetNextItemWidth(SliderWidth * scale);
        if (ImGui.SliderFloat("Speed of time", ref speed, 0f, MaximumSpeed, speed <= 0f ? "stands still" : "%.1f times", ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.Logarithmic))
        {
            Settings.TimeSpeed = speed;
            // Without a time of its own, nothing would happen.
            if (!World.HasOwnTime)
                World.SetTime(World.Time);
        }

        SaveAfterEdit();
        Im.Tooltip.OnHover("How fast the time goes on that you picked. 1 is as fast as in the game, and at 200, a day takes about 20 seconds.");

        var day = World.Time.DayOfMonth;
        ImGui.SetNextItemWidth(SliderWidth * scale);
        if (ImGui.SliderInt("Day of the moon", ref day, 1, WorldTime.DaysPerMonth, "%d", ImGuiSliderFlags.AlwaysClamp))
            World.SetTime(World.Time.WithDay(day));
        Im.Tooltip.OnHover("The moon changes its shape over these 32 days.");
    }

    private void DrawWeather()
    {
        DrawForecast();
        if (AlbumUi.Button("Real weather", FontAwesomeIcon.Undo, World.Weather != null ? "Go back to the weather of the game" : "This is the weather of the game.",
                disabled: World.Weather == null))
            World.SetWeather(null);
        ImGui.SameLine();
        if (AlbumUi.Button("Random", FontAwesomeIcon.Dice, "Another weather of this place", disabled: World.PlaceWeathers.Count == 0))
            World.SetRandomWeather();
        ImGui.SameLine();
        DrawOptionsButton();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        ImGui.InputTextWithHint("##WeatherFilter", "Search all weathers...", ref _filter, 64);

        using var list = ImRaii.Child("##Weathers", ImGui.GetContentRegionAvail(), false);
        if (!list)
            return;

        var search = _filter.Trim();
        var found = World.Kinds.Where(kind => LookSearch.HasAllWords(kind.Name, search)).ToArray();
        var here = found.Where(kind => World.PlaceWeathers.Contains(kind.Id)).ToArray();
        if (here.Length > 0)
            DrawCards("Here", here);
        else if (search.Length == 0)
            AlbumUi.DrawMessage("This place has no weather of its own.");

        var listsAll = Settings.ListsAll;
        if (search.Length == 0 && ImGui.Checkbox("Show the weathers of all other places", ref listsAll))
        {
            Settings.ListsAll = listsAll;
            _dellow.Configuration.Save();
        }

        if (!listsAll && search.Length == 0)
            return;

        var others = found.Except(here).ToArray();
        if (others.Length > 0)
        {
            AlbumUi.DrawMessage("This place has no sky for these, so some of them look plain or strange here.");
            DrawCards("Other places", others);
        }
        else if (here.Length == 0 && search.Length > 0)
        {
            ImGui.TextDisabled("Nothing found.");
        }
    }

    /// <summary> What the game will have by itself. </summary>
    private void DrawForecast()
    {
        if (World.Forecast.Count == 0)
            return;

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("Next in the game:");
        var size = new Vector2(ImGui.GetFrameHeight());
        foreach (var (index, forecast) in World.Forecast.Index())
        {
            var start = index == 0 ? "now" : forecast.Start.ToShortTimeString();
            var width = size.X + ImGui.CalcTextSize(start).X + ImGui.GetStyle().ItemInnerSpacing.X;
            ImGui.SameLine();
            // The last ones are not worth another line.
            if (ImGui.GetContentRegionAvail().X < width)
            {
                ImGui.NewLine();
                break;
            }

            using var group = ImRaii.Group();
            DrawIcon(forecast.Kind, ImGui.GetCursorScreenPos(), size);
            ImGui.Dummy(size);
            Im.Tooltip.OnHover(forecast.Kind.Name);
            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(start);
        }
    }

    private void DrawOptionsButton()
    {
        const string popupId = "WeatherOptions";
        if (AlbumUi.Button("Options", FontAwesomeIcon.Cog))
            ImGui.OpenPopup(popupId);
        using var popup = ImRaii.Popup(popupId);
        if (!popup)
            return;

        var fade = Settings.FadeSeconds;
        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderFloat("Fade to another weather", ref fade, 0f, MaximumFade, "%.1f seconds", ImGuiSliderFlags.AlwaysClamp))
            Settings.FadeSeconds = fade;
        SaveAfterEdit();

        DrawOption("Keep it when I go somewhere else", "Without this, the game takes over again in the next place.", Settings.StaysEverywhere,
            isOn => Settings.StaysEverywhere = isOn);
        DrawOption("Remember it for the next login", "The weather and time that you had when you logged out come back when you log in again.",
            Settings.RemembersOnLogin, isOn => Settings.RemembersOnLogin = isOn);
        DrawOption("Also in cutscenes", "Many cutscenes have a weather that belongs to the story. GPose always works.", Settings.ShowsInCutscenes,
            isOn => Settings.ShowsInCutscenes = isOn);
        DrawOption("Real weather in fights", "Shows the weather and time of the game while you fight. In some fights, the weather is a warning.",
            Settings.HidesInFights,
            isOn => Settings.HidesInFights = isOn);
    }

    private void DrawOption(string name, string tooltip, bool isOn, Action<bool> set)
    {
        if (ImGui.Checkbox(name, ref isOn))
        {
            set(isOn);
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(tooltip);
    }

    private void DrawCards(string title, IReadOnlyList<WeatherKind> kinds)
    {
        ImGui.TextDisabled(title);
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var size = new Vector2(CardWidth, CardHeight) * ImGuiHelpers.GlobalScale;
        var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + spacing) / (size.X + spacing)));
        foreach (var (index, kind) in kinds.Index())
        {
            if (index % columns != 0)
                ImGui.SameLine();
            if (DrawCard(kind, size))
                World.SetWeather(kind.Id);
        }

        ImGui.Spacing();
    }

    private bool DrawCard(WeatherKind kind, Vector2 size)
    {
        var topLeft = ImGui.GetCursorScreenPos();
        var isClicked = ImGui.InvisibleButton($"##Weather{kind.Id}", size);
        if (!ImGui.IsItemVisible())
            return isClicked;

        var scale = ImGuiHelpers.GlobalScale;
        var isShown = (World.Weather ?? World.GameWeather) == kind.Id;
        var drawList = ImGui.GetWindowDrawList();
        var isPicked = World.Weather == kind.Id;
        drawList.AddRectFilled(topLeft, topLeft + size, ImGui.GetColorU32(isPicked ? DellowTheme.Selected
            : ImGui.IsItemHovered() ? DellowTheme.ControlHovered : DellowTheme.Control), 6f * scale);
        if (isShown)
            drawList.AddRect(topLeft, topLeft + size, ImGui.GetColorU32(DellowTheme.Accent), 6f * scale, ImDrawFlags.None, 2f * scale);

        var icon = new Vector2(IconSize * scale);
        var padding = 8f * scale;
        DrawIcon(kind, topLeft + new Vector2((size.X - icon.X) / 2f, padding), icon);
        var name = AlbumUi.Shorten(kind.Name, size.X - padding * 2f);
        drawList.AddText(new Vector2(MathF.Round(topLeft.X + (size.X - ImGui.CalcTextSize(name).X) / 2f),
            MathF.Round(topLeft.Y + size.Y - ImGui.GetTextLineHeight() - padding)), ImGui.GetColorU32(ImGuiCol.Text), name);

        var isGameWeather = World.GameWeather == kind.Id;
        Im.Tooltip.OnHover(string.Join('\n', new[] { kind.Name, kind.Description, isGameWeather ? "The game has this weather right now." : string.Empty }
            .Where(text => text.Length > 0)));
        return isClicked;
    }

    private static void DrawIcon(WeatherKind kind, Vector2 topLeft, Vector2 size)
    {
        if (kind.Icon != 0 && Svc.Texture.TryGetFromGameIcon(new GameIconLookup(kind.Icon), out var shared) && shared.GetWrapOrDefault() is { } texture)
            UiHelpers.DrawImageFitted(texture, topLeft, size);
    }

    private void SaveAfterEdit()
    {
        if (ImGui.IsItemDeactivatedAfterEdit())
            _dellow.Configuration.Save();
    }
}
