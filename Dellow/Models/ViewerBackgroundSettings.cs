namespace Dellow.Models;

public enum ViewerBackgroundKind
{
    Colors,
    GamePicture,
    PictureFile,
    Place
}

/// <summary> What was last picked as the background of the 3D viewer. </summary>
public sealed class ViewerBackgroundSettings
{
    public static readonly Vector3 DefaultTop = new(0.32f, 0.33f, 0.36f);
    public static readonly Vector3 DefaultBottom = new(0.21f, 0.22f, 0.25f);

    public ViewerBackgroundKind Kind { get; set; }

    /// <summary> The path of the picture or the place. Unused for colors. </summary>
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public Vector3 Top { get; set; } = DefaultTop;
    public Vector3 Bottom { get; set; } = DefaultBottom;

    /// <summary> How far a place is turned around the character, in radians. </summary>
    public float Turn { get; set; }

    /// <summary> From zero to one. </summary>
    public float Blur { get; set; }
}
