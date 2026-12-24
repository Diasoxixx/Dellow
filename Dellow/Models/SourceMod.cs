namespace Dellow.Models;

/// <summary> An installed mod that files of a snapshot were taken from when it was saved. </summary>
public sealed class SourceMod
{
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Website { get; set; } = string.Empty;

    /// <summary>
    /// The files as "hash:game path", since several mods can have the same file for different paths. Version 0.27 only
    /// stored the hash.
    /// </summary>
    public HashSet<string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
