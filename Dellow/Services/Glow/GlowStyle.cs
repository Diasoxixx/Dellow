namespace Dellow.Services.Glow;

/// <summary> What is drawn around someone who targets the own character. The numbers are in the settings, so they have to stay. </summary>
public enum GlowStyle
{
    Hearts = 0,
    Paws = 1,
    Butterflies = 2,
    MagicCircle = 3,
    Spirals = 4
}

public sealed class GlowSettings
{
    public const int MinimumOpacity = 10;
    public const int MaximumDensity = 200;

    public bool IsOn { get; set; }
    public GlowStyle Style { get; set => field = Enum.IsDefined(value) ? value : default; }
    /// <summary> Red, green and blue from zero to one, or null for the colors of the style. </summary>
    public Vector3? Color { get; set; }
    /// <summary> How much of it can be seen, in percent. </summary>
    public int Opacity { get; set => field = Math.Clamp(value, MinimumOpacity, 100); } = 100;
    /// <summary> How many small things fly around the person, in percent of what the style has. </summary>
    public int Density { get; set => field = Math.Clamp(value, 0, MaximumDensity); } = 100;
    /// <summary> Whether there is only an arrow above the head, without the style around the person. </summary>
    public bool IsArrowOnly { get; set; }
    /// <summary> Whether it disappears from someone while the own character targets them, too. </summary>
    public bool HidesWhenTargetedBack { get; set; }
}
