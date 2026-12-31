namespace Dellow.Models;

/// <summary> How the own weather and time of day behave. What was picked last is not kept over a restart. </summary>
public sealed class WorldWeatherSettings
{
    /// <summary> Whether they stay when the character goes somewhere else. </summary>
    public bool StaysEverywhere { get; set; }

    /// <summary> Whether they are also there in cutscenes, which often have a weather for the story. </summary>
    public bool ShowsInCutscenes { get; set; }

    /// <summary> Whether they come back after the next login. </summary>
    public bool RemembersOnLogin { get; set; }

    /// <summary> What was picked last, for the next login. </summary>
    public byte? LastWeather { get; set; }

    /// <summary> In seconds of the game world. </summary>
    public double? LastTime { get; set; }

    /// <summary> Whether the game shows its own ones while the character fights. Some fights warn with their weather. </summary>
    public bool HidesInFights { get; set; }

    /// <summary> How long the change to another weather takes. </summary>
    public float FadeSeconds { get; set; } = 1f;

    /// <summary> How fast the own time goes on. Zero stands still, and one is as fast as in the game. </summary>
    public float TimeSpeed { get; set; }

    /// <summary> Whether weathers are listed that the current place does not have. </summary>
    public bool ListsAll { get; set; }
}
