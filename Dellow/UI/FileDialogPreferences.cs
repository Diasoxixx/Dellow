namespace Dellow.UI;

/// <summary> What the window for files remembers. </summary>
public class FileDialogPreferences
{
    public const float SmallestPictures = 80f;
    public const float LargestPictures = 256f;

    /// <summary> The last folder for each kind of file. </summary>
    public Dictionary<string, string> LastFolders { get; set; } = [];

    /// <summary> The folders that the player wants to have at the side. </summary>
    public List<string> KeptFolders { get; set; } = [];

    public bool ShowsNewestFirst { get; set; }

    /// <summary> In pixels at the normal size of the interface. </summary>
    public float PictureSize { get; set; } = 130f;
}
