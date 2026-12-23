namespace Dellow.Models;

/// <summary> An installed mod that files of a snapshot were taken from when it was saved. </summary>
public sealed class SourceMod
{
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Website { get; set; } = string.Empty;

    /// <summary> The hashes of the files. </summary>
    public HashSet<string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
