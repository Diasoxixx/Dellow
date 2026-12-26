namespace Dellow.Services.ModelViewer;

public enum PhotoFrame
{
    /// <summary> As the window is. </summary>
    Free,
    Square,
    Portrait,
    Phone,
    Wide,
    Cinema
}

/// <summary> How many pixels the longer side of a saved photo has. </summary>
public enum PhotoSize
{
    /// <summary> As many as on the screen. </summary>
    Screen,
    Medium,
    Large,
    Huge
}

/// <summary> How many pixels the longer side of a clip has. </summary>
public enum ClipSize
{
    Small = 400,
    Medium = 600,
    Large = 800
}

public enum PhotoFilter
{
    None,
    GoldenHour,
    CoolNight,
    SoftPink,
    Cinema,
    OldFilm,
    BlackAndWhite
}

/// <summary> How a photo is finished. Without changes, the photo is what the camera sees. </summary>
public sealed record PhotoSettings
{
    public const float MaximumExposure = 2f;

    public static readonly PhotoSettings Default = new();

    /// <summary> Looks to start from. They only change the light and the colors. </summary>
    public static readonly IReadOnlyList<(string Name, PhotoSettings Settings)> Presets =
    [
        ("Natural", Default),
        ("Portrait", new PhotoSettings { Blur = 0.45f, Warmth = 0.08f, Contrast = 0.1f, Vignette = 0.15f, Glow = 0.1f }),
        ("Dreamy", new PhotoSettings { Blur = 0.3f, Glow = 0.55f, Exposure = 0.2f, Contrast = -0.15f, Filter = PhotoFilter.SoftPink, FilterStrength = 0.6f }),
        ("Sunset", new PhotoSettings { Blur = 0.2f, Glow = 0.3f, Vignette = 0.2f, Filter = PhotoFilter.GoldenHour }),
        ("Night out", new PhotoSettings { Glow = 0.4f, Contrast = 0.2f, Vignette = 0.35f, Filter = PhotoFilter.CoolNight }),
        ("Movie", new PhotoSettings { Blur = 0.35f, Contrast = 0.15f, Vignette = 0.3f, Filter = PhotoFilter.Cinema }),
        ("Magazine", new PhotoSettings { Contrast = 0.3f, Saturation = -0.05f, Vignette = 0.1f }),
        ("Old photo", new PhotoSettings { Vignette = 0.45f, Glow = 0.15f, Filter = PhotoFilter.OldFilm }),
        ("Black and white", new PhotoSettings { Contrast = 0.2f, Vignette = 0.25f, Filter = PhotoFilter.BlackAndWhite })
    ];

    /// <summary> In steps of doubled light. </summary>
    public float Exposure { get; init; }

    /// <summary> This and the next two go from -1 to 1. </summary>
    public float Contrast { get; init; }

    public float Saturation { get; init; }
    public float Warmth { get; init; }

    /// <summary> This and everything below go from 0 to 1. </summary>
    public float Vignette { get; init; }

    public float Glow { get; init; }

    /// <summary> How blurred things are that are far away from what is in focus. </summary>
    public float Blur { get; init; }

    /// <summary> How much around the focus stays sharp. </summary>
    public float SharpArea { get; init; } = 0.15f;

    /// <summary> The place in the finished photo that is sharp, from the top left. Null for the face. </summary>
    public Vector2? FocusPoint { get; init; }

    public PhotoFilter Filter { get; init; }
    public float FilterStrength { get; init; } = 1f;

    public PhotoFrame Frame { get; init; }
    public PhotoSize Size { get; init; }

    /// <summary> Whether the light and the colors stay as they are, and everything is sharp. </summary>
    [JsonIgnore]
    public bool IsNeutral
        => Exposure == 0f && Contrast == 0f && Saturation == 0f && Warmth == 0f && Vignette == 0f && Glow == 0f && Blur == 0f
           && (Filter == PhotoFilter.None || FilterStrength == 0f);

    /// <summary> Takes over the light and the colors of a preset, but not what belongs to this one photo. </summary>
    public PhotoSettings WithLookOf(PhotoSettings preset)
        => preset with { Frame = Frame, Size = Size, FocusPoint = FocusPoint, SharpArea = SharpArea };

    /// <summary> Settings from a file can have any number. </summary>
    public PhotoSettings GetValid()
        => this with
        {
            Exposure = Limit(Exposure, -MaximumExposure, MaximumExposure),
            Contrast = Limit(Contrast, -1f),
            Saturation = Limit(Saturation, -1f),
            Warmth = Limit(Warmth, -1f),
            Vignette = Limit(Vignette),
            Glow = Limit(Glow),
            Blur = Limit(Blur),
            SharpArea = Limit(SharpArea),
            FocusPoint = FocusPoint is { } point ? new Vector2(Limit(point.X), Limit(point.Y)) : null,
            Filter = Enum.IsDefined(Filter) ? Filter : PhotoFilter.None,
            FilterStrength = Limit(FilterStrength),
            Frame = Enum.IsDefined(Frame) ? Frame : PhotoFrame.Free,
            Size = Enum.IsDefined(Size) ? Size : PhotoSize.Screen
        };

    /// <summary> The width for a height of one, or null if any is fine. </summary>
    public static float? GetAspectRatio(PhotoFrame frame)
        => frame switch
        {
            PhotoFrame.Square => 1f,
            PhotoFrame.Portrait => 4f / 5f,
            PhotoFrame.Phone => 9f / 16f,
            PhotoFrame.Wide => 16f / 9f,
            PhotoFrame.Cinema => 21f / 9f,
            _ => null
        };

    /// <summary> The largest part of an area that has the shape of the frame. </summary>
    public static Vector2 FitFrame(Vector2 area, PhotoFrame frame)
    {
        if (GetAspectRatio(frame) is not { } ratio || area.X <= 0f || area.Y <= 0f)
            return area;

        return area.X > area.Y * ratio ? area with { X = area.Y * ratio } : area with { Y = area.X / ratio };
    }

    /// <summary> The size to draw a photo with, in the same shape as on the screen. </summary>
    public static (int Width, int Height) GetPixels(Vector2 shown, PhotoSize size)
    {
        var longSide = size switch
        {
            PhotoSize.Medium => 1920f,
            PhotoSize.Large => 2560f,
            PhotoSize.Huge => 3840f,
            _ => 0f
        };
        var scale = longSide > 0f ? longSide / Math.Max(Math.Max(shown.X, shown.Y), 1f) : 1f;
        return (Math.Max(1, (int)MathF.Round(shown.X * scale)), Math.Max(1, (int)MathF.Round(shown.Y * scale)));
    }

    private static float Limit(float value, float minimum = 0f, float maximum = 1f)
        => float.IsNaN(value) ? 0f : Math.Clamp(value, minimum, maximum);
}

/// <summary> What stays the same for the next photos. </summary>
public sealed class PhotoPreferences
{
    public PhotoSettings Settings { get; set; } = PhotoSettings.Default;

    /// <summary> Where the camera is for photos that are taken by themselves. </summary>
    public PhotoView View { get; set; } = PhotoView.Default;

    /// <summary> Whether the game draws the characters for automatic photos, and not Dellow. </summary>
    public bool UsesGameGraphics { get; set; }

    /// <summary> Whether looks of the album get photos from all sides by themselves. </summary>
    public bool AddsSidesToAlbum { get; set; } = true;

    /// <summary> The views that the player saved, by name. </summary>
    public Dictionary<string, PhotoView> OwnViews { get; set; } = [];

    /// <summary> Whether photos that are saved as files are compressed. The ones in the album always are. </summary>
    public bool SavesSmallFiles { get; set; }

    /// <summary> Where photos are saved. Empty for the pictures folder of the player. </summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary> The looks that the player saved, by name. </summary>
    public Dictionary<string, PhotoSettings> OwnPresets { get; set; } = [];

    /// <summary> In seconds. Longer clips are too large to send. </summary>
    public const float ShortestClip = 1f;

    public const float LongestClip = 15f;

    /// <summary> Whether the camera moves in a clip. </summary>
    public bool ClipTurns { get; set; } = true;

    /// <summary> Whether it goes to both sides and back, and not around once. </summary>
    public bool ClipSwings { get; set; }

    public float ClipSeconds { get; set; } = 4f;
    public ClipSize ClipSize { get; set; } = ClipSize.Medium;

    /// <summary> Settings from a file can have any number. </summary>
    public float GetClipSeconds()
        => float.IsNaN(ClipSeconds) ? ShortestClip : Math.Clamp(ClipSeconds, ShortestClip, LongestClip);

    /// <inheritdoc cref="GetClipSeconds"/>
    public ClipSize GetClipSize()
        => Enum.IsDefined(ClipSize) ? ClipSize : ClipSize.Medium;
}
