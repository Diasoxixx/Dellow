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
    public bool IsOn { get; set; }
    public GlowStyle Style { get; set => field = Enum.IsDefined(value) ? value : default; }
    /// <summary> Red, green and blue from zero to one, or null for the colors of the style. </summary>
    public Vector3? Color { get; set; }
    /// <summary> Whether it disappears from someone while the own character targets them, too. </summary>
    public bool HidesWhenTargetedBack { get; set; }
}
