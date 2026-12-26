namespace Dellow.Services.ModelViewer;

/// <summary> What of a character is on an automatic photo. </summary>
public enum PhotoPart
{
    WholeBody,
    UpperBody,
    Face
}

/// <summary> Where the camera is for photos that nobody aims. It fits to every character, whatever size they have. </summary>
public sealed record PhotoView
{
    public const float ShortestZoom = 0.5f;
    public const float LongestZoom = 3f;
    public const float MaximumTilt = 1.2f;
    public const int MaximumSideCount = 12;

    public static readonly PhotoView Default = new();

    /// <summary> Views to start from. They do not say how many photos there are. </summary>
    public static readonly IReadOnlyList<(string Name, PhotoView View)> Presets =
    [
        ("Standard", Default),
        ("From the front", new PhotoView { Turn = 0f }),
        ("Hero, from below", new PhotoView { Tilt = -0.2f, Zoom = 1.05f }),
        ("Upper body", new PhotoView { Part = PhotoPart.UpperBody }),
        ("Portrait", new PhotoView { Part = PhotoPart.Face, Turn = 0.3f, Tilt = 0.05f }),
        ("Shoes and legs", new PhotoView { Zoom = 2.2f, Height = -0.55f, Tilt = 0.15f })
    ];

    public PhotoPart Part { get; init; }

    /// <summary> With one, the part fills the photo. More is closer. </summary>
    public float Zoom { get; init; } = 1f;

    /// <summary> How far the camera goes around the character, in radians. Zero is the front. </summary>
    public float Turn { get; init; } = 0.45f;

    /// <summary> How far the camera looks down, in radians. </summary>
    public float Tilt { get; init; } = 0.1f;

    /// <summary> How far the camera goes up, as a part of half the height of the photo without zoom. </summary>
    public float Height { get; init; }

    /// <summary> How many photos there are from around the character, with the first one. One is only that. </summary>
    public int SideCount { get; init; } = 8;

    /// <summary> Whether the camera is at the same place, however many photos there are. </summary>
    public bool IsLike(PhotoView other)
        => this with { SideCount = other.SideCount } == other;

    /// <summary> Settings from a file can have any number. </summary>
    public PhotoView GetValid()
        => new()
        {
            Part = Enum.IsDefined(Part) ? Part : PhotoPart.WholeBody,
            Zoom = Limit(Zoom, ShortestZoom, LongestZoom, 1f),
            Turn = Limit(Turn, -MathF.PI, MathF.PI, Default.Turn),
            Tilt = Limit(Tilt, -MaximumTilt, MaximumTilt, Default.Tilt),
            Height = Limit(Height, -1f, 1f, 0f),
            SideCount = Math.Clamp(SideCount, 1, MaximumSideCount)
        };

    /// <summary> Where the camera is for one of the photos from around the character. </summary>
    public float GetTurn(int side)
        => Turn + MathF.PI * 2f * side / SideCount;

    private static float Limit(float value, float minimum, float maximum, float other)
        => float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : other;
}
